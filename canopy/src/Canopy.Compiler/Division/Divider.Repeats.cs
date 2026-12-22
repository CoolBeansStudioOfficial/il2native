using System.Runtime.CompilerServices;
using Canopy.Compiler.Plan;

namespace Canopy.Compiler.Division;

/// <summary>
/// Repeats. Each round first combines what the last one produced with what was known, which leaves the facts that are
/// new. Then each rule runs once for each place where it reads a growing fact, with only the new facts there. When
/// nothing was new, the repeat is finished.
/// </summary>
sealed partial class Divider
{
    /// <summary>A fact while its repeat runs.</summary>
    sealed class Growing(FactTable fact)
    {
        public FactTable Fact => fact;

        /// <summary>
        /// Whether there is a place for every row that could have the fact. Then a round changes only what is new.
        /// Otherwise the rows are kept sorted, and every round makes them again.
        /// </summary>
        public bool IsDense => fact.AtMostOnePerRow;

        /// <summary>Whether it only says that something is so. Then no values have to be compared.</summary>
        public bool IsFlag => IsDense && fact.Combine == Combining.Any && fact.Columns.Count == fact.Keys;

        /// <summary>For a flag the number of a candidate for each row that has any.</summary>
        public int Claims { get; init; }

        /// <summary>What rules produced since the last time it was combined.</summary>
        public (int Rows, IReadOnlyList<int> Columns) Candidates { get; set; }

        /// <summary>What is known.</summary>
        public (int Rows, IReadOnlyList<int> Columns) Known { get; set; }

        /// <summary>What is known from this round on, if the rows are made again.</summary>
        public (int Rows, IReadOnlyList<int> Columns) Next { get; set; }

        /// <summary>The new facts, as places in the table.</summary>
        public (int Rows, int Place) New { get; set; }

        /// <summary>The rows whose fact is new, once each.</summary>
        public (int Rows, int Row) Changed { get; set; }

        public List<(int Rows, IReadOnlyList<int> Columns)> Parts { get; } = [];
    }

    /// <summary>The rows of something finished, found by a row they refer to.</summary>
    /// <param name="First">For each row that may be referred to, where its referrers begin.</param>
    /// <param name="Rows">The numbers of the rows, those with one reference together.</param>
    sealed record Referrers(Relation Leaf, int First, int Count, int Rows);

    sealed class SameObject : IEqualityComparer<Relation>
    {
        public bool Equals(Relation? x, Relation? y) => ReferenceEquals(x, y);

        public int GetHashCode(Relation relation) => RuntimeHelpers.GetHashCode(relation);
    }

    /// <summary>Relations whose rows are known already, or that are to give only some of their rows.</summary>
    readonly Dictionary<Relation, Frame> ready = new(new SameObject());

    /// <summary>The tables that have a place for every row that could have the fact.</summary>
    readonly HashSet<TableLayout> scattered = [];

