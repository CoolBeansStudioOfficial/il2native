namespace Canopy.Cuda;

/// <summary>
/// The commands of the CUDA back end. Each kernel finds the numbers it works with in its part of the script: most are places
/// in the state, which hold a row count or a column's address.
/// </summary>
/// <remarks>
/// Whatever needs a running total is one pass over the rows. That relies on what only this device promises: a block that has
/// begun goes on whatever others do, so a tile may wait for the sum of the tiles before it (Merrill and Garland, "Single-pass
/// Parallel Prefix Scan with Decoupled Look-back", 2016).
/// </remarks>
static class CudaCommands
{
    /// <summary>
    /// Carries out the small steps between commands: frees and places columns, and works with row counts. One thread computes with
    /// counts. Whatever goes over the list of places is done by all threads of the block together, so its length hardly matters.
    /// After a failure, and in what is left of a loop's last round, nothing is done, by this kernel or any other.
    /// </summary>
    public static readonly string Prepare = """
        shared uint found[2];
        ulong taken(ulong size) { return (size + 15ul) & ~15ul; }

        // All threads: where two slots are in the list of places.
        void locate(uint a, uint b) {
            var places_ = (uint)state[8];
            var count = (uint)state[5];
            if (tid < 2u) { found[tid] = none; }
            sync();
            for (uint i = tid; i < count; i += 256u) {
                var slot = (uint)state[places_ + i];
                if (slot == a) { found[0] = i; }
                if (slot == b) { found[1] = i; }
            }
            sync();
        }

        // All threads: takes an entry out of the list, or makes room for one.
        void take_out(uint at_) {
            var places_ = (uint)state[8];
            var count = (uint)state[5];
            for (uint first = at_; first + 1u < count; first += 256u) {
                ulong next = 0ul;
                if (first + tid + 1u < count) { next = state[places_ + first + tid + 1u]; }
                sync();
                if (first + tid + 1u < count) { state[places_ + first + tid] = next; }
                sync();
            }
            sync();
            if (tid == 0u) { state[5] = count - 1u; }
        }
        void make_room(uint at_) {
            var places_ = (uint)state[8];
            var count = (uint)state[5];
            for (uint left = count - at_; left > 0u; left = left > 256u ? left - 256u : 0u) {
                ulong mine = 0ul;
                if (tid < left) { mine = state[places_ + at_ + left - 1u - tid]; }
                sync();
                if (tid < left) { state[places_ + at_ + left - tid] = mine; }
                sync();
            }
            sync();
            if (tid == 0u) { state[5] = count + 1u; }
        }

        void release_column(uint slot) {
            var size = state[slot + 1u];
            if (size == 0ul) { return; }
            locate(slot, slot);
            take_out(found[0]);
            if (tid == 0u) {
                state[2] -= taken(size);
                state[slot + 1u] = 0ul;
            }
            sync();
        }

        // Gives a slot what another one has.
        void hand(uint to, uint from) {
            release_column(to);
            locate(from, from);
            if (tid == 0u) {
                state[to] = state[from];
                state[to + 1u] = state[from + 1u];
                if (found[0] != none) { state[(uint)state[8] + found[0]] = to; }
                state[from + 1u] = 0ul;
            }
            sync();
        }

        void exchange(uint a, uint b) {
            locate(a, b);
            if (tid == 0u) {
                if (found[0] != none) { state[(uint)state[8] + found[0]] = b; }
                if (found[1] != none) { state[(uint)state[8] + found[1]] = a; }
                var start = state[a];
                var size = state[a + 1u];
                state[a] = state[b];
                state[a + 1u] = state[b + 1u];
                state[b] = start;
                state[b + 1u] = size;
            }
            sync();
        }

        // Every gap between two columns is looked at by one thread, and the first that is large enough is taken.
        void place_column(uint slot, ulong size) {
            var places_ = (uint)state[8];
            var count = (uint)state[5];
            var needs = taken(size);
            if (tid == 0u) { found[0] = none; }
            sync();
            for (uint i = tid; i <= count && size != 0ul; i += 256u) {
                var start = state[7];
                if (i > 0u) {
                    var before = (uint)state[places_ + i - 1u];
                    start = state[before] + taken(state[before + 1u]);
                }
                var end = i < count ? state[(uint)state[places_ + i]] : state[7] + state[4];
                if (end - start >= needs) { atomicMin(&found[0], i); }
            }
            sync();
            var at_ = found[0];
            var used = state[2];
            ulong start = state[7];
            if (at_ != none && at_ > 0u) {
                var before = (uint)state[places_ + at_ - 1u];
                start = state[before] + taken(state[before + 1u]);
            }
            sync();
            if (at_ != none) { make_room(at_); }
            if (tid == 0u) {
                state[slot] = start;
                state[slot + 1u] = at_ == none ? 0ul : size;
                if (size != 0ul) {
                    state[3] = max(state[3], used + needs);
                    if (at_ == none) {
                        state[0] = 1ul;
                        state[6] = used + needs <= state[4] ? state[4] + needs : used + needs;
                    } else {
                        state[places_ + at_] = slot;
                        state[2] = used + needs;
                    }
                }
            }
            sync();
        }

        // What one thread computes.
        void count_step(uint step, uint a, uint b, uint c, uint d, uint e) {
            if (step == 1u) {
                // The kernels that follow begin with their first tile, in an epoch of their own.
                for (uint i = 0u; i < b * c; i++) { counter[a + i] = 0u; }
                var epoch = (state[11] & 0x3ffffful) + state[14];
                state[14] = b;
                if (epoch + b > 0x3ffffful) {
                    for (ulong i = 0ul; i < state[12]; i++) { status[i] = 0ul; }
                    epoch = 1ul;
                }
                state[11] = epoch;
            }
            else if (step == 3u) { state[a] = state[b] * c + d; }
            else if (step == 4u) { state[a] = state[b] + state[c]; }
            else if (step == 5u) { state[a] = (state[b] + c - 1ul) / c; }
            else if (step == 6u) {
                var from = (uint*)state[b];
                state[a] = from[c];
                from[c] = 0u;
            }
            else if (step == 9u) {
                if (state[a] != state[b]) {
                    state[0] = 2ul;
                    state[6] = c;
                }
            }
            else if (step == 11u) { state[1] = state[a] == 0ul ? 1ul : 0ul; }
            else if (step == 17u) { state[a] = state[b] - state[c]; }
            else if (step == 18u) { state[a] = state[c] != 0ul ? state[b] : d != 0u ? state[d] : 0ul; }
            else if (step == 19u) { state[a] = state[c] == 0ul ? state[b] : 0ul; }
            else if (step == 20u) { state[a] = state[b] > (ulong)c || state[d] == 0ul ? 1ul : 0ul; }
            else if (step == 12u) {
                // Whether there is another round.
                var goes = !is_idle();
                state[b] += 1ul;
                if (a != 0u && state[b] >= (ulong)a) { goes = false; }
                if (!goes) { state[b] = 0ul; }
                state[1] = 0ul;
                goes_on(goes);
            }
        }

        kernel(256) {
            if (tid == 0u) { note(); }
            for (uint next = 0u; ; next += 6u) {
                var step = arg(next);
                if (step == 0u) { break; }
                var a = arg(next + 1u);
                var b = arg(next + 2u);
                var c = arg(next + 3u);
                var d = arg(next + 4u);
                var e = arg(next + 5u);
                if (step != 2u && step != 7u && step != 8u && step != 10u && step != 13u && step != 14u && step != 15u && step != 16u && step != 21u && step != 22u) {
                    if (tid == 0u) { if (step == 12u || !is_idle()) { count_step(step, a, b, c, d, e); } }
                    continue;
                }
                sync();
                var is_over = is_idle();
                var first = state[b];
                var third = state[c];
                var had = state[(step == 14u || step == 15u || step == 21u ? b : a) + 1u];
                sync();
                if (is_over) { continue; }
                if (step == 2u) { release_column(a); }
                else if (step == 7u) { place_column(a, first * c + d); }
                else if (step == 8u) {
                    // Gives back what a column has beyond so many rows.
                    var size = first * c + d;
                    if (size == 0ul) { release_column(a); }
                    else if (size < had && tid == 0u) {
                        state[2] -= taken(had) - taken(size);
                        state[a + 1u] = size;
                    }
                }
                else if (step == 10u) { hand(a, b); }
                else if (step == 13u) { if (third != 0ul) { exchange(a, b); } }
                else if (step == 14u || step == 21u) {
                    // Gives a column that is too short for so many rows a larger place, and says how many rows that has and how
                    // many it had. What was there is still in the old one. A new column has room for some rows, and a larger one for
                    // twice as many, unless it is said to be exact.
                    var old = had / d;
                    var is_short = old == 0ul || third > old;
                    var rows = max(max(third, step == 14u ? old * 2ul : 0ul), 64ul);
                    if (is_short) { place_column(a, rows * d); }
                    if (tid == 0u) {
                        state[e] = is_short ? rows : 0ul;
                        state[e + 1u] = old;
                    }
                }
                else if (step == 15u) { if (had != 0ul) { hand(a, b); } }
                else if (step == 16u || step == 22u) {
                    // The same for one whose content is made again, which starts a count over.
                    var old = had / c;
                    var is_short = old == 0ul || first > old;
                    var rows = max(max(first, step == 16u ? old * 2ul : 0ul), 64ul);
                    if (is_short) {
                        release_column(a);
                        place_column(a, rows * c);
                    }
                    if (tid == 0u) {
                        state[d] = is_short ? rows : 0ul;
                        if (is_short && e != 0u) { state[e] = 0ul; }
                    }
                }
            }
        }
        """;

