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
    /// <param name="Results">For a solution: where each of its results goes.</param>
    /// <param name="Tables">The tables that are named by their numbers.</param>
    public sealed record Step(IReadOnlyList<Command> Commands, ILookup<Time, Argument> Arguments, ILookup<Label, (Task Do, object Node, int Number)> Bodies, MadeFacts? Made, IReadOnlyList<ResultAlong> Results, IReadOnlyList<string> Tables);

    readonly Dictionary<(int Partition, int Step), Step> steps = [];
    readonly Dictionary<Pipeline, Dictionary<Target, int>> partitions = new(ReferenceEqualityComparer.Instance);

    /// <summary>What was made for a step of a plan, or null if that is not divided by rules.</summary>
    public Step? this[Pipeline plan, Target target, int step] => 
        partitions.TryGetValue(plan, out var all) && all.TryGetValue(target, out var partition) ? steps.GetValueOrDefault((partition, step)) : null;

    /// <summary>Where the variables of relations are, by the numbers of the partition and of the relation.</summary>
    public ILookup<(int Partition, int Relation), (Local Variable, KeptAt At)> Kept { get; } = Array.Empty<(Local, KeptAt)>().ToLookup(_ => default((int, int)));

    /// <summary>The steps of a plan, by their numbers.</summary>
    public static IEnumerable<(int Number, PlanStep Step)> StepsOf(Pipeline plan) => plan.Contents.Stages.SelectMany(s => s.Steps).Index();

    /// <param name="hasCards">Whether there are kernels for graphics cards.</param>
    public PlanDivision(IReadOnlyList<(Pipeline Plan, bool IsSolved)> plans, bool isMerged, bool hasCards)
    {
        // The rules come first among all owners, and then the solutions.
        var divided = plans.SelectMany((p, i) => StepsOf(p.Plan).Where(s => CanDivide(p.Plan, s.Step, p.IsSolved, isMerged)).Select(s => (Plan: i, s.Number, s.Step))).OrderBy(s => s.Step is Solved).ToList();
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
        var flat = new Flat(tables, (input.Node, input.Inside, input.Together, input.Owner), [([.. divided.Select(d => d.Step).OfType<RunRule>().Select(s => s.Rule)], false)], [.. divided.Select(d => d.Step).OfType<Solved>()], null, out var owners);
        var slots = input.Slot.AddRange([.. Enumerable.Range(0, 256).Select(i => new Slot(i))]);


        // A tree is solved once for all solutions of a plan that use it.
        var climbed = new List<(int Plan, int Step, Ref<Node> Part, Ref<Node> Tree)>();
        var trees = new Dictionary<(int Plan, object Tree), Ref<Node>>();
        var contents = plans.Select(p => new Layouts(p.Plan.Contents)).ToList();
        foreach (var (at, (plan, number, _)) in divided.Index())
        {
            var nodes = input.Owner[owners[at]].Nodes;
            for (var i = 0; i < nodes.Count; i++)
                switch (flat.Parts[nodes[i].Index])
                {
                    case Climbed: climbed.Add((plan, 2 * number + 1, nodes[i], TreeOf(plan, input.Node[nodes[i]].First!))); break;
                    case SolveUp up when Divider.AnyOrder(contents[plan], up) is { } laws: input.AnyOrderOf.Add(new(nodes[i], laws.Start)); break;
                }
        }

        Ref<Node> TreeOf(int plan, Ref<Node> tree) => trees.TryGetValue((plan, flat.Parts[tree.Index]), out var first) ? first : trees[(plan, flat.Parts[tree.Index])] = tree;

        for (var i = 0; i < plans.Count; i++)
        {
            partitions.Add(plans[i].Plan, []);
            foreach (var target in hasCards ? Enum.GetValues<Target>() : [Target.Cpu])
            {
                var place = input.Partition.Add(new(target, isMerged, plans[i].IsSolved, slots));
                partitions[plans[i].Plan].Add(target, place.Index);
                foreach (var (at, (_, number, step)) in divided.Index().Where(d => d.Item.Plan == i))
                    if (step is not Solved || target == Target.Cpu) input.DividedRule.Add(new(place, 2 * number + 1, owners[at]));
                if (target == Target.Cpu) input.ClimbedBy.AddRange([.. climbed.Where(c => c.Plan == i).Select(c => new ClimbedBy(place, c.Step, c.Part, c.Tree))]);
                if (!divided.Any(d => d.Plan == i && d.Step is Solved)) continue;
                var known = tables.Tables.Select(t => t.Name).ToHashSet();
                var uses = new FactUses(plans[i].Plan, contents[i], target != Target.Cpu);
                foreach (var fact in plans[i].Plan.Contents.Tables.OfType<FactTable>().Where(f => known.Contains(f.Name)))
                    input.FactIn.Add(new(place, tables.TableOf(fact.Name), uses.IsDirect(fact), uses.GoesToPlaces(fact), uses.IsOnlyRule(fact.Name)));
                foreach (var tiling in plans[i].Plan.Assumes.Where(t => known.Contains(t.Owner) && known.Contains(t.Table)))
                    input.CoveredBy.Add(new(place, tables.TableOf(tiling.Owner), tables.NameOf(tiling.Column), tables.TableOf(tiling.Table)));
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
        Kept = output.KeptAt.ToLookup(k => (k.In.Index, k.Relation.Index), k => ((Local)flat.Parts[k.Variable.Index], k));
        var results = output.ResultAlong.ToLookup(r => (r.In.Index, r.At.Step));
        foreach (var step in commands)
        {
            steps.Add((step.Key.Index, (step.Key.Step - 1) / 2), new(
                [.. step], arguments[step.Key].ToLookup(a => a.At), bodies[step.Key.Index].ToLookup(d => d.Body, d => (d.Do, flat.Parts[d.Node.Index], d.Node.Index)),
                made.TryGetValue(step.Key, out var facts) ? facts : null, [.. results[step.Key].OrderBy(r => r.Number)], [.. tables.Tables.Select(t => t.Name)]));
        }
    }

    static Stored StoredAs(char kind) => kind switch { 'w' => Stored.Wide, 's' => Stored.Small, 'b' => Stored.Text, _ => Stored.Narrow };

    /// <summary>Whether there are rules for everything that a step needs.</summary>
    static bool CanDivide(Pipeline plan, PlanStep step, bool isSolved, bool isMerged) =>
        step is Solved || isMerged && step is RunRule { Rule: { Output: Emit } rule } && Nodes.All(rule.Rows).OfType<Relation>().All(r => r is Scan or Unit or Filter or Let or Present or Plan.Expand);
}