    void Run(Repeat repeat)
    {
        if (!isGpu)
        {
            Grow(repeat);
            return;
        }

        var growing = repeat.Grows.ToDictionary(f => f, f => new Growing((FactTable)plan.Contents.Tables.First(t => t.Name == f)) { Claims = Column() });

        if (CanSweep(repeat, growing))
        {
            if (WaitsOf(repeat, growing) is { } waits) Push(repeat, growing, waits);
            else Sweep(repeat, growing);
            return;
        }

        // What does not depend on the repeat is computed once.
        var leaves = new Dictionary<Rule, List<Relation>>();
        foreach (var step in repeat.Rules) leaves.Add(step, [.. Finished(step.Rows, growing)]);
        foreach (var step in repeat.Rules)
            foreach (var leaf in leaves[step])
                ready.Add(leaf, Rows(leaf, VariablesOf([step])));

        foreach (var fact in growing.Values) Begin(fact);

        var numbers = new Dictionary<Rule, int>();
        foreach (var step in repeat.Rules)
        {
            numbers.Add(step, rule = rules.Count);
            rules.Add((step.Name, Count(), RowNumber, Count()));
            if (!NeedsFacts(step, growing)) Produce(step, growing);
            rule = -1;
        }

        var cached = new Dictionary<(Relation, Expr, string), Referrers>();
        var uses = repeat.Rules.ToDictionary(r => r, r => Uses(r, growing, leaves[r], cached));

        foreach (var fact in growing.Values)
        {
            // Rules outside the repeat may have produced some too.
            fact.Parts.AddRange(produced[fact.Fact.Name]);
            fact.Candidates = (Count(), [.. ColumnsFor(fact.Fact).SelectMany(c => c)]);
            Command("Concat", fact.Parts.Select(p => p.Rows), fact.Parts.Select(p => p.Columns), fact.Candidates.Rows, fact.Candidates.Columns);
            fact.Parts.Clear();
        }

        List<int> from = [], to = [], countsFrom = [], countsTo = [];
        Loop(0, false, () =>
        {
            foreach (var fact in growing.Values) Combine(fact);
            Command("Break", growing.Values.Select(f => f.New.Rows));
            foreach (var step in repeat.Rules)
            {
                rule = numbers[step];
                if (uses[step].Count > 0) Command("Tally", rules[rule].Rounds, One);
                foreach (var use in uses[step])
                {
                    var before = use.Leaf is { } leaf && ready.TryGetValue(leaf, out var all) ? all : null;
                    if (use.Leaf is not null) ready[use.Leaf] = Seed(use, growing);
                    Produce(step, growing);
                    if (before is not null) ready[use.Leaf!] = before;
                    else if (use.Leaf is not null) ready.Remove(use.Leaf);
                }

                rule = -1;
            }

            foreach (var fact in growing.Values)
            {
                var (rows, columns) = (Count(), ColumnsFor(fact.Fact).SelectMany(c => c).ToList());
                Command("Concat", fact.Parts.Select(p => p.Rows), fact.Parts.Select(p => p.Columns), rows, columns);
                Hand((rows, columns), fact.Candidates);
                if (!fact.IsDense) Hand(fact.Next, fact.Known);
            }

            Command("Carry", from, to, countsFrom, countsTo);
        });

        foreach (var fact in growing.Values)
        {
            produced[fact.Fact.Name] = [fact.IsDense ? Compact(fact) : fact.Known];
            layouts.Tables.Remove(fact.Fact.Name);
        }

        foreach (var leaf in leaves.Values.SelectMany(l => l)) ready.Remove(leaf);

        void Hand((int Rows, IReadOnlyList<int> Columns) given, (int Rows, IReadOnlyList<int> Columns) taken)
        {
            from.AddRange(given.Columns);
            to.AddRange(taken.Columns);
            countsFrom.Add(given.Rows);
            countsTo.Add(taken.Rows);
        }
    }

    // Repeats that only say of rows that something is so need no lists of what is new. Every rule looks at all of its rows
    // in every round, which is one kernel over tables that never move.

    static bool CanSweep(Repeat repeat, Dictionary<string, Growing> growing) =>
        growing.Values.All(f => f.IsFlag) && repeat.Rules.All(r => StepsOf(r.Rows, growing) is not null);

    /// <summary>What a rule does to each row by itself, after something finished or a growing fact. Null if it does more than that.</summary>
    static (Relation From, IReadOnlyList<Relation> Steps)? StepsOf(Relation rows, Dictionary<string, Growing> growing)
    {
        var steps = new List<Relation>();
        while (rows is not Unit && Reads(rows, growing) && rows is not Scan)
        {
            steps.Insert(0, rows);
            switch (rows)
            {
                case Filter filter: rows = filter.Input; break;
                case Let let: rows = let.Input; break;
                case Present present: rows = present.Input; break;
                default: return null;
            }
        }

        return (rows, steps);
    }

