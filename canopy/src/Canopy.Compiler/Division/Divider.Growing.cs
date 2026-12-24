using Canopy.Compiler.Plan;
using CommandKind = Canopy.Compiler.Rules.CommandKind;
using GrownCombine = Canopy.Parallel.GrownCombine;
using Rounds = Canopy.Parallel.Rounds;

namespace Canopy.Compiler.Division;

/// <summary>
/// Repeats. Each fact is a table that only gets longer, so a row keeps its number. Each round
/// first adds what is new among the last one's candidates. Then each rule runs once for each place where it reads a
/// growing fact, with only what is new there. When nothing was new, the repeat is finished.
/// </summary>
sealed partial class Divider
{
    int grownFacts;

    /// <summary>For finished facts that state a nesting: the column of how deep each row is.</summary>
    readonly Dictionary<string, int> nestings = [];

    void Grow(Repeat given)
    {
        var repeat = Separated(given);
        foreach (var helper in repeat.Grows.Where(helpers.ContainsKey)) produced.Add(helper, []);

        // Repeats have no other form, so without merging only everything else is a kernel for each step.
        var wasMerged = isMerged;
        isMerged = true;
        var growing = repeating = repeat.Grows.ToDictionary(f => f, f => new Growing(Fact(f)));

        // What does not depend on the repeat is computed once.
        var leaves = new Dictionary<Rule, List<Relation>>();
        foreach (var step in repeat.Rules) leaves.Add(step, [.. Finished(step.Rows, growing)]);
        foreach (var leaf in repeat.Rules.SelectMany(step => leaves[step].Select(rows => (Rows: rows, Step: step))).GroupBy(l => l.Rows, l => l.Step, ready.Comparer))
            ready.Add(leaf.Key, Rows(leaf.Key, VariablesOf([.. leaf])));
        foreach (var fact in growing.Values)
        {
            var columns = ColumnsFor(fact.Fact);
            var isSet = fact.Fact.Combine == Combining.Union;
            fact.Known = (Count(), [.. columns.SelectMany(c => c), .. fact.Fact.Nesting > 0 ? [Column()] : new int[0]]);
            fact.New = (Count(), Column());
            if (IsAboutRow(fact.Fact)) fact.Changed = (Count(), Column());
            layouts.Tables.Add(fact.Fact.Name, Layout(fact, columns));
        }

        var drives = repeat.Rules.ToDictionary(r => r, r => DrivesOf(r, leaves[r]));
        if (CanFlow(repeat, growing, drives)) Flow(repeat, growing, drives);
        else GrowInRounds(repeat, growing, drives);
        foreach (var leaf in leaves.Values.SelectMany(l => l)) ready.Remove(leaf);
        foreach (var helper in growing.Keys.Where(helpers.ContainsKey).ToList())
        {
            growing.Remove(helper);
            layouts.Tables.Remove(helper);
            produced.Remove(helper);
        }

        if (growing.Values.Any(f => f.Fact.Nesting > 0))
        {
            Settle(growing);
        }
        else
        {
            // A growing table has room for more rows than there are.
            foreach (var fact in growing.Values)
            {
                if (fact.Fact.AtMostOnePerRow)
                {
                    produced[fact.Fact.Name] = [InOrder(fact.Fact, layouts.Tables[fact.Fact.Name].Index, fact.Known.Columns)];
                    finished.Add(fact.Fact.Name);
                    continue;
                }

                var (rows, columns) = (Count(), ColumnsFor(fact.Fact).SelectMany(c => c).ToList());
                Command(CommandKind.Concat, new List<int> { fact.Known.Rows }, new List<IReadOnlyList<int>> { fact.Known.Columns }, rows, columns);
                produced[fact.Fact.Name] = [(rows, columns)];
            }
        }

        foreach (var fact in growing.Values) layouts.Tables.Remove(fact.Fact.Name);
        isMerged = wasMerged;
        repeating = [];
        sides.Clear();
        concerned.Clear();
        concernedGrowing.Clear();
    }