    /// <summary>Its part of an epoch, rows, input, order or 0, result, where the total goes or 0, whether it goes after the last row too.</summary>
    public static readonly string Total = CudaLibrary.Chain(
        "at(1u)",
        "return arg(3u) == 0u ? words(2u)[row] : words(2u)[words(3u)[row]];",
        "words(4u)[row] = place;",
        "if (arg(6u) != 0u) { words(4u)[rows] = (uint)min(total, 0xfffffffful); } if (arg(5u) != 0u) { state[arg(5u)] = total; }");

    /// <summary>The same with 64 bits, which the status has no room for: tiles' own sums, then sums so far, are in a column of their own.</summary>
    public static readonly string TotalWide = $$"""
        shared ulong sums[8];
        ulong value_of(uint row) { return arg(3u) == 0u ? wides(2u)[row] : wides(2u)[words(3u)[row]]; }
        kernel(256) {
            if (is_idle()) { return; }
            var rows = (uint)at(1u);
            var epoch = epoch_of(arg(0u));
            var before_ = wides(5u);
            while (true) {
                var tile = next_tile(rows, 2048u);
                if (tile == none) { break; }
                var first = tile * 2048u;
                var row = first + warp * 256u + lane;
                ulong total = 0ul;
                {{CudaLibrary.Each(8, j => $"ulong v{j} = 0ul; if (row + {32 * j}u < rows) {{ v{j} = value_of(row + {32 * j}u); }} var s{j} = total + warp_sum_wide(v{j}); total = shuffle(s{j}, 31u); s{j} -= v{j};\n")}}
                if (lane == 0u) { sums[warp] = total; }
                sync();
                ulong all = 0ul;
                ulong start = 0ul;
                for (uint i = 0u; i < 8u; i++) {
                    if (i == warp) { start = all; }
                    all += sums[i];
                }
                sync();
                if (tid == 0u) {
                    ulong before = 0ul;
                    if (tile != 0u) {
                        before_[2u * tile] = all;
                        release(&status[tile], 0x4000000000000000ul | epoch);
                        var other = tile - 1u;
                        while (true) {
                            var status_ = acquire(&status[other]);
                            if ((status_ & EPOCH) != epoch || (status_ >> 62) == 0ul) { continue; }
                            if ((status_ >> 62) == 2ul) {
                                before += before_[2u * other + 1u];
                                break;
                            }
                            before += before_[2u * other];
                            other -= 1u;
                        }
                    }
                    before_[2u * tile + 1u] = before + all;
                    release(&status[tile], 0x8000000000000000ul | epoch);
                    tile_start = before;
                    if (first + 2048u >= rows && arg(6u) != 0u) { wides(4u)[rows] = before + all; }
                }
                sync();
                start += tile_start;
                {{CudaLibrary.Each(8, j => $"if (row + {32 * j}u < rows) {{ wides(4u)[row + {32 * j}u] = start + s{j}; }}\n")}}
            }
        }
        """;