    void Sweep(Repeat repeat, Dictionary<string, Growing> growing)
    {
        var frames = repeat.Rules.ToDictionary(r => r, r =>
        {
            var from = StepsOf(r.Rows, growing)!.Value.From;
            return Reads(from, growing) ? null : Rows(from, VariablesOf([r]));
        });
        HashSet<string> scanned = [.. Nodes.All(repeat).OfType<Scan>().Select(s => s.Table)];
        foreach (var fact in growing.Values) Begin(fact, scanned.Contains(fact.Fact.Name), isSwept: true);
        var (all, news, rounds, changed) = (Count(), Count(), Count(), Column());
        Fill(changed, One, 0);

        // What each rule marks, if its rows are the first ones in the kernel that computes it.
        void Follow(KernelWriter w, Rule step, Action<Leaf, FactTable, Leaf> found)
        {
            var (from, steps) = StepsOf(step.Rows, growing)!.Value;
            var holds = w.Bool(true);
            if (frames[step] is { } frame)
            {
                w.Bind(frame.Variables);
            }
            else
            {
                var scan = (Scan)from;
                w.Bind(new Dictionary<int, Source> { [scan.Row.Id] = new(scan.Row.Type, []) });
                holds = w.Op(BinaryKind.GreaterOrEqual, w.Column(layouts.Tables[scan.Table].Index), w.Int(0));
            }

            foreach (var part in steps)
            {
                switch (part)
                {
                    case Filter filter: holds = w.Op(BinaryKind.And, holds, w.Evaluate(filter.Condition).Only); break;
                    case Let let: w.Define(let.Variable.Id, w.Evaluate(let.Value)); break;
                    case Present present:
                        var optional = w.Evaluate(present.Optional);
                        holds = w.Op(BinaryKind.And, holds, optional.Leaves[0]);
                        w.Define(present.Value.Id, optional.Part(1, present.Value.Type, optional.Leaves.Count - 1));
                        break;
                }
            }

            var emit = (Emit)step.Output;
            found(holds, growing[emit.Fact].Fact, w.Evaluate(emit.Columns[0]).Only);
        }

        int RowsOf(Rule step) => frames[step]?.Rows ?? layouts.Tables[((Scan)StepsOf(step.Rows, growing)!.Value.From).Table].Rows;

        // What is so from the start is marked once.
        foreach (var fact in growing.Values)
            foreach (var part in produced[fact.Fact.Name])
                Command("Claim", part.Columns[0], part.Rows, layouts.Tables[fact.Fact.Name].Index);
        Mark([.. repeat.Rules.Where(r => !Reads(r, growing))], 1);
        var spreading = repeat.Rules.Where(r => Reads(r, growing)).ToList();
        if (spreading.Count > 0)
        {
            foreach (var step in spreading) Command("Tally", all, RowsOf(step));
            Loop(0, false, () =>
            {
                Mark(spreading, 4);
                Command("Break", new List<int> { news });
            });
        }

        // At the end every row that ever marked something still would.
        var looking = repeat.Rules.Where(r => frames[r] is null || spreading.Contains(r)).ToList();
        var counted = looking.Count == 0 ? [] : CountOf([.. looking.Select(step => (RowsOf(step), (Func<KernelWriter, Leaf>)(w =>
        {
            Leaf? result = null;
            Follow(w, step, (holds, _, _) => result = holds);
            return result!.Value;
        })))]);
        foreach (var step in repeat.Rules)
            rules.Add((step.Name, looking.IndexOf(step) is >= 0 and var i ? counted[i] : RowsOf(step), RowNumber, spreading.Contains(step) ? rounds : One));

        foreach (var fact in growing.Values)
        {
            produced[fact.Fact.Name] = [Existing(fact) is var (rows, row) ? (rows, [row]) : default];
            finished.Add(fact.Fact.Name);
            layouts.Tables.Remove(fact.Fact.Name);
        }

        void Mark(IReadOnlyList<Rule> steps, int times)
        {
            if (steps.Count == 0) return;
            var total = all;
            if (times == 1)
            {
                total = Count();
                foreach (var step in steps) Command("Tally", total, RowsOf(step));
            }

            var parts = steps.Select(step => (RowsOf(step), (Action<KernelWriter>)(w =>
                Follow(w, step, (holds, fact, row) => w.Mark(holds, layouts.Tables[fact.Name].Index, row, changed))))).ToList();
            List<int> marks = [.. growing.Values.Select(f => layouts.Tables[f.Fact.Name].Index)];
            var (reads, looked) = isGpu
                ? webGpu.AddSweep(parts, [.. marks, changed], total, isCount: false)
                : cpu.AddSweep(parts, [.. marks, changed], isCount: false);
            Command("Sweep", kernels++, total, reads, looked, marks, changed, news, times == 1 ? Count() : rounds, times);
        }
    }

    /// <summary>Facts whose rows are already in order and different.</summary>
    readonly HashSet<string> finished = [];

    void Produce(Rule step, Dictionary<string, Growing> growing)
    {
        var part = Emitted(step, (Emit)step.Output);
        growing[((Emit)step.Output).Fact].Parts.Add(part);
        Command("Tally", rules[rule].Rows, part.Rows);
    }

    static bool Reads(object part, Dictionary<string, Growing> growing) => Nodes.All(part).Any(n => n switch
    {
        Scan scan => growing.ContainsKey(scan.Table),
        FactOf fact => growing.ContainsKey(fact.Fact),
        ColumnOf column => growing.ContainsKey(column.Table),
        _ => false,
    });