    /// <summary>Lets facts grow round by round, with kernels of its own for each rule.</summary>
    void GrowInRounds(Repeat repeat, Dictionary<string, Growing> growing, Dictionary<Rule, IReadOnlyList<Drive>> drives)
    {
        // Nothing is known yet, so only rules that do not wait for a fact give anything.
        foreach (var fact in growing.Values)
        {
            fact.Candidates = (never, [.. ColumnsFor(fact.Fact).SelectMany(c => c)]);
            Command(CommandKind.Concat, new List<int>(), new List<IReadOnlyList<int>>(), Count(), fact.Candidates.Columns);
        }

        Merge();
        var numbers = new Dictionary<Rule, int>();
        foreach (var step in repeat.Rules)
        {
            // What a helper costs is no cost of a rule that anyone wrote.
            numbers.Add(step, rule = helpers.ContainsKey(((Emit)step.Output).Fact) ? -1 : rules.Count);
            if (rule >= 0) rules.Add((step.Name, Count(), RowNumber, Count()));
            if (!NeedsFacts(step, growing)) Produce(step, growing);
            rule = -1;
        }

        foreach (var fact in growing.Values)
        {
            // Rules outside the repeat may have produced some too.
            fact.Parts.AddRange(produced[fact.Fact.Name]);
            fact.Candidates = (Count(), [.. ColumnsFor(fact.Fact).SelectMany(c => c)]);
            Command(CommandKind.Concat, fact.Parts.Select(p => p.Rows), fact.Parts.Select(p => p.Columns), fact.Candidates.Rows, fact.Candidates.Columns);
            fact.Parts.Clear();
        }

        var preferred = isGpu ? null : PreferenceOf(repeat, growing);
        List<int> from = [], to = [], countsFrom = [], countsTo = [];
        Loop(0, Rounds.Waits, () =>
        {
            Merge();
            if (preferred is var (isLargest, improving)) Command(CommandKind.Prefer, growing.Values.Select(f => layouts.Tables[f.Fact.Name].Grown), isLargest, improving, growing.Values.SelectMany(f => IsAboutRow(f.Fact) ? new[] { f.New.Place, f.Changed.Row } : [f.New.Place]));
            Command(CommandKind.Break, growing.Values.Select(f => f.New.Rows));
            foreach (var step in repeat.Rules)
            {
                rule = numbers[step];
                if (drives[step].Count > 0 && rule >= 0) Command(CommandKind.Tally, rules[rule].Rounds, One);
                foreach (var begin in drives[step])
                {
                    drive = begin.Leaf is null ? null : begin;
                    Produce(step, growing);
                    drive = null;
                }

                rule = -1;
            }

            foreach (var fact in growing.Values)
            {
                var (rows, columns) = (Count(), ColumnsFor(fact.Fact).SelectMany(c => c).ToList());
                Command(CommandKind.Concat, fact.Parts.Select(p => p.Rows), fact.Parts.Select(p => p.Columns), rows, columns);
                from.AddRange(columns);
                to.AddRange(fact.Candidates.Columns);
                countsFrom.Add(rows);
                countsTo.Add(fact.Candidates.Rows);
                fact.Parts.Clear();
            }

            Command(CommandKind.Carry, from, to, countsFrom, countsTo);
        });

        void Merge()
        {
            foreach (var fact in growing.Values) this.Merge(fact);

            // Merging may have added rows that facts merged before can be about.
            foreach (var fact in growing.Values)
                if (IsAboutRow(fact.Fact) && growing.ContainsKey(((RefType)fact.Fact.Columns[0].Type).Table))
                    Command(CommandKind.Cover, layouts.Tables[fact.Fact.Name].Grown, KeyRows(fact.Fact), PlacesOf(fact.Fact));
        }
    }

    /// <summary>Goes over the rows that facts are about, which gives the facts in their order.</summary>
    (int Rows, IReadOnlyList<int> Columns) InOrder(FactTable fact, int index, IReadOnlyList<int> columns)
    {
        var inOrder = columns.Select(c => Column(storage[c])).ToList();
        var made = Make(
            new(new(KeyRows(fact), NoVariables), [new(w => w.Require(IsRow(w, w.Column(index))), _ => { })], []), inOrder,
            w => columns.Select(c => w.ColumnAt(c, w.Column(index), storage[c] == 'w' ? Primitive.I64 : Primitive.I32)));
        return (made, inOrder);
    }

    /// <summary>
    /// Finishes a fact about a row. Each candidate goes to the place of its row, where the best one stays. That takes one
    /// look at each and needs no sorting.
    /// </summary>
    void FinishByRow(FactTable fact, int rows, IReadOnlyList<int> flat)
    {
        if (!isGpu)
        {
            var values = SourcesOf(fact, flat).Skip(fact.Keys).ToList();
            var decides = fact.Combine == Combining.Only ? [.. flat.Skip(1)] : Words(new(rows, NoVariables), w => values.SelectMany(s => w.Words(w.Read(s))), values.Sum(s => WordCount(s.Type)));
            List<int> final = [.. flat.Select(c => Column(storage[c]))];
            var index = readThroughRow.Contains(fact.Name) ? Column() : -1;
            var settled = Count();
            Command(CommandKind.Settle, rows, flat, decides, CombineOf(fact), KeyRows(fact), settled, final, index, OnlyOne(fact));
            Place(fact, settled, final).Index = index;
            return;
        }

        var growing = new Growing(fact) { Known = (Count(), [.. flat.Select(c => Column(storage[c]))]), New = (Count(), Column()), Changed = (Count(), Column()), Candidates = (rows, flat) };
        var layout = Layout(growing, [.. SourcesOf(fact, growing.Known.Columns).Select(s => s.Columns)]);
        layouts.Tables.Add(fact.Name, layout);
        Merge(growing);
        layouts.Tables.Remove(fact.Name);
        var (made, columns) = InOrder(fact, layout.Index, growing.Known.Columns);
        Find(Place(fact, made, columns), columns[0]);
    }

