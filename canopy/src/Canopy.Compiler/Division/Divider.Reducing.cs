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

    /// <summary>The places that a fact has for each row that it could be about, as rules say: see <see cref="Rules.PlacePart"/>.</summary>
    (int IsThere, IReadOnlyList<int> Columns) PlacesOf(FactTable fact)
    {
        var (partition, table) = (divided.PartitionOf(plan, target), divided.NumberOf(fact.Name));
        var parts = divided.Places[(partition, fact.Name)].OrderBy(p => p.Part).ToList();
        int Of((Parameter As, int Part) one) => NumberOf(partition, new(one.As, table, one.Part));
        return (parts.Where(p => p.As == Parameter.PlaceIsThere).Select(Of).DefaultIfEmpty(-1).Single(), [.. parts.Where(p => p.As == Parameter.PlaceValue).Select(Of)]);
    }
}