    /// <summary>The largest parts of a relation that read nothing unfinished.</summary>
    static IEnumerable<Relation> Finished(Relation relation, Dictionary<string, Growing> growing) =>
        relation is Unit ? []
        : !Reads(relation, growing) ? [relation]
        : Nodes.Children(relation).OfType<Relation>().SelectMany(r => Finished(r, growing));

    /// <summary>Whether a rule gives nothing as long as there are no facts.</summary>
    static bool NeedsFacts(Rule step, Dictionary<string, Growing> growing) => Nodes.All(step.Rows).Any(n => n switch
    {
        Scan scan => growing.ContainsKey(scan.Table),
        Present { Optional: FactOf fact } => growing.ContainsKey(fact.Fact),
        Members { Set: FactOf fact } => growing.ContainsKey(fact.Fact),
        _ => false,
    });

    /// <summary>Makes the table of a fact that nothing is known of yet.</summary>
    /// <param name="isScanned">Whether its columns are read, and not only whether it is so.</param>
    void Begin(Growing growing, bool isScanned = true, bool isSwept = false)
    {
        var fact = growing.Fact;
        var columns = ColumnsFor(fact);
        var flat = columns.SelectMany(c => c).ToList();
        if (growing.IsDense)
        {
            var rows = KeyRows(fact);
            growing.Known = (rows, flat);
            var layout = new TableLayout(fact, rows, columns) { Index = Column() };
            if (growing.IsFlag)
            {
                // A row's own number is the only thing the fact can say of it.
                if (isScanned) Command("Scatter", RowNumber, RowNumber, rows, rows, flat[0], 0);
                if (!isSwept) Fill(growing.Claims, rows, -1);
            }
            else
            {
                foreach (var column in flat) Fill(column, rows, 0);
            }

            Fill(layout.Index, rows, -1);
            layouts.Tables.Add(fact.Name, layout);
            scattered.Add(layout);
            return;
        }

        growing.Known = (Count(), flat);
        Command("Concat", new List<int>(), new List<IReadOnlyList<int>>(), growing.Known.Rows, flat);
        var empty = new TableLayout(fact, growing.Known.Rows, columns);
        layouts.Tables.Add(fact.Name, empty);
        if (!readThroughRow.Contains(fact.Name)) return;
        (empty.First, empty.Count) = (Column(), Column());
        Fill(empty.First, KeyRows(fact), 0);
        Fill(empty.Count, KeyRows(fact), 0);
    }

    void Fill(int column, int rows, int value) => Command("Scatter", RowNumber, RowNumber, never, rows, column, value);

    /// <summary>Combines candidates with what is known, and finds what is new.</summary>
    void Combine(Growing growing)
    {
        if (growing.IsFlag) CombineFlags(growing);
        else if (growing.IsDense) CombineInPlace(growing);
        else CombineSorted(growing);
    }

    List<Source> SourcesOf(FactTable fact, IReadOnlyList<int> flat)
    {
        var next = 0;
        return [.. fact.Columns.Select((c, i) => new Source(c.Type, [.. layouts.Storage(fact, i).Select(_ => flat[next++])]))];
    }

    /// <summary>Of the candidates that say the same, one is new if nothing said so before.</summary>
    void CombineFlags(Growing growing)
    {
        var (rows, flat) = growing.Candidates;
        var index = layouts.Tables[growing.Fact.Name].Index;
        Command("Claim", flat[0], rows, growing.Claims);
        var isNew = Column();
        Apply(new(rows, NoVariables), [isNew], w =>
        {
            var row = w.Column(flat[0]);
            w.Store(isNew, w.Op(
                BinaryKind.And, w.Op(BinaryKind.Less, w.ColumnAt(index, row), w.Int(0)),
                w.Op(BinaryKind.Equal, w.ColumnAt(growing.Claims, row), w.Here)));
        });
        var (kept, place) = Keep(isNew, rows);
        var added = Take(place, kept, [flat[0]])[0];
        Command("Scatter", added, added, kept, growing.Known.Rows, index, "null");
        growing.New = growing.Changed = (kept, added);
    }