    /// <summary>A growing table, with whatever finds its facts.</summary>
    TableLayout Layout(Growing growing, IReadOnlyList<IReadOnlyList<int>> columns)
    {
        var fact = growing.Fact;
        var (isAboutRow, isSet) = (IsAboutRow(fact), fact.Combine == Combining.Union);
        int If(bool isNeeded) => isNeeded ? Column() : -1;

        // The words of a key are compared only if a hash finds it, and those of a value only if one can be better.
        var keyWords = fact.Columns.Take(fact.Keys).Sum(c => WordCount(c.Type));
        var words = fact.Columns.Sum(c => WordCount(c.Type));
        return new(fact, growing.Known.Rows, columns)
        {
            Grown = grownFacts++,
            Index = If(isAboutRow && !isSet),
            First = If(isAboutRow && isSet),
            Count = If(isAboutRow && isSet),

            // A set's first member is its place in the table, where the key says whose it is.
            Owners = columns.FirstOrDefault()?[0] ?? -1,
            Next = If(isAboutRow && isSet),
            Stamps = If(isGpu && isAboutRow && isSet),
            Slots = If(isGpu && (isSet || !isAboutRow)),
            Held = isGpu ? [.. Enumerable.Range(0, words).Select(i => If(isSet || !isAboutRow || i >= keyWords))] : [],
            Nesting = fact.Nesting > 0 ? growing.Known.Columns[growing.Known.Columns.Count - 1] : -1,
        };
    }

    static bool IsAboutRow(FactTable fact) => fact.Keys == 1 && fact.Columns[0].Type is RefType;

    /// <summary>The columns that find a fact by the row it is about.</summary>
    IReadOnlyList<int> PlacesOf(FactTable fact) =>
        layouts.Tables[fact.Name] is var layout && fact.Combine == Combining.Union ? [.. new[] { layout.First, layout.Count, layout.Stamps }.Where(c => c >= 0)] : [layout.Index];

    static GrownCombine CombineOf(FactTable fact) => fact.Combine switch
    {
        Combining.Union => GrownCombine.Union,
        Combining.Only => GrownCombine.Only,
        _ when !fact.HasValue => GrownCombine.None,
        Combining.Any or Combining.Max => GrownCombine.Largest,
        _ => GrownCombine.Smallest,
    };

    static string OnlyOne(FactTable fact) => $"There must be one value for each {Reading.ProgramReader.LastName(fact.Name)}, but rules gave two.";

    void Merge(Growing growing)
    {
        var fact = growing.Fact;
        var (rows, flat) = growing.Candidates;
        var sources = SourcesOf(fact, flat);
        var layout = layouts.Tables[fact.Name];
        var from = flat.ToList();
        if (fact.Nesting > 0)
        {
            var depth = Column();
            Apply(new(rows, NoVariables), [depth], w => w.Store(depth, Nesting(w, fact, [.. sources.Select(w.Read)])));
            if (isGpu) RequireNone(rows, w => w.Op(BinaryKind.Greater, w.Column(depth), w.Int(fact.Nesting)), TooDeep(fact));
            from.Add(depth);
        }

        var words = Words(new(rows, NoVariables), w => sources.SelectMany(s => w.Words(w.Read(s))), sources.Sum(s => WordCount(s.Type)));
        var keyWords = sources.Take(fact.Keys).Sum(s => WordCount(s.Type));
        var isAboutRow = IsAboutRow(fact);
        Command(CommandKind.Merge, layout.Grown, keyWords, words.Count - keyWords, CombineOf(fact), fact.Limit, fact.Nesting,
            isAboutRow ? KeyRows(fact) : RowNumber, rows, words, from, growing.Known.Rows, growing.Known.Columns,
            layout.Index, layout.First, layout.Count, layout.Next,
            growing.New.Rows, growing.New.Place, isAboutRow ? growing.Changed.Rows : 0, isAboutRow ? growing.Changed.Row : RowNumber,
            OnlyOne(fact),
            TooDeep(fact),
            layout.Slots, layout.Held, layout.Stamps);
    }

    static string TooDeep(FactTable fact) => $"A row of {Reading.ProgramReader.LastName(fact.Name)} is nested deeper than {fact.Nesting}, which is the nesting that the fact states.";