    /// <summary>Its part of an epoch, rows, flags, result, how many. Finds the rows with a flag.</summary>
    public static readonly string Keep = CudaLibrary.Chain("at(1u)", "return words(2u)[row];", "if (value != 0u) { words(3u)[place] = row; }", "state[arg(4u)] = total;", isFlag: true);

    /// <summary>Its part of an epoch, rows, order or 0, starts, how many, words. Finds where groups of equal rows begin.</summary>
    public static readonly string Groups = CudaLibrary.Chain(
        "at(1u)",
        """
        if (row == 0u) { return 1u; }
        var a = row - 1u;
        var b = row;
        if (arg(2u) != 0u) {
            a = words(2u)[a];
            b = words(2u)[b];
        }
        for (uint i = 0u; i < arg(5u); i++) { if (words(6u + i)[a] != words(6u + i)[b]) { return 1u; } }
        return 0u;
        """,
        "if (value != 0u) { words(3u)[place] = row; }",
        "words(3u)[total] = rows; state[arg(4u)] = total;", isFlag: true, each: 8);

    /// <summary>Its part of an epoch, words, bits, result, how many. Finds the bits that are set.</summary>
    public static readonly string Unpack = CudaLibrary.Chain(
        "at(1u)", "return popc(words(2u)[row]);",
        """
        var bits = words(2u)[row];
        while (bits != 0u) {
            words(3u)[place] = row * 32u + ctz(bits);
            place += 1u;
            bits = bits & (bits - 1u);
        }
        """,
        "state[arg(4u)] = total;", each: 4);