    void CombineInPlace(Growing growing)
    {
        var fact = growing.Fact;
        var (rows, flat) = growing.Candidates;
        var sources = SourcesOf(fact, flat);
        var words = Words(new(rows, NoVariables), w => sources.SelectMany(s => w.Words(w.Read(s))), sources.Sum(s => WordCount(s.Type)));
        var order = Sort(words, rows);
        var (groups, start) = Groups([words[0]], order, rows);
        if (fact.Combine == Combining.Only) RequireOne(fact, groups, Groups(words, order, rows).Groups);
        var best = Take(Pick(order, start, groups, last: fact.Combine is Combining.Max or Combining.Any), groups, flat);

        var layout = layouts.Tables[fact.Name];
        var (given, held) = (SourcesOf(fact, best).Skip(fact.Keys).ToList(), layout.Columns.Skip(fact.Keys).ToList());
        var (isNew, conflicts) = (Column(), fact.Combine == Combining.Only ? Column() : RowNumber);
        Apply(new(groups, NoVariables), conflicts < 0 ? [isNew] : [isNew, conflicts], w =>
        {
            var row = w.Column(best[0]);
            var isMissing = w.Op(BinaryKind.Less, w.ColumnAt(layout.Index, row), w.Int(0));

            // The words of a value order it.
            var (isLess, isEqual) = (w.Bool(false), w.Bool(true));
            for (var i = 0; i < given.Count; i++)
            {
                var (now, before) = (w.Words(w.Read(given[i])), w.Words(w.ReadAt(new(given[i].Type, held[i]), row)));
                for (var j = 0; j < now.Count; j++)
                {
                    isLess = w.Op(BinaryKind.Or, isLess, w.Op(BinaryKind.And, isEqual, w.Op(BinaryKind.Less, now[j], before[j])));
                    isEqual = w.Op(BinaryKind.And, isEqual, w.Op(BinaryKind.Equal, now[j], before[j]));
                }
            }

            var isBetter = fact.Combine switch
            {
                Combining.Only => w.Bool(false),
                Combining.Any or Combining.Max => w.Not(w.Op(BinaryKind.Or, isLess, isEqual)),
                _ => isLess,
            };
            w.Store(isNew, w.Op(BinaryKind.Or, isMissing, isBetter));
            if (conflicts >= 0) w.Store(conflicts, w.Not(w.Op(BinaryKind.Or, isMissing, isEqual)));
        });
        if (conflicts >= 0) RequireOne(fact, never, Keep(conflicts, groups).Rows);

        var (kept, index) = Keep(isNew, groups);
        var final = Take(index, kept, best);
        for (var i = 0; i < final.Count; i++) Command("Scatter", final[0], final[i], kept, layout.Rows, growing.Known.Columns[i], "null");
        Command("Scatter", final[0], final[0], kept, layout.Rows, layout.Index, "null");
        growing.New = growing.Changed = (kept, final[0]);
    }