    /// <summary>How deep a row is nested, from the values of its columns.</summary>
    Leaf Nesting(KernelWriter w, FactTable fact, IReadOnlyList<Value> values)
    {
        var deepest = w.Int(0);
        for (var i = 0; i < fact.Columns.Count; i++)
        {
            if (RefOf(fact.Columns[i].Type) is not { } table || layouts.Tables[table] is not { Table: FactTable { Nesting: > 0 }, Nesting: var depths }) continue;
            var leaves = values[i].Leaves;
            var inside = w.Op(BinaryKind.Add, w.ColumnAtOrNothing(depths, leaves[leaves.Count - 1]), w.Int(1));
            deepest = w.Op(BinaryKind.Max, deepest, leaves.Count == 1 ? inside : w.If(leaves[0], inside, w.Int(0)));
        }

        return deepest;
    }

    static string? RefOf(PlanType type) => (type is OptionalType optional ? optional.Of : type) is RefType { Table: var table } ? table : null;

    /// <summary>
    /// Gives the rows of nested facts their final places: by how deep they are nested, and then by their columns. Rows of
    /// one depth refer only to rows that are nested less deep, whose places are known by then.
    /// </summary>
    void Settle(Dictionary<string, Growing> growing)
    {
        var nested = growing.Values.Where(f => f.Fact.Nesting > 0).ToList();
        var places = nested.ToDictionary(f => f.Fact.Name, _ => Column());
        var next = nested.ToDictionary(f => f.Fact.Name, _ => Count());
        foreach (var fact in nested) Fill(places[fact.Fact.Name], fact.Known.Rows, -1);
        var depth = Count();
        Loop(nested.Max(f => f.Fact.Nesting) + 1, Rounds.Waits, () =>
        {
            var found = nested.ConvertAll(fact =>
            {
                var (rows, known) = fact.Known;
                var flags = Column();
                Apply(new(rows, NoVariables), [flags], w => w.Store(flags, w.Op(BinaryKind.Equal, w.Column(known[known.Count - 1]), w.RowCount(depth))));
                return Keep(flags, rows);
            });

            // A row is nested one deeper than some row that it refers to, so where there is none at a depth there are none below.
            Command(CommandKind.Break, found.Select(f => f.Rows));
            foreach (var (fact, (kept, index)) in nested.Zip(found))
            {
                var (rows, known) = fact.Known;
                var columns = Final(fact.Fact, kept, Take(index, kept, [.. known.Take(known.Count - 1)]), places);
                var sources = SourcesOf(fact.Fact, columns);
                var order = Sort(Words(new(kept, NoVariables), w => sources.SelectMany(s => w.Words(w.Read(s))), sources.Sum(s => WordCount(s.Type))), kept);
                var sorted = Take(order, kept, [index])[0];
                var place = Column();
                Apply(new(kept, NoVariables), [place], w => w.Store(place, w.Op(BinaryKind.Add, w.RowCount(next[fact.Fact.Name]), w.Here)));
                Command(CommandKind.Scatter, sorted, place, kept, rows, places[fact.Fact.Name], null);
                Command(CommandKind.Tally, next[fact.Fact.Name], kept);
            }

            Command(CommandKind.Tally, depth, One);
        });
        foreach (var fact in growing.Values)
        {
            var (rows, known) = fact.Known;
            if (!places.TryGetValue(fact.Fact.Name, out var place))
            {
                var all = Count();
                var copied = ColumnsFor(fact.Fact).SelectMany(c => c).ToList();
                Command(CommandKind.Concat, new List<int> { rows }, new List<IReadOnlyList<int>> { known }, all, copied);
                produced[fact.Fact.Name] = [(all, Final(fact.Fact, all, copied, places))];
                continue;
            }

            var inOrder = Column();
            Command(CommandKind.Scatter, place, RowNumber, rows, rows, inOrder, 0);
            var moved = Take(inOrder, rows, known);
            produced[fact.Fact.Name] = [(rows, Final(fact.Fact, rows, [.. moved.Take(moved.Count - 1)], places))];
            nestings[fact.Fact.Name] = moved[moved.Count - 1];
            finished.Add(fact.Fact.Name);
        }
    }

    /// <summary>A fact's columns, with references to nested rows changed to the rows' final places.</summary>
    IReadOnlyList<int> Final(FactTable fact, int rows, IReadOnlyList<int> flat, Dictionary<string, int> places)
    {
        var result = flat.ToList();
        var at = 0;
        foreach (var column in fact.Columns)
        {
            if (RefOf(column.Type) is { } table && places.TryGetValue(table, out var place))
            {
                var (from, to) = (flat[at], Column());
                Apply(new(rows, NoVariables), [to], w =>
                {
                    var row = w.Column(from);
                    w.Store(to, w.If(IsRow(w, row), w.ColumnAtOrNothing(place, row), w.Int(-1)));
                });
                result[at] = to;
            }

            at += layouts.Storage(column.Type).Length;
        }

        return result;
    }
}
