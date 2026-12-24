using Canopy.Compiler.Plan;
using Canopy.Compiler.Rules;
using Task = Canopy.Compiler.Rules.Task;

namespace Canopy.Compiler.Division;

/// <summary>
/// What Canopy's own rules make of the rules of plans: commands and what their kernels do, for all plans of a program and all back ends at
/// once. Steps that rules do not divide yet are left to the <see cref="Divider"/>, which also gives everything its number.
/// </summary>
sealed class PlanDivision
{
    /// <summary>What was made for one step.</summary>
    /// <param name="Arguments">Those of each command, in the order of its record, by the time of the command.</param>
    /// <param name="Bodies">What each body does, one after another, by its label.</param>
    /// <param name="Relations">The nodes that are named by their numbers.</param>
    public sealed record Step(IReadOnlyList<Command> Commands, ILookup<Time, Argument> Arguments, ILookup<Label, (Task Do, object Node, int Number)> Bodies, MadeFacts? Made, IReadOnlyList<string> Tables);

    readonly Dictionary<(int Partition, int Step), Step> steps = [];
    readonly Dictionary<Pipeline, Dictionary<Target, int>> partitions = new(ReferenceEqualityComparer.Instance);

    /// <summary>What was made for a step of a plan, or null if that is not divided by rules.</summary>
    public Step? this[Pipeline plan, Target target, int step] => 
        partitions.TryGetValue(plan, out var all) && all.TryGetValue(target, out var partition) ? steps.GetValueOrDefault((partition, step)) : null;

    /// <summary>The steps of a plan, by their numbers.</summary>
    public static IEnumerable<(int Number, PlanStep Step)> StepsOf(Pipeline plan) => plan.Contents.Stages.SelectMany(s => s.Steps).Index();

    /// <param name="hasCards">Whether there are kernels for graphics cards.</param>
    public PlanDivision(IReadOnlyList<(Pipeline Plan, bool IsSolved)> plans, bool isMerged, bool hasCards)
    {
        var divided = plans.SelectMany((p, i) => StepsOf(p.Plan).Where(s => CanDivide(p.Plan, s.Step, p.IsSolved, isMerged)).Select(s => (Plan: i, s.Number, ((RunRule)s.Step).Rule))).ToList();
        if (divided.Count == 0) return;
        var input = new RuleDividing.Input();
        var (tableOf, typeOf) = (new Dictionary<string, TableDeclaration>(), new Dictionary<string, TypeDeclaration>());
        foreach (var (plan, _) in plans)
        {
            foreach (var table in plan.Contents.Tables) tableOf.TryAdd(table.Name, table);
            foreach (var type in plan.Contents.Types) typeOf.TryAdd(type.Name, type);
        }

        tableOf.TryAdd(Reading.Model.Bytes.Name, Reading.Model.Bytes);
        var tables = new FlatTables(input.Bytes, input.Name, input.Typed, input.Field, input.Declared, name => tableOf[name], name => typeOf.GetValueOrDefault(name));
        var flat = new Flat(tables, (input.Node, input.Inside, input.Together, input.Owner), [([.. divided.Select(d => d.Rule)], false)], [], null, out var owners);
        var slots = input.Slot.AddRange([.. Enumerable.Range(0, 64).Select(i => new Slot(i))]);
        for (var i = 0; i < plans.Count; i++)
        {
            partitions.Add(plans[i].Plan, []);
            foreach (var target in hasCards ? Enum.GetValues<Target>() : [Target.Cpu])
            {
                var place = input.Partition.Add(new(target, isMerged, plans[i].IsSolved, slots));
                partitions[plans[i].Plan].Add(target, place.Index);
                foreach (var (rule, number) in divided.Index().Where(d => d.Item.Plan == i).Select(d => (d.Index, d.Item.Number))) input.DividedRule.Add(new(place, 2 * number + 1, owners[rule]));
            }
        }

        var layouts = new Layouts(new Library(typeOf.Values.ToSeq(), tableOf.Values.ToSeq(), Seq<Function>.Empty, Seq<Description>.Empty, Seq<Stage>.Empty));
        foreach (var (table, number) in tables.Tables.Select((t, i) => (t, i)))
            for (var column = 0; column < table.Columns.Count; column++)
                foreach (var (leaf, kind) in layouts.Storage(table, column).Index()) input.TableColumn.Add(new(tables.TableOf(table.Name), column, leaf, StoredAs(kind)));
        foreach (var (type, row) in tables.Types)
            foreach (var (leaf, kind) in layouts.Storage(type).Index()) input.TypeColumn.Add(new(row, leaf, StoredAs(kind)));

        var result = RuleDividing.Run(input, Device.SingleCore);
        var output = result.Output ?? throw new InvalidOperationException($"Canopy's own rules did not finish: {result.Status} {result.Problem}");
        var commands = output.Command.ToLookup(c => (c.In.Index, c.At.Step));
        var arguments = output.Argument.ToLookup(a => (a.In.Index, a.At.Step));
        var bodies = output.Doing.ToLookup(d => d.In.Index);
        var made = output.MadeFacts.ToDictionary(m => (m.In.Index, m.Step));
        foreach (var step in commands)
        {
            steps.Add((step.Key.Index, (step.Key.Step - 1) / 2), new(
                [.. step], arguments[step.Key].ToLookup(a => a.At), bodies[step.Key.Index].ToLookup(d => d.Body, d => (d.Do, flat.Parts[d.Node.Index], d.Node.Index)),
                made.TryGetValue(step.Key, out var facts) ? facts : null, [.. tables.Tables.Select(t => t.Name)]));
        }
    }

    static Stored StoredAs(char kind) => kind switch { 'w' => Stored.Wide, 's' => Stored.Small, 'b' => Stored.Text, _ => Stored.Narrow };

    /// <summary>Whether there are rules for everything that a step needs.</summary>
    static bool CanDivide(Pipeline plan, PlanStep step, bool isSolved, bool isMerged) =>
        isMerged && step is RunRule { Rule: { Output: Emit } rule } && Nodes.All(rule.Rows).OfType<Relation>().All(r => r is Scan or Unit or Filter or Let or Present or Plan.Expand);
}