    // Sorting by 8 bits at a time, from the last word to the first (Adinets and Merrill, "Onesweep", 2022). One pass over the
    // keys finds how often each value of all four digits occurs, and one pass for each digit puts the rows in order.

    /// <summary>Rows, word, order, keys, how often each digit occurs, whether rows are in their first order yet.</summary>
    public static readonly string SortLoad = "shared uint digits[1024];\n" + """
        void each(uint row) {
            var from = row;
            if (arg(5u) != 0u) { words(2u)[row] = row; } else { from = words(2u)[row]; }
            var key = words(1u)[from];
            words(3u)[row] = key;
            atomicAdd(&digits[key & 255u], 1u);
            atomicAdd(&digits[256u + ((key >> 8) & 255u)], 1u);
            atomicAdd(&digits[512u + ((key >> 16) & 255u)], 1u);
            atomicAdd(&digits[768u + (key >> 24)], 1u);
        }
        """ + CudaLibrary.RowsOf("at(0u)", """
            sync();
            for (uint i = tid; i < 1024u; i += 256u) { if (digits[i] != 0u) { atomicAdd(&words(4u)[i], digits[i]); } }
            """).Replace("while (true) {", "for (uint i = tid; i < 1024u; i += 256u) { digits[i] = 0u; }\n    sync();\n    while (true) {");

