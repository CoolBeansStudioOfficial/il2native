using System.Text;
using Canopy.Compiler.Division;
using Canopy.Cuda;

namespace Canopy.Compiler.Cuda;

/// <summary>
/// The CUDA back end's kernel for facts that only say that something is so. It has no rounds. A warp that finds new rows goes on
/// with some at once and puts the others in a queue, from which warps without work take them, and the kernel ends when nothing
/// is left anywhere. So nobody waits for the longest chain before going on, as in rounds. It works only where a block that has
/// begun goes on whatever others do, which this device promises (Chen and others, "Atos", ICPP 2022).
/// </summary>
sealed partial class CudaKernels
{
    /// <summary>Whether facts can spread without rounds: each row then is in the queue once at most.</summary>
    static bool IsWithoutRounds(IReadOnlyList<Spreading> facts) => facts.All(f => f.Words < 0) && facts.Count(f => f.Uses.Count > 0) <= CudaLibrary.MostSpread;

    /// <summary>
    /// Its script: what all warps count together, the jobs, the queue, and how many rows that has room for.
    /// </summary>
    KernelReads AddSpread(IReadOnlyList<Spreading> given)
    {
        var facts = given.Where(f => f.Uses.Count > 0).ToList();
        List<Spreading> all = [.. facts, .. given.Except(facts)];
        var (reads, looked) = (new SortedSet<int>(), new SortedSet<int>(given.Select(f => f.Rows)));
        var degrees = new StringBuilder("uint waiting(uint part, uint row) {\n");
        var bodies = new StringBuilder("void spread(uint part, uint row, uint first) {\n    var left = first;\n");
        for (var i = 0; i < facts.Count; i++)
        {
            degrees.Append($"    if (part == {i}u) {{ return 0u");
            bodies.Append($"    if (part == {i}u) {{\n");
            foreach (var use in facts[i].Uses)
            {
                var known = new[] { use.Start, use.Members }.Where(c => c >= 0).ToList();
                reads.UnionWith(known);
                pointers.UnionWith(known);
                var value = use.Members < 0 ? "row" : $"c{use.Members}[place]";
                degrees.Append(use.Start < 0 ? " + 1u" : $" + c{use.Start}[row + 1u] - c{use.Start}[row]");
                bodies.Append(use.Start < 0 ? "        {\n            var begin = row;\n            uint count = 1u;\n" : $"        {{\n            var begin = c{use.Start}[row];\n            var count = c{use.Start}[row + 1u] - begin;\n")
                    .Append("            if (left < count) {\n                var place = begin + left;\n");
                if (use.Target >= 0)
                {
                    bodies.Append($"                mark{use.Target}({value});\n");
                }
                else
                {
                    var writer = Written(use.Body!);
                    reads.UnionWith(writer.Reads);
                    looked.UnionWith(writer.Counts);
                    bodies.Append($"                var i = (int){value};\n{Lines(writer)}");
                }

                bodies.Append("                return;\n            }\n            left -= count;\n        }\n");
            }

            degrees.Append("; }\n");
            bodies.Append("        return;\n    }\n");
        }

        degrees.Append("    return 0u;\n}\n");
        bodies.Append("}\n");
        var marks = new StringBuilder();
        for (var i = 0; i < all.Count; i++)
        {
            pointers.Add(all[i].Known);
            marks.Append($"void mark{all[i].Known}(uint row) {{\n    if (row >= (uint){CountAt(all[i].Rows)}) {{ return; }}\n    var bit = 1u << (row & 31u);\n    var word = row >> 5;\n")
                .Append($"    if ((read(&c{all[i].Known}[word]) & bit) != 0u) {{ return; }}\n    if ((atomicOr(&c{all[i].Known}[word], bit) & bit) != 0u) {{ return; }}\n")
                .Append(i < facts.Count ? $"    found(({i}u << 28) | row);\n}}\n" : "}\n");
        }

        foreach (var fact in facts) pointers.Add(fact.Next[0]);

        // Two rows that need each other may become known at the same time. Whoever comes later in the order of all fences sees both.
        var fence = facts.Any(f => f.Uses.Any(u => u.Target < 0)) ? "fence();" : "";
        var shares = string.Concat(facts.Select((f, i) => $$"""
                        if (part == none) {
                            var rows = (uint){{CountAt(f.Rows)}};
                            var own_ = (rows + 255u) / 256u;
                            if (share < own_) {
                                part = {{i}}u;
                                if (share * 32u + lane < (rows + 7u) / 8u) { bits = ((byte*)c{{f.Next[0]}})[share * 32u + lane]; }
                            } else { share -= own_; }
                        }

            """));
        Finish($"const uint JOBS = {CudaLibrary.MostJobs}u;\n", $$"""
            // For each warp: the rows it goes on with, and how much waits for those before, and then the rows that it finds.
            shared uint listed[2048];
            shared uint starts[2048];
            shared uint founds[2048];
            shared uint numbers[8];
            // What all warps count, each number in a line of its own: jobs, rows taken from the queue and put there, and what is not finished.
            uint* counted(uint which) { return words(1u) + 32u * which; }
            void found(uint row) {
                var number = atomicAdd(&numbers[warp], 1u);
                if (number < 256u) {
                    founds[warp * 256u + number] = row;
                    return;
                }
                atomicAdd(counted(3u), 1u);
                {{fence}}
                write(words(3u) + atomicAdd(counted(2u), 1u), row);
            }

            """ + marks + degrees + bodies + $$"""
            kernel(256) {
                if (is_idle()) { return; }
                find_columns();
                var all_ = {{string.Join(" + ", facts.Select(f => $"((uint){CountAt(f.Rows)} + 255u) / 256u"))}};
                var room = (uint)at(4u);
                var jobs = wides(2u);
                var queue = words(3u);
                var before = (1u << lane) - 1u;
                var list = warp * 256u;
                var is_over = false;
                uint count = 0u;
                uint credits = 0u;
                uint ticket = 0u;
                uint tickets = 0u;
                uint job = 0u;
                while (true) {
                    var part = none;
                    uint bits = 0u;
                    uint chunk = none;
                    uint total = 0u;
                    ulong what = 0ul;
                    if (count == 0u) {
                        // All that this warp took is finished, with everything that came of it.
                        if (credits != 0u && lane == 0u) { atomicAdd(counted(3u), 0u - credits); }
                        credits = 0u;
                        if (!is_over) {
                            // At first there are the rows that rules found without knowing anything. No share may belong to a block that
                            // has not begun, because it may not begin until others end, and they wait for all shares.
                            uint share = 0u;
                            if (lane == 0u) {
                                share = atomicAdd(counter, 1u);
                                if (share == 0u) { note(); }
                            }
                            share = shuffle(share, 0u);
                            if (share >= all_) {
                                is_over = true;
                                continue;
                            }
            {{shares}}
                            for (uint i = 0u; i < 8u; i++) {
                                var mask = ballot((bits >> i & 1u) != 0u);
                                if ((bits >> i & 1u) != 0u) { listed[list + count + popc(mask & before)] = (part << 28) | (share * 256u + lane * 8u + i); }
                                count += popc(mask);
                            }
                            credits = 1u;
                            any(true);
                        } else {
                            // Rows that very many wait for are for all warps together.
                            while (true) {
                                ulong taken = 0ul;
                                uint state_ = 0u;
                                if (lane == 0u && job < JOBS) {
                                    if (job < read(counted(0u))) {
                                        what = acquire(jobs + 2u * job);
                                        if (what != 0ul) {
                                            state_ = 2u;
                                            if (read(jobs + 2u * job + 1) < (what >> 32)) {
                                                taken = atomicAdd(jobs + 2u * job + 1, 256ul);
                                                if (taken < (what >> 32)) { state_ = 1u; }
                                            }
                                        }
                                    }
                                }
                                state_ = shuffle(state_, 0u);
                                if (state_ == 0u) { break; }
                                if (state_ == 1u) {
                                    what = shuffle(what, 0u);
                                    chunk = (uint)shuffle(taken, 0u);
                                    credits = 1u;
                                    break;
                                }
                                job += 1u;
                            }
                            if (chunk == none) {
                                // A few places of the queue belong to this warp, whether or not something is there yet.
                                if (tickets == 0u) {
                                    uint more = 0u;
                                    if (lane == 0u) {
                                        var waits = (int)(read(counted(2u)) - read(counted(1u)));
                                        more = (uint)min(max(waits / (int)(blocks * 8u), 1), 32);
                                        ticket = atomicAdd(counted(1u), more);
                                    }
                                    more = shuffle(more, 0u);
                                    ticket = shuffle(ticket, 0u);
                                    tickets = more == 32u ? none : (1u << more) - 1u;
                                }
                                uint row = none;
                                if ((tickets >> lane & 1u) != 0u && ticket + lane < room) { row = read(queue + ticket + lane); }
                                var mask = ballot(row != none);
                                if (mask == 0u) {
                                    var is_done = lane == 0u && read(counted(3u)) == 0u - all_;
                                    if (any(is_done)) { return; }
                                    pause(200u);
                                    continue;
                                }
                                if (row != none) { listed[list + popc(mask & before)] = row; }
                                tickets = tickets & ~mask;
                                count = popc(mask);
                                credits = count;
                                any(true);
                            }
                        }
                    }
                    {{fence}}
                    if (lane == 0u) { numbers[warp] = 0u; }
                    any(true);
                    if (chunk != none) {
                        for (uint mine = chunk + lane; mine < min(chunk + 256u, (uint)(what >> 32)); mine += 32u) { spread((uint)what >> 28, (uint)what & 0xfffffffu, mine); }
                    } else {
                        for (uint i = lane; i < ((count + 31u) & ~31u); i += 32u) {
                            uint degree = 0u;
                            if (i < count) {
                                var row = listed[list + i];
                                degree = waiting(row >> 28, row & 0xfffffffu);
                                if (degree >= {{CudaLibrary.LargeJob}}u) {
                                    var number = atomicAdd(counted(0u), 1u);
                                    if (number < JOBS) {
                                        atomicAdd(counted(3u), (degree + 255u) / 256u);
                                        release(jobs + 2u * number, ((ulong)degree << 32) | row);
                                        degree = 0u;
                                    }
                                }
                            }
                            var sum = warp_sum(degree);
                            if (i < count) { starts[list + i] = total + sum - degree; }
                            total += shuffle(sum, 31u);
                        }
                        any(true);

                        // Each lane takes every 32nd of what waits, and none waits for another.
                        for (uint mine = lane; mine < total; mine += 32u) {
                            uint low = 0u;
                            for (uint step = 128u; step > 0u; step = step / 2u) {
                                if (low + step < count) { if (starts[list + low + step] <= mine) { low += step; } }
                            }
                            var row = listed[list + low];
                            spread(row >> 28, row & 0xfffffffu, mine - starts[list + low]);
                        }
                    }
                    any(true);

                    // The warp goes on with as many as it has lanes. The others are for whoever has nothing to do.
                    var news = min(shuffle(numbers[warp], 0u), 256u);
                    count = min(news, 32u);
                    if (lane < count) { listed[list + lane] = founds[list + lane]; }
                    if (news > 32u) {
                        uint place = 0u;
                        if (lane == 0u) {
                            atomicAdd(counted(3u), news - 32u);
                            place = atomicAdd(counted(2u), news - 32u);
                        }
                        {{fence}}
                        place = shuffle(place, 0u);
                        for (uint i = lane; i < news - 32u; i += 32u) { write(queue + place + i, founds[list + 32u + i]); }
                    }
                    any(true);
                }
            }
            """);
        return new(reads, looked);
    }
}
