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

    static string OnlyOne(FactTable fact) => $"There must be one value for each {Reading.ProgramReader.LastName(fact.Name)}, but rules gave two.";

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