    /// <summary>
    /// Rows, how often each digit occurs, plan. Finds where the rows of each digit begin. A digit that all rows have in common
    /// needs no pass. The plan says for each digit whether it has one and in which columns the rows are before it, and after
    /// all of them whether rows ended in the others.
    /// </summary>
    public static readonly string SortPlan = """
        kernel(256) {
            if (is_idle() || block != 0u) { return; }
            note();
            uint moved = 0u;
            for (uint digit = 0u; digit < 4u; digit++) {
                sync();
                var number = words(1u)[digit * 256u + tid];
                var isSame = any(number == (uint)at(0u));
                var sum = warp_sum(number);
                sum = sum - number + warps_before(shuffle(sum, 31u));
                sync();
                if (lane == 0u) { warp_sums[warp] = isSame ? 1u : 0u; }
                sync();
                var isNeeded = true;
                for (uint i = 0u; i < 8u; i++) { if (warp_sums[i] != 0u) { isNeeded = false; } }
                words(1u)[digit * 256u + tid] = sum;
                if (tid == 0u) { state[arg(2u) + digit] = isNeeded ? 2ul + moved : 0ul; }
                if (isNeeded) { moved = moved ^ 1u; }
            }
            if (tid == 0u) { state[arg(2u) + 4u] = moved; }
        }
        """;

    /// <summary>How many rows one tile of a sort has.</summary>
    public const int RowsInSort = 256 * SortEach;

    const int SortEach = 12;

    /// <summary>Its part of an epoch, rows, keys, other keys, order, other order, where digits begin, plan, which digit this is.</summary>
    public static readonly string SortPass = $$"""
        shared uint counts[2048];
        shared uint items[{{RowsInSort}}];
        shared uint starts[256];
        kernel(256) {
            if (is_idle()) { return; }
            var plan = (uint)state[arg(7u) + arg(8u)];
            if (plan == 0u) { return; }
            var rows = (uint)at(1u);
            var keys = plan == 2u ? words(2u) : words(3u);
            var nextKeys = plan == 2u ? words(3u) : words(2u);
            var order = plan == 2u ? words(4u) : words(5u);
            var nextOrder = plan == 2u ? words(5u) : words(4u);
            var firsts = words(6u) + arg(8u) * 256u;
            var shift = arg(8u) * 8u;
            var epoch = epoch_of(arg(0u));
            while (true) {
                var tile = next_tile(rows, {{RowsInSort}}u);
                if (tile == none) { break; }
                var first = tile * {{RowsInSort}}u;
                for (uint i = tid; i < 2048u; i += 256u) { counts[i] = 0u; }
                sync();

                // What is missing in the last tile gets the highest key. It comes last then, and is not written.
                var row = first + warp * {{32 * SortEach}}u + lane;
                var before = (1u << lane) - 1u;
                {{CudaLibrary.Each(SortEach, j => $$"""
                    uint k{{j}} = none;
                    if (row + {{32 * j}}u < rows) { k{{j}} = keys[row + {{32 * j}}u]; }
                    var d{{j}} = warp * 256u + ((k{{j}} >> shift) & 255u);
                    var same{{j}} = match(d{{j}});
                    var last{{j}} = 31u - clz(same{{j}});
                    uint r{{j}} = 0u;
                    if (lane == last{{j}}) { r{{j}} = atomicAdd(&counts[d{{j}}], popc(same{{j}})); }
                    r{{j}} = shuffle(r{{j}}, last{{j}}) + popc(same{{j}} & before);