    void CombineSorted(Growing growing)
    {
        var fact = growing.Fact;
        var (rows, columns) = (Count(), ColumnsFor(fact));
        var flat = columns.SelectMany(c => c).ToList();
        (int Rows, IReadOnlyList<int> Columns)[] parts = [growing.Known, growing.Candidates];
        Command("Concat", parts.Select(p => p.Rows), parts.Select(p => p.Columns), rows, flat);

        // Among equal rows the first is the one that was known, because sorting keeps their order.
        var sources = SourcesOf(fact, flat);
        var words = Words(new(rows, NoVariables), w => sources.SelectMany(s => w.Words(w.Read(s))), sources.Sum(s => WordCount(s.Type)));
        var order = Sort(words, rows);
        var (members, memberStart) = Groups(words, order, rows);
        var member = Pick(order, memberStart, members, last: false);
        if (fact.Combine != Combining.Union || fact.Limit > 0)
        {
            var keyWords = words.Take(sources.Take(fact.Keys).Sum(s => WordCount(s.Type)));
            var (keys, start) = Groups(Take(member, members, [.. keyWords]), RowNumber, members);
            if (fact.Combine == Combining.Only) RequireOne(fact, keys, members);
            if (fact.Combine == Combining.Union)
            {
                // One member more than the limit is enough to know that the set is unknown.
                var size = Column();
                Apply(new(keys, NoVariables), [size], w => w.Store(size, w.Op(
                    BinaryKind.Min, w.Op(BinaryKind.Subtract, w.Column(start, after: 1), w.Column(start)), w.Int(fact.Limit + 1))));
                (members, _, var place) = Expand(start, size, keys);
                member = Take(place, members, [member])[0];
            }
            else
            {
                member = Take(Pick(RowNumber, start, keys, last: fact.Combine is Combining.Max or Combining.Any), keys, [member])[0];
                members = keys;
            }
        }

        growing.Next = (members, Take(member, members, flat));
        var isNew = Column();
        Apply(new(members, NoVariables), [isNew], w => w.Store(isNew, w.Op(BinaryKind.GreaterOrEqual, w.Column(member), w.RowCount(growing.Known.Rows))));
        growing.New = Keep(isNew, members);

        var layout = new TableLayout(fact, members, [.. SourcesOf(fact, growing.Next.Columns).Select(s => s.Columns)]);
        layouts.Tables[fact.Name] = layout;
        if (!readThroughRow.Contains(fact.Name)) return;

        var key = growing.Next.Columns[0];
        var (sets, setStart) = Groups([key], RowNumber, members);
        var (row, count) = (Column(), Column());
        Apply(new(sets, NoVariables), [row, count], w =>
        {
            var begin = w.Column(setStart);
            var size = w.Op(BinaryKind.Subtract, w.Column(setStart, after: 1), begin);
            w.Store(row, w.ColumnAt(key, begin));
            w.Store(count, fact.Limit == 0 ? size : w.If(w.Op(BinaryKind.Greater, size, w.Int(fact.Limit)), w.Int(-1), size));
        });
        (layout.First, layout.Count) = (Column(), Column());
        Command("Scatter", row, setStart, sets, KeyRows(fact), layout.First, 0);
        Command("Scatter", row, count, sets, KeyRows(fact), layout.Count, 0);

        var changed = Take(growing.New.Place, growing.New.Rows, [key])[0];
        var (rowsChanged, changedStart) = Groups([changed], RowNumber, growing.New.Rows);
        growing.Changed = (rowsChanged, Take(Pick(RowNumber, changedStart, rowsChanged, last: false), rowsChanged, [changed])[0]);
    }

    void RequireOne(FactTable fact, int expected, int actual) =>
        Command("MustEqual", expected, actual, $"\"There must be one value for each {Reading.ProgramReader.LastName(fact.Name)}, but rules gave two.\"");

    /// <summary>The rows of a table that has a place for every row that could have the fact.</summary>
    (int Rows, IReadOnlyList<int> Columns) Compact(Growing growing)
    {
        var (rows, index) = Existing(growing);
        return (rows, Take(index, rows, growing.Known.Columns));
    }

    (int Rows, int Index) Existing(Growing growing)
    {
        var layoutIndex = layouts.Tables[growing.Fact.Name].Index;
        var flags = Column();
        Apply(new(growing.Known.Rows, NoVariables), [flags], w => w.Store(flags, w.Op(BinaryKind.GreaterOrEqual, w.Column(layoutIndex), w.Int(0))));
        return Keep(flags, growing.Known.Rows);
    }

    /// <summary>One way to run a rule in a round.</summary>
    /// <param name="Leaf">The part of its rows that gives only those that something new concerns, or null to run it on everything.</param>
    /// <param name="Referrers">How to find them from the rows whose fact is new. Without it, they are the new facts themselves.</param>
    sealed record Use(Relation? Leaf, string Fact, Referrers? Referrers)
    {
        /// <summary>Whether the leaf's rows are those that the new facts are about, and not the facts.</summary>
        public bool IsAbout { get; init; }
    }

    /// <summary>One run for each place where a rule reads a growing fact.</summary>
    IReadOnlyList<Use> Uses(
        Rule step, Dictionary<string, Growing> growing, IReadOnlyList<Relation> leaves, Dictionary<(Relation, Expr, string), Referrers> cached)
    {
        var nodes = Nodes.All(step).ToList();
        var uses = nodes.OfType<Scan>().Where(s => growing.ContainsKey(s.Table)).Select(s => new Use(s, s.Table, null)).ToList();
        foreach (var fact in nodes.OfType<FactOf>().Where(f => growing.ContainsKey(f.Fact)).Distinct())
        {
            // The row of a growing fact is found by itself.
            if (!isGpu && fact.Row is Local own && nodes.OfType<Scan>().FirstOrDefault(s => s.Row.Equals(own)) is { } scan && growing.ContainsKey(scan.Table))
            {
                uses.Add(new(scan, fact.Fact, null) { IsAbout = true });
                continue;
            }

            // The rows that read a fact are found from it if only one finished part says which fact they read.
            if (LeafOf(fact.Row, step.Rows, growing, leaves) is not { } leaf) return [new(null, fact.Fact, null)];
            var table = ((RefType)growing[fact.Fact].Fact.Columns[0].Type).Table;
            if (!cached.TryGetValue((leaf, fact.Row, table), out var referrers))
                cached.Add((leaf, fact.Row, table), referrers = Refer(leaf, fact.Row, step.Rows, layouts.Tables[table].Rows));
            uses.Add(new(leaf, fact.Fact, referrers));
        }

        return uses;
    }

