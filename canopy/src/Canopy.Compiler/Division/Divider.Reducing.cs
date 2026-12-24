using Canopy.Compiler.Plan;
using Parameter = Canopy.Compiler.Rules.Parameter;

namespace Canopy.Compiler.Division;

/// <summary>
/// What is known of each row of a table altogether: the largest, the smallest or the sum of what refers to it. Every row
/// has a place of its own for that from the start, so what refers to it is added there and nothing has to be put in order.
/// </summary>
sealed partial class Divider
{
    public static bool HasOneWord(Layouts layouts, PlanType type) => FactUses.HasOneWord(layouts, type);

    /// <summary>What the plan does with its facts.</summary>
    readonly FactUses uses;

    bool GoesToPlaces(FactTable fact) => uses.GoesToPlaces(fact);

    /// <summary>
    /// The places that a fact has for each row that it could be about: whether the row has any, and the columns of the values. A fact of which there
    /// must be only one value has that in the columns that it is stored in.
    /// </summary>
    (int IsThere, IReadOnlyList<int> Columns) PlacesOf(FactTable fact)
    {
        var (partition, table) = (divided.PartitionOf(plan, target), divided.NumberOf(fact.Name));
        int Of(Parameter parameter, int part) => NumberOf(partition, new(parameter, table, part));
        var type = fact.HasValue ? fact.Columns[fact.Keys].Type : null;
        if (fact.Combine == Combining.Only)
            return (type is RefType ? -1 : Of(Parameter.PlaceIsThere, 0), [.. layouts.Storage(type!).Select((_, leaf) => Of(Parameter.PlaceValue, leaf + 1))]);
        return (Of(Parameter.PlaceIsThere, 0), type is null ? [] : [Of(Parameter.PlaceValue, 1)]);
    }
}