                    """)}}
                sync();

                // Each thread has one digit now: how many rows of each warp have it, and where they go in the tile and among all.
                uint mine = 0u;
                for (uint i = tid; i < 2048u; i += 256u) {
                    var number = counts[i];
                    counts[i] = mine;
                    mine += number;
                }
                sync();
                var sum = warp_sum(mine);
                var place = sum - mine + warps_before(shuffle(sum, 31u));
                for (uint i = tid; i < 2048u; i += 256u) { counts[i] += place; }
                if (tid == 255u && first + {{RowsInSort}}u > rows) { mine -= first + {{RowsInSort}}u - rows; }
                starts[tid] = firsts[tid] + (uint)chained(status + tid, epoch, tile, (ulong)mine, 256u) - place;
                sync();
                {{CudaLibrary.Each(SortEach, j => $"r{j} += counts[d{j}]; items[r{j}] = k{j};\n")}}
                sync();
                var count = min(rows - first, {{RowsInSort}}u);
                {{CudaLibrary.Each(SortEach, j => $"uint g{j} = 0u; if (tid + {256 * j}u < count) {{ var key = items[tid + {256 * j}u]; g{j} = starts[(key >> shift) & 255u] + tid + {256 * j}u; nextKeys[g{j}] = key; }}\n")}}
                sync();
                {{CudaLibrary.Each(SortEach, j => $"if (row + {32 * j}u < rows) {{ items[r{j}] = order[row + {32 * j}u]; }}\n")}}
                sync();
                {{CudaLibrary.Each(SortEach, j => $"if (tid + {256 * j}u < count) {{ nextOrder[g{j}] = items[tid + {256 * j}u]; }}\n")}}
            }
        }
        """;

    /// <summary>How many steps one thread takes along the merged rows. More than any logarithm of a row count, so that finding where to begin costs less than going on.</summary>
    public const int StepsInShare = 32;

    /// <summary>
    /// Shares, old rows, places, starts, owner, row, total. Each step gives the current row one more of its own, or goes on to
    /// the next row (Green, McColl and Bader, "GPU Merge Path", 2012).
    /// </summary>
    public static readonly string Expand = CudaLibrary.ForEach("""
        var places = words(2u);
        var rows = (uint)at(1u);
        var first = row * 32u;
        uint low = 0u;
        var high = min(rows, first);
        while (low < high) {
            var middle = (low + high) / 2u;
            if (places[middle + 1u] + middle < first) { low = middle + 1u; } else { high = middle; }
        }
        var owner = low;
        var next = first - low;
        var end = min(first + 32u, (uint)at(6u));
        var owners = words(4u);
        var members = words(5u);
        var starts = words(3u);
        for (uint step = first; step < end; step++) {
            if (owner < rows && next < places[owner + 1u]) {
                owners[next] = owner;
                members[next] = starts[owner] + next - places[owner];
                next += 1u;
            } else {
                owner += 1u;
            }
        }
        """);

    /// <summary>Groups, order or 0, starts, whether to take the last, result.</summary>
    public static readonly string Pick = CudaLibrary.ForEach("""
        var place = arg(3u) != 0u ? words(2u)[row + 1u] - 1u : words(2u)[row];
        if (arg(1u) != 0u) { place = words(1u)[place]; }
        words(4u)[row] = place;
        """);

