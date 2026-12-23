using System.Text;
using Canopy.Compiler.Division;
using Canopy.Compiler.Plan;
using Canopy.Cuda;

namespace Canopy.Compiler.Cuda;

/// <summary>
/// The CUDA back end's kernel for a repeat that has no rounds. The tables of the facts are the queue: a warp takes some rows of one table that
/// nobody has taken yet, and its lanes go through every rule that reads that fact. What a rule finds is put into its table at once.
/// </summary>
static class CudaFlow
{
    /// <summary>The most facts that a repeat may have. Whoever looks for work asks about each.</summary>
    public const int MostFacts = 64;
}

sealed partial class CudaKernels
{
    /// <summary>For a repeat without rounds: from where on each fact's values and words are in registers.</summary>
    readonly List<(int Values, int Words)> kept = [];

    /// <summary>For each of these registers whether it has 64 bits.</summary>
    readonly List<bool> widths = [];

    /// <summary>Columns that other threads write while a kernel runs. A thread must not remember what it has read of them.</summary>
    readonly HashSet<int> live = [];

    /// <summary>Puts a fact into its table.</summary>
    public static void Insert(KernelWriter writer, int fact, IReadOnlyList<Leaf> values, IReadOnlyList<Leaf> words) => ((CudaWriter)writer).Insert(fact, values, words);

