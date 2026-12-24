using System.Text;
using Canopy.Compiler.Division;
using Canopy.Compiler.Plan;
using Canopy.Compiler.Rules;
using Canopy.Cuda;

namespace Canopy.Compiler.Cuda;

/// <summary>
/// The CUDA back end's kernel for a repeat that has no rounds. The tables of the facts are the queue: a block takes some rows that nobody has
/// taken yet. What it does with them is on a stack of tasks, each of which is a part of a rule and a number of rows for it. In each step the
/// block's threads share the uppermost of these, one row for each thread. So all have something to do, however many rows meet each other. What a
/// row leads to is a new task, or a fact that goes into its table at once.
/// </summary>
/// <remarks>
/// Chen and others ("Atos", ICPP 2022) found blocks that share out their work the fastest without rounds, on small and on large graphs. A task with
/// very many rows is a job for all blocks.
/// </remarks>
static class CudaFlow
{
    /// <summary>The most facts that a repeat may have, and how often rules may read them. In each step, a thread looks for work for each fact, and there is room for a task for each use.</summary>
    public const int MostFacts = 48, MostUses = 200;

    /// <summary>From how many rows on a task is for all blocks.</summary>
    public const int LargeJob = 4096;
}

sealed partial class CudaKernels
{
    /// <param name="first">What to do with the rows of rules that wait for no fact.</param>
    /// <param name="rules">How many rules count what they make.</param>
    /// <param name="control">The column of counters that <see cref="CudaFlowing"/> describes.</param>
    /// <param name="given">The row counts of all there is to begin with.</param>
    /// <param name="tasks">How many tasks a block can have, and how many words each has.</param>
    public KernelReads AddFlow(
        IReadOnlyList<FlowFact> facts, IReadOnlyList<(int Rows, IReadOnlyList<FlowStage> Stages)> first, int rules, int control,
        out IReadOnlyList<int> given, out int tasks, out int taskWords)
    {
        // A thread makes one fact at a time, so all have the same registers.
        var narrow = facts.Max(f => f.Known.Count(c => !recorder.IsWide(c)) + f.Held.Count);
        var registers = new StringBuilder();
        for (var i = 0; i < narrow; i++) registers.Append($"own uint x{i};\n");
        for (var i = 0; i < facts.Max(f => f.Known.Count(recorder.IsWide)); i++) registers.Append($"own ulong x{narrow + i};\n");
        var (records, changing) = (new List<FactRecord>(), new HashSet<int> { control });
        foreach (var fact in facts)
        {
            var (small, wide) = (0, narrow);
            records.Add(new(fact.Known, [.. fact.Known.Select(c => recorder.IsWide(c) ? wide++ : small++)], [.. fact.Held.Select(_ => small++)]));
            changing.UnionWith([
                .. fact.Known, .. fact.Held, fact.Layout.Next, fact.Layout.Index, fact.Layout.First, fact.Layout.Count, fact.Layout.Slots, fact.Ready,
                .. fact.Indexes.SelectMany(i => (int[])[.. i.Columns, i.Heads, i.Next])]);
        }

        recorder.Records = records;

        // Every source of rows has some uses, one after another. Parts of rules have numbers: the first parts of all uses, and then the others.
        List<(string Rows, IReadOnlyList<IReadOnlyList<FlowStage>> Uses)> sources =
        [
            .. facts.Select(f => ("", (IReadOnlyList<IReadOnlyList<FlowStage>>)f.Uses)),
            .. facts.Select((f, k) => (CountAt(f.Candidates.Rows), (IReadOnlyList<IReadOnlyList<FlowStage>>)[[new((w, _) => { var (values, words) = f.Candidate(w); w.Insert(k, values, words); }, -1)]])),
            .. first.Select(f => (CountAt(f.Rows), (IReadOnlyList<IReadOnlyList<FlowStage>>)[f.Stages])),
        ];
        given = [.. facts.Select(f => f.Candidates.Rows), .. first.Select(f => f.Rows)];
        var uses = sources.SelectMany(s => s.Uses).ToList();
        var most = Math.Max(uses.Max(u => u.Count) - 2, 0);
        var (room, taskSize) = (tasks, taskWords) = (512 + uses.Count + sources.Count, 4 + most);
        var parts = new List<(FlowStage Stage, int Number, int Next)>();
        var others = uses.Count;
        foreach (var use in uses)
        {
            parts.Add((use[0], 0, use.Count > 1 ? others : -1));
            others += use.Count - 1;
        }

        foreach (var use in uses)
            for (var i = 1; i < use.Count; i++)
                parts.Add((use[i], i, i + 1 < use.Count ? parts.Count + 1 : -1));

        var writers = parts.ConvertAll(p => recorder.Record(w => p.Stage.Body(w, [.. Enumerable.Range(0, p.Number).Select(m => w.Named($"g{m}", Primitive.I32))])));
        List<List<KernelWriter>> indexes = [.. facts.Select(f => f.Indexes.ConvertAll(index => recorder.Record(w => [w.StoreKey(index.Columns, index.Words(w))])))];
        return Later(Kernel, [.. writers, .. indexes.SelectMany(i => i)], given);

        void Kernel()
        {
            live.UnionWith(changing);
            pointers.UnionWith(live.Where(c => c >= 0));
            sizes.UnionWith(facts.Select(f => f.Ready));
            var inserts = string.Concat(facts.Select((f, k) => InsertInto(f, k, control, records[k], indexes[k])));
            string All(int count, Func<int, string> text) => CudaLibrary.Each(count, text);
            var members = All(most, m => $", uint m{m}");

            // Parts are often the same but for a column or two, because the rows that they are for were found in different ways. Those are there once, and are told the columns.
            var codes = writers.ConvertAll(w => Code(w));
            var (bodies, calls, shared, told) = (new StringBuilder(), new string[parts.Count], new StringBuilder(), new SortedDictionary<int, string>());
            foreach (var group in GroupsOf(parts, codes))
            {
                var (stage, number, next) = parts[group[0]];
                var columnsTold = Shared(group.ConvertAll(p => codes[p]), out var code);
                var after = group.Any(p => parts[p].Stage.Next != stage.Next) ? "told_after" : $"c{stage.Next}";
                var what = next < 0 || group.Count == 1 ? $"{next}u" : "told_what";

                // The rows met before the one that this part is for, and that one.
                bodies.Append($"void run{group[0]}(uint row{members}, uint one) {{\n    var i = (int){(number == 0 ? "one" : "row")};\n{All(number, m => $"    var g{m} = (int){(m == number - 1 ? "one" : $"m{m}")};\n")}");
                if (stage.Next >= 0) bodies.Append($"    after = read(&{after}[one]);\n");
                bodies.Append(Piece([.. code]));
                if (next >= 0) bodies.Append($"    next_what = {what};\n    next_row = {(number == 0 ? "one" : "row")};\n{All(number, m => m < most ? $"    next_m{m} = {(m == number - 1 ? "one" : $"m{m}")};\n" : "")}");
                bodies.Append("}\n");
                var call = $"run{group[0]}(row{All(most, m => $", m{m}")}, one);";
                if (group.Count == 1)
                {
                    calls[group[0]] = call;
                    continue;
                }

                shared.Append($"    if (which == {group[0] + 1}u) {{ {call} }}\n");
                for (var i = 0; i < group.Count; i++)
                {
                    var columns = string.Concat(columnsTold.Select(g => $"c{g.Name} = c{g.Columns[i]}; "));
                    var ends = string.Concat(columnsTold.Where(g => g.IsChecked).Select(g => $"n{g.Name} = n{g.Columns[i]}; "));
                    calls[group[i]] = $"{columns}{ends}{(after == "told_after" ? $"told_after = c{parts[group[i]].Stage.Next}; " : "")}{(what == "told_what" ? $"told_what = {parts[group[i]].Next}u; " : "")}which = {group[0] + 1}u;";
                }

                foreach (var g in columnsTold) told[g.Name] = PointerOf(g.Columns[0]);
            }

            foreach (var column in told) registers.Append($"own {column.Value} c{column.Key};\nown uint n{column.Key};\n");
            registers.Append("own live uint* told_after;\nown uint told_what;\n");

            // One of many by a number, in as few steps as that takes.
            string Choose(string by, int from, int count, Func<int, string> text) =>
                count == 1 ? text(from) : $"if ({by} < {from + (count / 2)}u) {{ {Choose(by, from, count / 2, text)} }} else {{ {Choose(by, from + (count / 2), count - (count / 2), text)} }}";

            var firstOf = new int[sources.Count + 1];
            for (var s = 0; s < sources.Count; s++) firstOf[s + 1] = firstOf[s] + sources[s].Uses.Count;
            var begun = firstOf[facts.Count];
            string[] arrays = ["what", "row", "first", "count", .. Enumerable.Range(0, most).Select(m => $"m{m}")];
            string Counter(int line) => $"counted({line}u)";
            string OfSource(string source, int which) => $"counted({CudaFlowing.Sources + which}u + {CudaFlowing.Each}u * {source})";
            const int Line = CudaFlowing.Line, Jobs = CudaFlowing.MostJobs;
            Finish($$"""
                const uint TASKS = {{room}}u;
                const uint busy = 0xfffffffeu;
                const ulong empty = 0xfffffffffffffffful;
                {{CudaFlowing.Keys}}

                // The tasks: which part of a rule, the row that it began with, the rows that were met since then, and which rows it is for now.
                {{string.Concat(arrays.Select(a => $"shared uint {a}_[TASKS];\n"))}}
                shared uint places_[256];
                shared uint told_[8];
                shared ulong sums_[8];
                {{(rules > 0 ? $"shared uint made_[{rules}];" : "")}}

                // What a part of a rule leaves: the rows that the next part is for, or which fact is in the registers. And the row after the one it was for.
                own uint next_what;
                own uint next_row;
                {{All(most, m => $"own uint next_m{m};\n")}}
                own uint next_first;
                own uint next_count;
                own uint after;
                own uint target;
                own uint made_by;
                own bool is_failed;
                own uint block_sum;

                """ + registers, $$"""
                live uint* counted(uint line) { return c{{control}} + {{Line}}u * line; }
                live ulong* counted_wide(uint line) { return (live ulong*)counted(line); }

                // The sum of a number over the threads before each, and in block_sum over all.
                uint before_in_block(uint number) {
                    var sum = warp_sum(number);
                    var whole = shuffle(sum, 31u);
                    sync();
                    if (lane == 0u) { warp_sums[warp] = whole; }
                    sync();
                    uint before = 0u;
                    uint all_ = 0u;
                    for (uint i = 0u; i < 8u; i++) {
                        if (i == warp) { before = all_; }
                        all_ += warp_sums[i];
                    }
                    block_sum = all_;
                    return before + sum - number;
                }
                void put_task(uint at_, uint what, uint row{{members}}, uint first, uint count) {
                    {{string.Concat(arrays.Select(a => $"{a}_[at_] = {a}; "))}}
                }

                {{inserts}}{{bodies}}
                void run(uint what, uint row{{members}}, uint one) {
                    uint which = 0u;
                    {{Choose("what", 0, parts.Count, p => calls[p])}}
                {{shared}}
                }

                // A row can be taken a little before all of it is written.
                void await_row(uint what, uint row) {
                    {{(begun == 0 ? "" : Choose("what", 0, begun, u => $"while (acquire(&c{facts[Array.FindLastIndex(firstOf, f => f <= u)].Ready}[row]) == 0u) {{ }}"))}}
                }
                uint first_use(uint source) { {{string.Concat(Enumerable.Range(0, sources.Count).Select(s => $"if (source == {s}u) {{ return {firstOf[s]}u; }} "))}} return {{uses.Count}}u; }
                ulong rows_of(uint source) { {{string.Concat(Enumerable.Range(facts.Count, sources.Count - facts.Count).Select(s => $"if (source == {s}u) {{ return {sources[s].Rows}; }} "))}} return 0ul; }

                // Rows of a task that is for all blocks. Whoever takes some says so before it reads which task that is. A place is free again once all have.
                live uint* job_at(uint number) { return (live uint*)words(3u) + {{CudaFlowing.JobWords}}u * (number % {{Jobs}}u); }
                bool share_out(uint what, uint row{{members}}, uint first, uint count) {
                    var number = read({{Counter(CudaFlowing.Jobs)}});
                    var job = job_at(number);
                    if (acquire(job + 4) != 0u) { return false; }
                    if (atomicCas({{Counter(CudaFlowing.Jobs)}}, number, number + 1u) != number) { return false; }
                    atomicAdd(counted_wide({{CudaFlowing.Extra}}u), (ulong)count);
                    {{string.Concat(arrays.Select((a, i) => $"write(job + {5 + i}, {a}); "))}}
                    write((live ulong*)job + 1, (ulong)count);
                    atomicExchangeOrdered((live ulong*)job, (ulong)count);
                    release(job + 4, number + 1u);
                    return true;
                }

                // Whether nothing is left to do. What is done is added after all that it led to is there. So if as much was done as there is now, there was no more then either.
                bool is_all_done() {
                    if (tid == 0u) { sums_[0] = acquire(counted_wide({{CudaFlowing.Done}}u)); }
                    sync();
                    var done = sums_[0];
                    sync();
                    fence();
                    ulong mine = tid == 255u ? read(counted_wide({{CudaFlowing.Extra}}u)) : 0ul;
                    if (tid < {{facts.Count}}u) { if (first_use(tid) != first_use(tid + 1u)) { mine = (ulong)read({{OfSource("tid", CudaFlowing.Made)}}); } }
                    else if (tid < {{sources.Count}}u) { mine = rows_of(tid); }
                    mine = shuffle(warp_sum_wide(mine), 31u);
                    if (lane == 0u) { sums_[warp] = mine; }
                    sync();
                    ulong all_ = 0ul;
                    for (uint i = 0u; i < 8u; i++) { all_ += sums_[i]; }
                    sync();
                    return all_ == done;
                }

                kernel(256) {
                    var team = (uint)at(4u);
                    if (is_idle() || block >= team) { return; }
                    find_columns();
                    if (block + tid == 0u) { note(); }
                    {{(rules > 0 ? $"for (uint i = tid; i < {rules}u; i += 256u) {{ made_[i] = 0u; }}" : "")}}
                    var end = clock() + at(5u);
                    var picked = words(0u);
                    var given = (uint)at(1u);
                    var has_given = given != 0u;
                    uint flags = 0u;
                    uint size = 0u;
                    ulong credits = 0ul;
                    while (true) {
                        // How many rows the uppermost tasks have, and whether to stop.
                        uint flag = 0u;
                        if (tid == 0u) {
                            flag = read({{Counter(CudaFlowing.Stop)}});
                            if (block == 0u && flag == 0u) { if (clock() > end) { atomicOr({{Counter(CudaFlowing.Stop)}}, 1u); } }
                        }
                        uint number = 0u;
                        if (tid < size) { number = min(count_[size - 1u - tid], 256u); }
                        var place = before_in_block(number);
                        var total = block_sum;
                        places_[tid] = place;
                        if (tid == 0u) { told_[0] = flag; }
                        sync();
                        flags = told_[0];
                        if (flags != 0u) { break; }

                        if (total < 256u) {
                            // Not all threads have something to do. First come tasks that were put down before tables got larger.
                            if (size == 0u && has_given) {
                                if (tid == 0u) { told_[1] = atomicAdd({{Counter(CudaFlowing.PickedUp)}}, 256u); }
                                sync();
                                var from = told_[1];
                                if (from >= given) { has_given = false; }
                                else {
                                    size = min(given - from, 256u);
                                    credits += (ulong)size;
                                    if (tid < size) {
                                        var task = picked + {{taskSize}}u * (from + tid);
                                        {{string.Concat(arrays.Select((a, i) => $"{a}_[tid] = task[{i}]; "))}}
                                    }
                                }
                                sync();
                                continue;
                            }

                            // Each thread asks one source of rows, and one asks for jobs.
                            uint got = 0u;
                            uint from = 0u;
                            uint use = 0u;
                            uint used = 0u;
                            uint row = 0u;
                            {{All(most, m => $"uint m{m} = 0u;\n")}}
                            if (tid < {{sources.Count}}u) {
                                use = first_use(tid);
                                used = first_use(tid + 1u) - use;
                                if (tid >= {{facts.Count}}u) {
                                    var rows = rows_of(tid);
                                    var taken = counted_wide({{CudaFlowing.Sources + CudaFlowing.Taken}}u + {{CudaFlowing.Each}}u * tid);
                                    if (rows != 0ul) {
                                        if (read(taken) < rows) {
                                            var some = min(max(rows / (ulong)(team * 4u), 32ul), 65536ul);
                                            var old = atomicAdd(taken, some);
                                            if (old < rows) {
                                                got = (uint)min(some, rows - old);
                                                from = (uint)old;
                                            }
                                        }
                                    }
                                } else if (used != 0u) {
                                    var waiting = {{OfSource("tid", CudaFlowing.Waiting)}};
                                    var there = (int)read(waiting);
                                    if (there > 0) {
                                        // Who gets fewer rows than it asked for gives the rest back. So everyone who gets some has them alone.
                                        var some = min(max((uint)there / team, 32u), 4096u);
                                        var old = (int)atomicAdd(waiting, 0u - some);
                                        if (old > 0) { got = min((uint)old, some); }
                                        if (got != some) { atomicAdd(waiting, some - got); }
                                        if (got != 0u) { from = atomicAdd({{OfSource("tid", CudaFlowing.Taken)}}, got); }
                                    }
                                }
                            } else if (tid == 255u) {
                                var number_ = read({{Counter(CudaFlowing.FirstJob)}});
                                if ((int)(read({{Counter(CudaFlowing.Jobs)}}) - number_) > 0) {
                                    var job = job_at(number_);
                                    if (acquire(job + 4) == number_ + 1u) {
                                        var left = (long)read((live ulong*)job);
                                        if (left > 0l) {
                                            var some = min(max((ulong)left / (ulong)team, 256ul), 65536ul);
                                            left = (long)atomicAddOrdered((live ulong*)job, 0ul - some);
                                            if (left > 0l) {
                                                got = (uint)min((ulong)left, some);
                                                use = read(job + 5);
                                                used = 1u;
                                                row = read(job + 6);
                                                from = read(job + 7) + (uint)left - got;
                                                {{All(most, m => $"m{m} = read(job + {9 + m});\n")}}
                                                if (atomicAddOrdered((live ulong*)job + 1, 0ul - (ulong)got) == (ulong)got) { release(job + 4, 0u); }
                                            }
                                            left -= (long)some;
                                        }
                                        if (left <= 0l) { atomicCas({{Counter(CudaFlowing.FirstJob)}}, number_, number_ + 1u); }
                                    }
                                }
                            }

                            if (got == 0u) { used = 0u; }
                            var to = size + before_in_block(used);
                            for (uint u = 0u; u < used; u++) { put_task(to + u, use + u, row{{All(most, m => $", m{m}")}}, from, got); }
                            size += block_sum;
                            var is_more = block_sum != 0u;
                            before_in_block(got);
                            credits += (ulong)block_sum;
                            if (is_more) { continue; }
                            if (total == 0u) {
                                if (credits != 0ul) {
                                    if (tid == 0u) { atomicAddOrdered(counted_wide({{CudaFlowing.Done}}u), credits); }
                                    credits = 0ul;
                                }

                                // Some find out for all. The others look less often, because so many at once would hold up who has something to do.
                                if (block < 4u) {
                                    if (is_all_done()) { if (tid == 0u) { write({{Counter(CudaFlowing.Stop)}}, 2u); } }
                                } else {
                                    pause(64u + 16u * block);
                                }
                                continue;
                            }
                        }

                        // Every thread finds its row among those of the tasks.
                        var work = min(total, TASKS - size);
                        if (work > 256u) { work = 256u; }
                        if (work == 0u) { work = 1u; }
                        uint what = none;
                        uint row = 0u;
                        uint one = 0u;
                        uint low = 0u;
                        {{All(most, m => $"uint m{m} = 0u;\n")}}
                        if (tid < work) {
                            for (uint far = 128u; far > 0u; far = far / 2u) { if (places_[low + far] <= tid) { low += far; } }
                            var task = size - 1u - low;
                            what = what_[task];
                            row = row_[task];
                            {{All(most, m => $"m{m} = m{m}_[task];\n")}}
                            one = first_[task] + tid - places_[low];
                        }
                        sync();
                        if (tid + 1u == work) {
                            // All tasks above that of the last thread are done, and perhaps that one.
                            var task = size - 1u - low;
                            var taken = work - places_[low];
                            if (taken == count_[task]) { low += 1u; }
                            else {
                                first_[task] += taken;
                                count_[task] -= taken;
                            }
                            told_[2] = low;
                        }
                        sync();
                        size -= told_[2];

                        // Of two rows that belong together, one then sees what finds the other.
                        {{(begun == 0 ? "" : $"if (any(what < {begun}u)) {{ if (what < {begun}u) {{ await_row(what, one); }} fence(); }}")}}
                        next_count = 0u;
                        after = none;
                        target = none;
                        made_by = none;
                        is_failed = false;
                        if (what != none) { run(what, row{{All(most, m => $", m{m}")}}, one); }
                        {{string.Concat(facts.Select((_, k) => $"if (any(target == {k}u)) {{ insert{k}(target == {k}u); }}\n"))}}
                        if (is_failed) {
                            // There was no room, so this is done again.
                            next_what = what;
                            next_row = row;
                            {{All(most, m => $"next_m{m} = m{m};\n")}}
                            next_first = one;
                            next_count = 1u;
                            after = none;
                            made_by = none;
                        }
                        {{(rules == 0 ? "" : """
                        var makers = ballot(made_by != none);
                        while (makers != 0u) {
                            var maker = shuffle(made_by, ctz(makers));
                            var same = ballot(made_by == maker);
                            if (lane == 0u) { atomicAdd(&made_[maker], popc(same)); }
                            makers = makers & ~same;
                        }
                        """)}}
                        if (next_count >= {{CudaFlow.LargeJob}}u) { if (share_out(next_what, next_row{{All(most, m => $", next_m{m}")}}, next_first, next_count)) { next_count = 0u; } }
                        var goes = next_count != 0u ? 1u : 0u;
                        var follows = after != none ? 1u : 0u;

                        // The first threads had the uppermost tasks, and what comes of these is uppermost again. So a block never has many.
                        var mine = before_in_block(goes + follows);
                        var top = size + block_sum - mine;
                        if (goes != 0u) { put_task(top - 1u, next_what, next_row{{All(most, m => $", next_m{m}")}}, next_first, next_count); }
                        if (follows != 0u) { put_task(top - 1u - goes, what, row{{All(most, m => $", m{m}")}}, after, 1u); }
                        size += block_sum;
                        sync();
                    }

                    if ((flags & 1u) != 0u) {
                        // A table is full, or this kernel has taken long enough. What is not done is put down for whoever goes on, with what others put down before.
                        var put = words(2u);
                        if (tid == 0u) {
                            told_[1] = atomicAdd({{Counter(CudaFlowing.PutDown)}}, size);
                            if (size != 0u) { atomicAdd(counted_wide({{CudaFlowing.Extra}}u), (ulong)size); }
                            if (credits != 0ul) { atomicAddOrdered(counted_wide({{CudaFlowing.Done}}u), credits); }
                        }
                        sync();
                        var to = told_[1];
                        for (uint i = tid; i < size; i += 256u) {
                            var task = put + {{taskSize}}u * (to + i);
                            {{string.Concat(arrays.Select((a, i) => $"task[{i}] = {a}_[i]; "))}}
                        }
                        while (has_given) {
                            sync();
                            if (tid == 0u) {
                                told_[1] = atomicAdd({{Counter(CudaFlowing.PickedUp)}}, 256u);
                                if (told_[1] < given) { told_[2] = atomicAdd({{Counter(CudaFlowing.PutDown)}}, min(given - told_[1], 256u)); }
                            }
                            sync();
                            var from = told_[1];
                            if (from >= given) { break; }
                            if (from + tid < given) {
                                var task = picked + {{taskSize}}u * (from + tid);
                                var other = put + {{taskSize}}u * (told_[2] + tid);
                                for (uint i = 0u; i < {{taskSize}}u; i++) { other[i] = task[i]; }
                            }
                        }
                    }
                    {{(rules > 0 ? $"sync();\n    for (uint i = tid; i < {rules}u; i += 256u) {{ if (made_[i] != 0u) {{ atomicAdd(&c{control}[{CudaFlowing.NumbersAt(sources.Count)}u + i], made_[i]); }} }}" : "")}}
                }
                """);
        }
    }