    /// <summary>
    /// A kernel that combines what the rows of each group have, in one pass. A warp goes over a share of the sorted rows, 32 at a
    /// time, and each lane looks at one of the groups that these are of. Nobody else has to do with a group that begins and ends in
    /// a share. Only at the ends of shares several warps give something to the same one. The first numbers of its script are rows,
    /// starts, groups, order or 0, and the result.
    /// </summary>
    /// <param name="helpers">
    /// The type <c>T</c>, <c>nothing()</c>, <c>load(row)</c>, <c>plus(a, b)</c>, and <c>give(group, value, isWhole)</c>, which is
    /// told whether that is all there is.
    /// </param>
    static string OverGroups(string helpers) => helpers + """
        kernel(256) {
            var rows = (uint)at(0u);
            if (is_idle()) { rows = 0u; }
            var size = share_size(rows);
            var starts = words(1u);
            var groups = (uint)at(2u);
            while (true) {
                var first_ = next_share((ulong)rows / size + 1ul) * size;
                if (first_ >= (ulong)rows) { break; }
                var first = (uint)first_;
                var end = (uint)min(first_ + size, (ulong)rows);
                uint group = 0u;
                var above = groups;
                while (above - group > 1u) {
                    var middle = (group + above) / 2u;
                    if (starts[middle] <= first) { group = middle; } else { above = middle; }
                }
                T held = nothing();
                var goes_on_ = false;
                for (uint base = first; base < end; base += 32u) {
                    var stop = min(base + 32u, end);
                    var mine = group + lane;
                    uint from = none;
                    uint to = none;
                    if (mine < groups) {
                        from = starts[mine];
                        to = starts[mine + 1u];
                    }
                    var is_here = from < stop;

                    // In which lanes groups begin, and so how far back each lane's own goes.
                    uint begins = 0u;
                    if (is_here && from >= base) { begins = 1u << (from - base); }
                    for (uint far = 1u; far < 32u; far = far * 2u) { begins = begins | shuffle(begins, lane ^ far); }
                    var before = begins & ((2u << lane) - 1u);
                    uint head = 0u;
                    if (before != 0u) { head = 31u - clz(before); }
                    T sum = nothing();
                    if (base + lane < stop) {
                        var row = base + lane;
                        if (arg(3u) != 0u) { row = words(3u)[row]; }
                        sum = load(row);
                    }
                    if (lane == 0u) { sum = plus(held, sum); }
                    for (uint far = 1u; far < 32u; far = far * 2u) {
                        T left = shuffle(sum, lane - far);
                        if (lane >= head + far) { sum = plus(left, sum); }
                    }

                    // The last group may go on in the next rows.
                    T total = shuffle(sum, min(to, stop) - base - 1u);
                    var is_done = is_here && to <= stop;
                    if (is_done) { give(mine, total, from >= first); }
                    var done = popc(ballot(is_done));
                    goes_on_ = any(is_here && to > stop);
                    held = shuffle(total, done);
                    if (!goes_on_) { held = nothing(); }
                    group += done;
                }
                if (goes_on_ && lane == 0u) { give(group, held, false); }
            }
        }
        """;

    /// <summary>
    /// Rows, starts, groups, order or 0, result, how many words, whether to take the last, words. The first two words stay with a row,
    /// turned around if the last is wanted, and others are looked up where those are equal.
    /// </summary>
    public static readonly string PickBest = OverGroups("""
        struct T { ulong key; uint row; };
        T nothing() {
            T value;
            value.key = 0xfffffffffffffffful;
            value.row = none;
            return value;
        }
        uint turn_row() { return arg(6u) != 0u ? 0x7fffffffu : 0u; }
        T load(uint row) {
            T value;
            uint first = 0u;
            uint second = 0u;
            if (arg(5u) > 0u) { first = words(7u)[row]; }
            if (arg(5u) > 1u) { second = words(8u)[row]; }
            value.key = ((ulong)first << 32) | second;
            if (arg(6u) != 0u) { value.key = ~value.key; }
            value.row = row ^ turn_row();
            return value;
        }
        bool is_better(T a, T b) {
            if (a.key != b.key) { return a.key < b.key; }
            if (a.row != none && b.row != none) {
                for (uint i = 2u; i < arg(5u); i++) {
                    var x = words(7u + i)[a.row ^ turn_row()];
                    var y = words(7u + i)[b.row ^ turn_row()];
                    if (x != y) { return (x < y) == (arg(6u) == 0u); }
                }
            }
            return a.row < b.row;
        }
        T plus(T a, T b) { return is_better(a, b) ? a : b; }
        void give(uint group, T value, bool is_whole) {
            var place = words(4u) + group;
            var row = value.row ^ turn_row();
            if (is_whole) {
                *place = row;
                return;
            }
            var held = none;
            while (true) {
                if (held != none) { if (!is_better(value, load(held))) { return; } }
                var other = atomicCas(place, held, row);
                if (other == held) { return; }
                held = other;
            }
        }

        """);

    /// <summary>Groups, running totals, starts, result.</summary>
    public static readonly string GroupTotal = CudaLibrary.ForEach("wides(3u)[row] = wides(1u)[words(2u)[row + 1u]] - wides(1u)[words(2u)[row]];");