    /// <param name="first">What to do with the rows of rules that wait for no fact.</param>
    /// <param name="rules">How many rules count what they make.</param>
    /// <param name="control">
    /// A column that says about how many rows wait to be taken, whether some table is full, how many of the first rows are done, whether all is, for each
    /// fact how many rows are taken, how many there are, what is wrong with it, and how many are done, and then how much each rule has made.
    /// </param>
    public KernelReads AddFlow(IReadOnlyList<FlowFact> facts, IReadOnlyList<(int Rows, Action<KernelWriter> Body)> first, int rules, int control)
    {
        Begin();
        kept.Clear();
        widths.Clear();
        live.Clear();
        var (registers, next) = (new StringBuilder(), 0);
        foreach (var fact in facts)
        {
            kept.Add((next, next + fact.Known.Count));
            widths.AddRange([.. fact.Known.Select(c => storage[c] == 'w'), .. fact.Layout.Held.Select(_ => false)]);
            for (; next < widths.Count; next++) registers.Append($"own {(widths[next] ? "ulong" : "uint")} x{next};\n");
            live.UnionWith([
                .. fact.Known, .. fact.Layout.Held, fact.Layout.Next, fact.Layout.Index, fact.Layout.First, fact.Layout.Count, fact.Layout.Slots, fact.Ready,
                .. fact.Indexes.SelectMany(i => (int[])[.. i.Columns, i.Heads, i.Next])]);
        }

        for (var r = 0; r < rules; r++) registers.Append($"own uint number{r};\n");
        live.Add(control);
        pointers.UnionWith(live.Where(c => c >= 0));
        List<CudaWriter> writers = [];
        CudaWriter Writes(Action<KernelWriter> body)
        {
            var writer = Written(body);
            writers.Add(writer);
            return writer;
        }

        var inserts = string.Concat(facts.Select((f, k) => InsertInto(f, k, facts.Count, control, Writes)));
        var bodies = new StringBuilder();
        for (var k = 0; k < facts.Count; k++)
        {
            bodies.Append($"void given{k}(uint row) {{\n    var i = (int)row;\n{Lines(Writes(w => { var (values, words) = facts[k].Candidate(w); Insert(w, k, values, words); }))}}}\n");
            for (var u = 0; u < facts[k].Uses.Count; u++) bodies.Append($"void use{k}_{u}(uint row) {{\n    var i = (int)row;\n{Lines(Writes(facts[k].Uses[u]))}}}\n");
        }

        for (var b = 0; b < first.Count; b++) bodies.Append($"void begin{b}(uint row) {{\n    var i = (int)row;\n{Lines(Writes(first[b].Body))}}}\n");

        // What there is to begin with, one kind after another.
        List<(string Count, string Name)> given = [.. facts.Select((f, k) => (CountAt(f.Candidates.Rows), $"given{k}")), .. first.Select((f, b) => (CountAt(f.Rows), $"begin{b}"))];
        var start = string.Concat(given.Select(g => $"        if (!is_done) {{\n            var rows = {g.Count};\n            if (row < rows) {{\n                {g.Name}((uint)row);\n                is_done = true;\n            }} else {{ row -= rows; }}\n        }}\n"));
        var used = Enumerable.Range(0, facts.Count).Where(k => facts[k].Uses.Count > 0).ToList();
        var look = string.Concat(used.Select(k => $$"""
                                if (part == none) {
                                    var taken = read(&c{{control}}[{{TakenAt(k)}}u]);
                                    var made = min(read(&c{{control}}[{{TakenAt(k) + 1}}u]), (uint)state[arg({{k}}u)]);
                                    if (taken < made) {
                                        var some = min(made - taken, 32u);
                                        if (atomicCas(&c{{control}}[{{TakenAt(k)}}u], taken, taken + some) == taken) {
                                            part = {{k}}u;
                                            from = taken;
                                            count = some;
                                            atomicAdd(&c{{control}}[0u], 0u - some);
                                        }
                                    }
                                }

            """));
        var go = string.Concat(used.Select(k => $$"""
                    if (part == {{k}}u) {
            {{string.Concat(facts[k].Uses.Select((_, u) => $"            use{k}_{u}(row);\n"))}}
                    }

            """));

        var wait = string.Concat(used.Select(k => $"    if (part == {k}u) {{ while (acquire(&c{facts[k].Ready}[row]) == 0u) {{ if (read(&c{control}[1u]) != 0u) {{ return false; }} }} }}\n"));

        // Facts that no rule reads are done as soon as they are there.
        Finish("const uint busy = 0xfffffffeu;\nconst ulong empty = 0xfffffffffffffffful;\nown uint fresh;\n" + registers, inserts + bodies + $$"""
            // A row can be taken a little before all of it is written. If a table is full it may never be.
            bool is_there(uint part, uint row) {
            {{wait}}
                return true;
            }
            void go(uint part, uint row) {
            {{go}}
            }
            void start(ulong first) {
                var row = first;
                var is_done = false;
            {{start}}
            }
            // Rows are there as soon as they are ready, but that some wait is said for many together.
            void tell() {
                var sum = shuffle(warp_sum(fresh), 31u);
                if (lane == 0u && sum != 0u) { atomicAdd(&c{{control}}[0u], sum); }
                fresh = 0u;
            }
            // Whether nothing is left to do. Rows are done after what they led to is there. So if as many were done as there are now, there were no more then either.
            bool is_all_done(ulong all_) {
                if ((ulong)acquire(&c{{control}}[2u]) != all_) { return false; }
                uint done = 0u;
            {{string.Concat(used.Select(k => $"    done += acquire(&c{control}[{TakenAt(k) + 3}u]);\n"))}}
                fence();
                uint made = 0u;
            {{string.Concat(used.Select(k => $"    made += read(&c{control}[{TakenAt(k) + 1}u]);\n"))}}
                return done == made;
            }
            kernel(256) {
                if (is_idle()) { return; }
                find_columns();
                ulong all_ = {{string.Join(" + ", given.Select(g => g.Count))}};
                var shares_ = (all_ + 31ul) / 32ul;
                uint did = 0u;
                while (true) {
                    var share = next_share(shares_);
                    if (share >= shares_) { break; }
                    var row = share * 32ul + (ulong)lane;
                    if (row < all_) {
                        start(row);
                        did += 1u;
                    }
                    tell();
                    if (any(read(&c{{control}}[1u]) != 0u)) { break; }
                }
                did = shuffle(warp_sum(did), 31u);
                if (lane == 0u && did != 0u) { atomicAddOrdered(&c{{control}}[2u], did); }

                // Those without work watch one number, the later ones less often, because so many at once would hold up who has some.
                var often = 64u + 8u * (block * 8u + warp);
                while (true) {
                    uint part = none;
                    uint from = 0u;
                    uint count = 0u;
                    var is_over = false;
                    if (lane == 0u) {
                        if ((read(&c{{control}}[1u]) | read(&c{{control}}[3u])) != 0u) { is_over = true; }
                        else {
                            if ((int)read(&c{{control}}[0u]) > 0) {
            {{look}}
                            }
                            if (part == none && block < 8u) {
                                // Some find out for all.
                                if (is_all_done(all_)) {
                                    write(&c{{control}}[3u], 1u);
                                    is_over = true;
                                }
                            }
                        }
                    }
                    if (any(is_over)) { break; }
                    part = shuffle(part, 0u);
                    if (part == none) {
                        pause(often);
                        continue;
                    }
                    from = shuffle(from, 0u);
                    count = shuffle(count, 0u);

                    var is_mine = false;
                    if (lane < count) { is_mine = is_there(part, from + lane); }
                    any(true);

                    // Of two rows that belong together, one then sees what finds the other.
                    fence();
                    if (is_mine) { go(part, from + lane); }
                    tell();
                    if (lane == 0u) { atomicAddOrdered(&c{{control}}[{{TakenAt(0) + 3}}u + 4u * part], count); }
                }
            {{string.Concat(Enumerable.Range(0, rules).Select(r => $"    number{r} = shuffle(warp_sum(number{r}), 31u);\n    if (lane == 0u && number{r} != 0u) {{ atomicAdd(&c{control}[{TakenAt(facts.Count) + r}u], number{r}); }}\n"))}}
            }
            """);
        live.Clear();
        return ReadsOf(writers, [.. facts.Select(f => f.Candidates.Rows), .. first.Select(f => f.Rows)]);
    }

    static int TakenAt(int fact) => 4 + 4 * fact;

