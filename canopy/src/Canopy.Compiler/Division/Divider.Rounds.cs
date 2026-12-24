using Canopy.Compiler.Plan;
using Canopy.Compiler.Rules;
using CommandKind = Canopy.Compiler.Rules.CommandKind;

namespace Canopy.Compiler.Division;

/// <summary>Takes over what Canopy's own rules made of a repeat.</summary>
sealed partial class Divider
{
    /// <summary>The numbers of growing tables that rules name by theirs.</summary>
    readonly Dictionary<int, int> grownAs = [];

    /// <summary>For the rules of a repeat, by the numbers of their nodes and of their owners: which of the rules it is whose cost is told, or -1.</summary>
    readonly Dictionary<int, int> costs = [], costsOf = [];

    int GrownAs(int number) => grownAs.TryGetValue(number, out var known) ? known : grownAs[number] = grownFacts++;

    /// <summary>Adds the commands of a repeat, and takes over the tables that it leaves.</summary>
    void Take(PlanDivision.Step step)
    {
        foreach (var (owner, node, rule, isHelper) in step.Rules)
        {
            costs[node] = costsOf[owner] = isHelper ? -1 : rules.Count;
            if (!isHelper) rules.Add((rule.Name, Count(), RowNumber, step.Flows.Count > 0 ? One : Count()));
        }

        Add(step);
        foreach (var left in step.Left)
        {
            var fact = (FactTable)divided!.Declared[divided.Grown[left.Fact.Index]];
            produced[fact.Name] = [(NumberOf(step.Partition, left.Rows), ColumnsAt(step.Partition, left.First, fact))];
            if (fact.Nesting > 0) nestings[fact.Name] = NumberOf(step.Partition, left.First with { Part = Unfolding.DepthPart });
            if (left.IsInOrder) finished.Add(fact.Name);
        }

        foreach (var fact in step.Grows) layouts.Tables.Remove(divided!.Declared[divided.Grown[fact]].Name);
    }

    /// <summary>The columns of a fact that a command makes, or changes.</summary>
    IReadOnlyList<int> ColumnsAt(int partition, Label first, FactTable fact) =>
        [.. fact.Columns.SelectMany((_, column) => layouts.Storage(fact, column).Select((_, leaf) => NumberOf(partition, first with { Part = Labels.PartOf(column, leaf) })))];

    /// <summary>Says where a growing table is, which its first merge makes.</summary>
    void PlaceGrown(ILookup<Parameter, Argument> given)
    {
        int Of(Parameter parameter) => given[parameter].Single() is { Value.Is: Giving.NewColumn or Giving.NewCount } made ? named[NameOf(made)] : -1;
        var number = given[Parameter.MergeFact].Single().Value.Number;
        var fact = (FactTable)divided!.Declared[divided.Grown[number]];
        var columns = SourcesOf(fact, [.. given[Parameter.MergeKnown].Select(k => named[NameOf(k)])]).ConvertAll(s => s.Columns);
        news[fact.Name] = (Of(Parameter.MergeNew), Of(Parameter.MergeChanged));
        layouts.Tables.Add(fact.Name, new(fact, Of(Parameter.MergeKnownRows), columns)
        {
            Grown = GrownAs(number),
            Index = Of(Parameter.MergeIndex),
            First = Of(Parameter.MergeFirst),
            Count = Of(Parameter.MergeCount),

            // A set's first member is its place in the table, where the key says whose it is.
            Owners = columns[0][0],
            Next = Of(Parameter.MergeNext),
            Stamps = Of(Parameter.MergeStamps),
            Slots = Of(Parameter.MergeSlots),
            Nesting = fact.Nesting > 0 ? named[NameOf(given[Parameter.MergeKnown].Last())] : -1,
            Held = [.. given[Parameter.MergeHeld].Select(h => h.Value.Is == Giving.NewColumn ? named[NameOf(h)] : -1)],
        });
    }

    /// <summary>What says which facts of a growing table are new.</summary>
    readonly Dictionary<string, (int New, int Changed)> news = [];

    /// <summary>A kernel that counts the rows of several parts that something is true of.</summary>
    KernelReads CountParts(int partition, Label body, int numbers, int rows)
    {
        var parts = divided!.Counted[(partition, body.Of)].Select((part, i) =>
            (NumberOf(partition, part.Rows), (Action<KernelWriter>)(w => w.CountRow(
                Tell(w, partition, divided.Tells[(partition, part.Body)])[0],
                numbers, i)))).ToList();
        return isGpu ? card.AddCount(parts, numbers, rows) : cpu.AddSweep(parts, [numbers], isCount: true);
    }
}