    /// <summary>Copies one row of a column, whose bytes the script says after both places.</summary>
    const string Copy = """
        void copy_row(uint from, uint number, uint source, uint target) {
            var size = arg(number + 2u);
            if (size == 4u) { words(number + 1u)[target] = words(from)[source]; }
            else if (size == 8u) { wides(number + 1u)[target] = wides(from)[source]; }
            else { bytes(number + 1u)[target] = bytes(from)[source]; }
        }

        """;

    /// <summary>Rows, index, columns, then for each: from, to, bytes of a row.</summary>
    public static readonly string Take = CudaLibrary.ForEach("""
        var source = words(1u)[row];
        for (uint i = 0u; i < arg(2u); i++) { copy_row(3u + 3u * i, 3u + 3u * i, source, row); }
        """, Copy);

    /// <summary>Rows, rows before, columns, then for each: from, to, bytes of a row.</summary>
    public static readonly string Append = CudaLibrary.ForEach("""
        for (uint i = 0u; i < arg(2u); i++) { copy_row(3u + 3u * i, 3u + 3u * i, row, (uint)at(1u) + row); }
        """, Copy);

    /// <summary>Places, result, value, bytes of a row.</summary>
    public static readonly string Fill = CudaLibrary.ForEach("""
        if (arg(3u) == 8u) { wides(1u)[row] = (ulong)(int)arg(2u); } else { words(1u)[row] = arg(2u); }
        """);

    /// <summary>Rows, places or 0, values or 0, result, bytes of a value.</summary>
    public static readonly string Scatter = CudaLibrary.ForEach("""
        var place = arg(1u) != 0u ? words(1u)[row] : row;
        if (arg(4u) == 8u) { wides(3u)[place] = wides(2u)[row]; }
        else { words(3u)[place] = arg(2u) != 0u ? words(2u)[row] : row; }
        """);

    /// <summary>Rows, keys, places, counts.</summary>
    public static readonly string CountKeys = CudaLibrary.ForEach("""
        var key = words(1u)[row];
        if (key < (uint)at(2u)) { atomicAdd(&words(3u)[key], 1u); }
        """);

    /// <summary>Rows, keys, places, counts, starts, values or 0, members. Each row takes the last place that its key has left.</summary>
    public static readonly string PlaceKeys = CudaLibrary.ForEach("""
        var key = words(1u)[row];
        if (key >= (uint)at(2u)) { return; }
        var place = words(4u)[key] + atomicAdd(&words(3u)[key], none) - 1u;
        words(6u)[place] = arg(5u) != 0u ? words(5u)[row] : row;
        """);

    /// <summary>Words, pieces, places, first, second, third, input, output, bytes. Each word gathers its four bytes.</summary>
    public static readonly string WriteBytes = CudaLibrary.ForEach("""
        var places = words(2u);
        uint low = 0u;
        var high = (uint)at(1u);
        while (low < high) {
            var middle = (low + high) / 2u;
            if (places[middle] <= 4u * row) { low = middle + 1u; } else { high = middle; }
        }
        var piece = low - 1u;
        uint word = 0u;
        for (uint i = 0u; i < 4u; i++) {
            var number = 4u * row + i;
            if (number >= (uint)at(8u)) { break; }
            while (places[piece + 1u] <= number) { piece++; }
            var place = number - places[piece];
            uint value = 0u;
            if (words(5u)[piece] == none) { value = bytes(6u)[words(3u)[piece] + place]; }
            else { value = (words(3u + place / 4u)[piece] >> (8u * (place & 3u))) & 255u; }
            word = word | (value << (8u * i));
        }
        words(7u)[row] = word;
        """);

    /// <summary>Every kernel that is not made for a pipeline.</summary>
    public static IReadOnlyList<string> All { get; } =
    [
        Prepare, Total, TotalWide, Keep, Groups, Unpack, SortLoad, SortPlan, SortPass, Expand, Pick, PickBest, GroupTotal, Take, Append, Fill, Scatter, CountKeys, PlaceKeys, WriteBytes,
        .. CudaGrowing.All, .. CudaFlowing.All, .. CudaComponents.All, .. CudaLeaping.All,
    ];
}
