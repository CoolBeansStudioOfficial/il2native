using Canopy.Compiler.Plan;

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