    /// <summary>
    /// The function that puts a fact into its table, if it is not there. Whoever claims its place writes it, and others with the same fact wait
    /// until that is done. What finds a row comes after everything that the row says, and the row is taken only after that.
    /// </summary>
    string InsertInto(FlowFact fact, int number, int facts, int control, Func<Action<KernelWriter>, CudaWriter> write)
    {
        var (values, words) = kept[number];
        var layout = fact.Layout;
        var all = layout.Held.Count;
        var isHashed = layout.Slots >= 0;
        if (isHashed) sizes.Add(layout.Slots);
        var isOther = string.Join(" || ", Enumerable.Range(fact.Identity, all - fact.Identity).Select(i => $"c{layout.Held[i]}[held] != x{words + i}"));
        var agrees = all == fact.Identity ? "" : $"if ({isOther}) {{ write(&c{control}[{TakenAt(number) + 2}u], 1u); }}";
        var text = new StringBuilder($"void insert{number}() {{\n");
        if (fact.Nesting > 0) text.Append($"    if ((int)x{values + fact.Known.Count - 1} > {fact.Nesting}) {{ write(&c{control}[{TakenAt(number) + 2}u], 2u); return; }}\n");
        text.Append("    uint held = busy;\n");
        if (isHashed)
            text.Append($$"""
                    uint hash = 0u;
                {{string.Concat(Enumerable.Range(0, fact.Identity).Select(i => $"    hash = hash_word(hash, x{words + i});\n"))}}
                    var size = n{{layout.Slots}} / 2u;
                    var slots_ = (live ulong*)c{{layout.Slots}};
                    var place = hash % size;
                    while (true) {
                        var other = acquire(&slots_[place]);
                        if (other == empty) {
                            other = atomicCasOrdered(&slots_[place], empty, ((ulong)hash << 32) | busy);
                            if (other == empty) { break; }
                        }
                        if ((uint)(other >> 32) == hash) {
                            while ((uint)other == busy) {
                                if (read(&c{{control}}[1u]) != 0u) { return; }
                                other = acquire(&slots_[place]);
                            }
                            var at_ = (uint)other;
                            if ({{string.Join(" && ", Enumerable.Range(0, fact.Identity).Select(i => $"c{layout.Held[i]}[at_] == x{words + i}"))}}) {
                                held = at_;
                                break;
                            }
                        }
                        place += 1u;
                        if (place == size) {
                            // Once a table is full, facts without a row may have taken all places.
                            place = 0u;
                            if (read(&c{{control}}[1u]) != 0u) { return; }
                        }
                    }

                """);
        else
            text.Append($$"""
                    var place_ = &c{{layout.Index}}[x{{values}}];
                    held = acquire(place_);
                    if (held == none) {
                        held = atomicCasOrdered(place_, none, busy);
                        if (held == none) { held = busy; }
                        else { while (held == busy && read(&c{{control}}[1u]) == 0u) { held = acquire(place_); } if (held == busy) { return; } }
                    }
                    else { while (held == busy && read(&c{{control}}[1u]) == 0u) { held = acquire(place_); } if (held == busy) { return; } }

                """);
        text.Append($$"""
                if (held != busy) {
                    {{agrees}}
                    return;
                }
                var row = atomicAdd(&c{{control}}[{{TakenAt(number) + 1}}u], 1u);
                var room = (uint)state[arg({{number}}u)];
                if (row >= room) {
                    // Everything begins again with more room for this fact. Until then what others know of it stays.
                    if (row == room) { state[arg({{facts + number}}u)] = (ulong)room * (room < 1048576u ? 8ul : 2ul); }
                    fence();
                    write(&c{{control}}[1u], 1u);
                    return;
                }
            {{string.Concat(fact.Known.Select((c, i) => $"    c{c}[row] = x{values + i};\n"))}}{{string.Concat(layout.Held.Select((c, i) => (c, i)).Where(h => h.c >= 0).Select(h => $"    c{h.c}[row] = x{words + h.i};\n"))}}
                var i = (int)row;

            """);
        foreach (var index in fact.Indexes)
        {
            var hash = "";
            var writer = write(w => hash = ((CudaWriter)w).Store(index.Columns, index.Words(w)));
            sizes.Add(index.Heads);
            text.Append($"    {{\n{Lines(writer)}{PutBefore($"c{index.Heads}[{hash} % n{index.Heads}]", index.Next)}    }}\n");
        }

        if (isHashed) text.Append("    release(&slots_[place], ((ulong)hash << 32) | row);\n");
        else text.Append("    release(place_, row);\n");
        if (layout.First >= 0)
            text.Append($"    {{\n{PutBefore($"c{layout.First}[x{values}]", layout.Next)}    }}\n    atomicAdd(&c{layout.Count}[x{values}], 1u);\n");
        return text.Append($"    release(&c{fact.Ready}[row], 1u);\n{(fact.Uses.Count > 0 ? $"    fresh += 1u;\n    if (fresh == 64u) {{\n        atomicAdd(&c{control}[0u], fresh);\n        fresh = 0u;\n    }}\n" : "")}}}\n").ToString();

        // What follows a row in its list is there before the list begins with the row.
        static string PutBefore(string head, int next) => $$"""
                    var head_ = &{{head}};
                    var after = read(head_);
                    while (true) {
                        c{{next}}[row] = after;
                        var now = atomicCasOrdered(head_, after, row);
                        if (now == after) { break; }
                        after = now;
                    }

            """;
    }
}