    /// <summary>What defines a variable outside the leaves, if it is an expression.</summary>
    static Expr? DefinitionOf(int variable, Relation rows) => Nodes.All(rows).Select(n => n switch
    {
        Let let when let.Variable.Id == variable => let.Value,
        Present present when present.Value.Id == variable => new ValueOf(present.Value.Type, present.Optional),
        _ => null,
    }).FirstOrDefault(e => e is not null);

    /// <summary>The one leaf that decides a value, or null if there is none.</summary>
    Relation? LeafOf(Expr value, Relation rows, Dictionary<string, Growing> growing, IReadOnlyList<Relation> leaves)
    {
        if (Reads(value, growing)) return null;
        Relation? found = null;
        foreach (var variable in VariablesOf([value]))
        {
            var leaf = leaves.FirstOrDefault(l => ready[l].Variables.ContainsKey(variable))
                ?? (DefinitionOf(variable, rows) is { } definition ? LeafOf(definition, rows, growing, leaves) : null);
            if (leaf is null || (found is not null && !ReferenceEquals(found, leaf))) return null;
            found = leaf;
        }

        return found;
    }

    Referrers Refer(Relation leaf, Expr reference, Relation rows, int targets)
    {
        var frame = new Frame(ready[leaf].Rows, new(ready[leaf].Variables));
        Define(reference);
        var (key, exists) = (Column(), Column());
        Apply(frame, [key, exists], w =>
        {
            // A reference that is missing may be anything here. The rule itself will drop its row.
            var row = w.Evaluate(reference).Only;
            w.Store(key, row);
            w.Store(exists, w.Op(BinaryKind.And, w.Op(BinaryKind.GreaterOrEqual, row, w.Int(0)), w.Op(BinaryKind.Less, row, w.RowCount(targets))));
        });
        var (kept, index) = Keep(exists, frame.Rows);
        var keys = Take(index, kept, [key]);
        var order = Sort(keys, kept);
        var (groups, start) = Groups(keys, order, kept);
        var target = Take(Pick(order, start, groups, last: false), groups, keys)[0];
        var count = Column();
        Apply(new(groups, NoVariables), [count], w => w.Store(count, w.Op(BinaryKind.Subtract, w.Column(start, after: 1), w.Column(start))));
        var (firsts, counts) = (Column(), Column());
        Command("Scatter", target, start, groups, targets, firsts, 0);
        Command("Scatter", target, count, groups, targets, counts, 0);
        return new(leaf, firsts, counts, Take(order, kept, [index])[0]);

        void Define(Expr value)
        {
            foreach (var variable in VariablesOf([value]))
            {
                if (frame.Variables.ContainsKey(variable)) continue;
                var definition = DefinitionOf(variable, rows)!;
                Define(definition);
                frame.Variables[variable] = Compute(frame, definition);
            }
        }
    }

    /// <summary>The rows of a leaf that something new concerns.</summary>
    Frame Seed(Use use, Dictionary<string, Growing> growing)
    {
        var fact = growing[use.Fact];
        if (use.IsAbout) return new(fact.Changed.Rows, new() { [((Scan)use.Leaf!).Row.Id] = new(((Scan)use.Leaf).Row.Type, [fact.Changed.Row]) });
        if (use.Referrers is not { } referrers)
            return new(fact.New.Rows, new() { [((Scan)use.Leaf!).Row.Id] = new(((Scan)use.Leaf).Row.Type, [fact.New.Place]) });

        var bounds = Take(fact.Changed.Row, fact.Changed.Rows, [referrers.First, referrers.Count]);
        var (rows, _, place) = Expand(bounds[0], bounds[1], fact.Changed.Rows);
        var all = ready[use.Leaf!];
        return Gather(all, Take(place, rows, [referrers.Rows])[0], rows, [.. all.Variables.Keys]);
    }
}
