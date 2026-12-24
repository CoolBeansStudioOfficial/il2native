using Canopy.Compiler.Plan;
using CommandKind = Canopy.Compiler.Rules.CommandKind;
using GrownCombine = Canopy.Parallel.GrownCombine;
using Rounds = Canopy.Parallel.Rounds;

namespace Canopy.Compiler.Division;

/// <summary>
/// Tables that get longer, by whose rows facts are found while they still come. Rules divide the repeats that make them, and here are the
/// layouts that kernels read them by.
/// </summary>
sealed partial class Divider
{
    int grownFacts;

    /// <summary>For finished facts that state a nesting: the column of how deep each row is.</summary>
    readonly Dictionary<string, int> nestings = [];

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
}