    /// <summary>Where parts that are otherwise the same have different columns: what that is called in the one that is left, and which it is in each.</summary>
    readonly record struct Told(int Name, IReadOnlyList<int> Columns, bool IsChecked);

    /// <summary>From how many lines on it is worth it that parts are there only once, and the first name for a column that they are told.</summary>
    const int WorthSharing = 20, FirstTold = 1_000_000;

    /// <summary>Puts parts together that differ only in the columns that they load.</summary>
    List<List<int>> GroupsOf(IReadOnlyList<(FlowStage Stage, int Number, int Next)> parts, IReadOnlyList<IReadOnlyList<CodeLine>> codes)
    {
        var groups = new List<List<int>>();
        for (var p = 0; p < parts.Count; p++)
        {
            var one = p;
            var same = codes[p].Count < WorthSharing ? null : groups.Find(g => parts[g[0]].Number == parts[one].Number && parts[g[0]].Next < 0 == parts[one].Next < 0
                && parts[g[0]].Stage.Next < 0 == parts[one].Stage.Next < 0 && codes[g[0]].Count == codes[one].Count && codes[g[0]].Zip(codes[one], AreAlike).All(a => a));
            if (same is null) groups.Add([p]);
            else same.Add(p);
        }

        return groups;

        bool AreAlike(CodeLine a, CodeLine b) =>
            a.Do == b.Do && a.Depth == b.Depth && a.Result == b.Result && a.Kind == b.Kind && a.From == b.From && a.B == b.B && a.Operands.SequenceEqual(b.Operands)
            && (a.A == b.A || (a.Do == Act.Load && recorder.StoredAs(a.A) == recorder.StoredAs(b.A) && recorder.IsText(a.A) == recorder.IsText(b.A) && live.Contains(a.A) == live.Contains(b.A)));
    }

    /// <summary>The code that stands for several, and the columns that it must be told.</summary>
    List<Told> Shared(List<IReadOnlyList<CodeLine>> codes, out IReadOnlyList<CodeLine> code)
    {
        var told = new List<Told>();
        code = [.. codes[0].Select((line, l) =>
        {
            List<int> columns = codes.ConvertAll(c => c[l].A);
            if (columns.TrueForAll(c => c == line.A)) return line;
            var at = told.FindIndex(t => t.Columns.SequenceEqual(columns));
            if (at < 0)
            {
                // Columns of one kind have names of their own, because a register has a type.
                var kind = (live.Contains(line.A) ? 1 : 0) + (recorder.StoredAs(line.A) switch { Primitive.I64 => 2, Primitive.U8 => 4, _ => 0 });
                at = told.Count;
                told.Add(new(FirstTold + (1000 * kind) + told.Count(t => (t.Name - FirstTold) / 1000 == kind), columns, false));
            }

            if (line.B == 1) told[at] = told[at] with { IsChecked = true };
            return line with { A = told[at].Name };
        })];
        return told;
    }

    /// <summary>
    /// The function with which the threads of a warp put facts into a table, if they are not there. Whoever claims the place of one writes it.
    /// Others with the same fact wait until that is done, but not before those of their own warp who claimed one have written theirs. The
    /// warp's new rows are next to each other. If the place holds all of the fact, nobody has to wait. What finds a row comes after everything that the row says, and the row is taken only after that.
    /// </summary>
    string InsertInto(FlowFact fact, int number, int control, FactRecord record, IReadOnlyList<KernelWriter> indexes)
    {
        var (values, words) = (record.Values, record.Words);
        var layout = fact.Layout;
        var (all, isKeyed) = (fact.Held.Count, fact.Keys.Count > 0);
        var isHashed = layout.Slots >= 0;
        if (isHashed) sizes.Add(layout.Slots);
        var wrong = $"counted({CudaFlowing.LineOf(number, CudaFlowing.Wrong)}u)";
        const string Stop = "counted(0u)";
        var isOther = string.Join(" || ", Enumerable.Range(fact.Identity, Math.Max(all - fact.Identity, 0)).Select(i => $"c{fact.Held[i]}[held] != x{words[i]}"));
        var agrees = isOther == "" ? "" : $"if ({isOther}) {{ write({wrong}, 1u); }}";

        // A lane looks for a place (1), has claimed one (2), waits for who has (3), had no room (4) or is done (0).
        var text = new StringBuilder($"void insert{number}(bool is_mine) {{\n    uint turn = is_mine ? 1u : 0u;\n");
        if (fact.Nesting > 0) text.Append($"    if (is_mine && (int)x{values[values.Count - 1]} > {fact.Nesting}) {{ write({wrong}, 2u); turn = 0u; }}\n");
        if (isKeyed)
            text.Append($$"""
                    ulong key = {{(fact.Keys.Count == 1 ? $"(ulong)x{values[0]}" : $"((ulong)x{values[0]} << 32) | (ulong)x{values[1]}")}};

                    // The last two places are only for the keys that say that a place is empty, or that what claimed it had no room.
                    var places = n{{layout.Slots}} / 2u - 2u;
                    var slots_ = (live ulong*)c{{layout.Slots}};
                    var place = place_of_key(key, places);
                    if (key >= gone) {
                        place = places + (uint)(key - gone);
                        key = 0ul;
                    }
                    uint mine_ = 0u;
                    while (true) {
                        while (turn == 1u) {
                            var other = read(&slots_[place]);
                            if (other == empty) {
                                other = atomicCas(&slots_[place], empty, key);
                                if (other == empty) {
                                    turn = 2u;
                                    mine_ = place;
                                }
                            }
                            if (other == key) { turn = 0u; }
                            place += 1u;
                            if (place >= places) {
                                // Once a table is full, facts without a row may have taken all places.
                                place = 0u;
                                if (turn == 1u) { if (read({{Stop}}) != 0u) { turn = 4u; } }
                            }
                        }

                """);
        else if (isHashed)
            text.Append($$"""
                    uint hash = 0u;
                {{string.Concat(Enumerable.Range(0, fact.Identity).Select(i => $"    hash = hash_word(hash, x{words[i]});\n"))}}
                    var places = n{{layout.Slots}} / 2u;
                    var slots_ = (live ulong*)c{{layout.Slots}};
                    var place = hash % places;
                    while (true) {
                        while (turn == 1u) {
                            var other = read(&slots_[place]);
                            if (other == empty) {
                                other = atomicCasOrdered(&slots_[place], empty, ((ulong)hash << 32) | busy);
                                if (other == empty) {
                                    turn = 2u;
                                    break;
                                }
                            }
                            if ((uint)(other >> 32) == hash) {
                                var held = (uint)acquire(&slots_[place]);
                                if (held == busy) {
                                    turn = 3u;
                                    break;
                                }
                                if ({{string.Join(" && ", Enumerable.Range(0, fact.Identity).Select(i => $"c{fact.Held[i]}[held] == x{words[i]}"))}}) {
                                    {{agrees}}
                                    turn = 0u;
                                    break;
                                }
                            }
                            place += 1u;
                            if (place == places) {
                                // Once a table is full, facts without a row may have taken all places.
                                place = 0u;
                                if (read({{Stop}}) != 0u) { turn = 4u; }
                            }
                        }

                """);
        else
            text.Append($$"""
                    var place_ = c{{layout.Index}} + (turn != 0u ? x{{values[0]}} : 0u);
                    while (true) {
                        if (turn == 1u) {
                            var held = acquire(place_);
                            if (held == none) { held = atomicCasOrdered(place_, none, busy); if (held == none) { turn = 2u; } }
                            if (turn == 1u) {
                                if (held == busy) { turn = 3u; }
                                else {
                                    {{agrees}}
                                    turn = 0u;
                                }
                            }
                        }

                """);
        text.Append($$"""
                    var claimed = ballot(turn == 2u);
                    if (claimed != 0u) {
                        uint from = 0u;
                        if (lane == 0u) { from = atomicAdd(counted({{CudaFlowing.LineOf(number, CudaFlowing.Made)}}u), popc(claimed)); }
                        from = shuffle(from, 0u);
                        var is_new = false;
                        if (turn == 2u) {
                            var row = from + popc(claimed & ((1u << lane) - 1u));
                            if (row >= n{{fact.Ready}}) {
                                atomicOr({{Stop}}, 1u);
                                {{(isKeyed ? "write(&slots_[mine_], mine_ >= places ? empty : gone);" : isHashed ? "" : "release(place_, none);")}}
                                turn = 4u;
                            } else {
            {{string.Concat(fact.Known.Select((c, i) => $"            c{c}[row] = x{values[i]};\n"))}}{{string.Concat(fact.Held.Select((c, i) => (c, i)).Where(h => h.c >= 0).Select(h => $"            c{h.c}[row] = x{words[h.i]};\n"))}}
                                var i = (int)row;

            """);
        foreach (var (index, writer) in fact.Indexes.Zip(indexes))
        {
            sizes.Add(index.Heads);
            text.Append($"    {{\n{Lines(writer)}{PutBefore($"c{index.Heads}[{writer.Lines.Given[0].Text} % n{index.Heads}]", index.Next)}    }}\n");
        }

        if (!isKeyed) text.Append(isHashed ? "    release(&slots_[place], ((ulong)hash << 32) | row);\n" : "    release(place_, row);\n");
        if (layout.First >= 0)
            text.Append($"    {{\n{PutBefore($"c{layout.First}[x{values[0]}]", layout.Next)}    }}\n    atomicAdd(&c{layout.Count}[x{values[0]}], 1u);\n");
        text.Append($$"""
                                release(&c{{fact.Ready}}[row], 1u);
                                is_new = true;
                                turn = 0u;
                            }
                        }

            """);
        if (fact.Uses.Count > 0) text.Append($"            var there = popc(ballot(is_new));\n            if (lane == 0u && there != 0) {{ atomicAdd(counted({CudaFlowing.LineOf(number, CudaFlowing.Waiting)}u), (uint)there); }}\n");
        return text.Append($$"""
                    }
                    if (!any(turn == 3u)) { break; }
                    if (turn == 3u) { turn = read({{Stop}}) != 0u ? 4u : 1u; }
                }
                if (turn == 4u) { is_failed = true; }
            }

            """).ToString();

        // What follows a row in its list is there before the list begins with the row.
        static string PutBefore(string head, int next) => $$"""
                    var head_ = &{{head}};
                    var after_ = read(head_);
                    while (true) {
                        c{{next}}[row] = after_;
                        var now = atomicCasOrdered(head_, after_, row);
                        if (now == after_) { break; }
                        after_ = now;
                    }

            """;
    }
}
