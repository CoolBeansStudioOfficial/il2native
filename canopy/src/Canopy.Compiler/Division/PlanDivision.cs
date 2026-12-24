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
    /// <param name="Partition">The number of the partition.</param>
    /// <param name="Arguments">Those of each command, in the order of its record, by the time of the command.</param>
    /// <param name="Searched">The tables in which something is found by the row that it is about.</param>
    public sealed record Step(int Partition, IReadOnlyList<Command> Commands, ILookup<Time, Argument> Arguments, IReadOnlyList<MadeFacts> Made, IReadOnlyList<string> Searched)
    {
        /// <summary>For a repeat: its rules, with the numbers of their owners and of their nodes.</summary>
        public IReadOnlyList<(int Owner, int Node, Rule Rule, bool IsHelper)> Rules { get; init; } = [];

        /// <summary>The facts that it makes, by their numbers in <see cref="Grown"/>.</summary>
        public IReadOnlyList<int> Grows { get; init; } = [];

        /// <summary>The relations in it that rules do not divide, by their numbers.</summary>
        public IReadOnlyList<int> Foreign { get; init; } = [];

        /// <summary>The tables that it leaves.</summary>
        public IReadOnlyList<MadeTable> Left { get; init; } = [];
    }

    /// <summary>One thing that a body does, with the node that it is about.</summary>
    /// <param name="Of">The number of the node.</param>
    /// <param name="Number">As for <see cref="Doing"/>.</param>
    public readonly record struct Does(Task Do, object Node, int Of, int Number);

    /// <summary>The rows that a step looks for.</summary>
    /// <param name="From">The number of the relation that they begin with.</param>
    /// <param name="Steps">The numbers of what is done with a row that was found.</param>
    public sealed record Sought(int From, bool IsSearched, IReadOnlyList<int> Steps);

    readonly Dictionary<(int Partition, int Step), Step> steps = [];
    readonly Dictionary<Pipeline, Dictionary<Target, int>> partitions = new(ReferenceEqualityComparer.Instance);

    /// <summary>What was made for a step of a plan, or null if that is not divided by rules.</summary>
    public Step? this[Pipeline plan, Target target, int step] =>
        partitions.TryGetValue(plan, out var all) && all.TryGetValue(target, out var partition) ? steps.GetValueOrDefault((partition, step)) : null;

    /// <summary>What each body of a partition does, one after another.</summary>
    public ILookup<(int Partition, Label Body), Does> Bodies { get; } = Array.Empty<Does>().ToLookup(_ => default((int, Label)));

    /// <summary>What a name in a partition stands for.</summary>
    public IReadOnlyDictionary<(int Partition, Label Name), Label> Names { get; } = new Dictionary<(int, Label), Label>();

    /// <summary>The variables of rows that are stored.</summary>
    public ILookup<(int Partition, int Relation), (Local Variable, KeptAt At)> Kept { get; } = Array.Empty<(Local, KeptAt)>().ToLookup(_ => default((int, int)));

    /// <summary>What a step looks for, by its number and which of its rows it is.</summary>
    public IReadOnlyDictionary<(int User, int Number), Sought> Sides { get; } = new Dictionary<(int, int), Sought>();

    /// <summary>The nodes of the rules that were divided, by their numbers.</summary>
    public IReadOnlyList<object> Parts { get; } = [];

    /// <summary>The tables, by their numbers, and their names.</summary>
    public IReadOnlyList<TableDeclaration> Declared { get; } = [];

    public IReadOnlyList<string> Tables { get; } = [];

    /// <summary>The facts that repeats make, as the numbers of their tables.</summary>
    public IReadOnlyList<int> Grown { get; } = [];

    /// <summary>For each read of a growing fact that some rule begins with: the expression whose lists find rows for it, the relation that decides of which row it is, and whether it is a set that is read only to go through it.</summary>
    public IReadOnlyDictionary<int, (int Lists, int Leaf, bool IsOnlyGoneThrough)> Reads { get; } = new Dictionary<int, (int, int, bool)>();

    /// <summary>What is handed to bodies that are not about rules.</summary>
    public ILookup<(int Partition, Label Body), Label> Handed { get; } = Array.Empty<Label>().ToLookup(_ => default((int, Label)));

    /// <summary>What a kernel that counts goes over, by the place of its command.</summary>
    public ILookup<(int Partition, int Place), (Label Body, Label Rows)> Counted { get; } = Array.Empty<(Label, Label)>().ToLookup(_ => default((int, int)));

    readonly List<int> ruleNodes = [];

    /// <summary>The rule that a node is in.</summary>
    public Rule RuleOf(int number) => (Rule)Parts[ruleNodes[ruleNodes.BinarySearch(number) is var at && at < 0 ? ~at : at]];

    /// <summary>For each of these expressions: the rule that it is in, and the relation that decides it.</summary>
    public IReadOnlyDictionary<int, (Rule Rule, int Leaf)> References { get; } = new Dictionary<int, (Rule, int)>();

    /// <summary>The steps of a plan, by their numbers.</summary>
    public static IEnumerable<(int Number, PlanStep Step)> StepsOf(Pipeline plan) => plan.Contents.Stages.SelectMany(s => s.Steps).Index();

    /// <param name="hasCards">Whether there are kernels for graphics cards.</param>
    public PlanDivision(IReadOnlyList<(Pipeline Plan, bool IsSolved)> plans, bool isMerged, bool hasCards)
    {
        var divided = plans.SelectMany((p, i) => StepsOf(p.Plan).Where(s => CanDivide(p.Plan, s.Step, p.IsSolved, isMerged)).Select(s => (Plan: i, s.Number, ((RunRule)s.Step).Rule))).ToList();
        var library = new Layouts(new Library(
            plans.SelectMany(p => p.Plan.Contents.Types).DistinctBy(t => t.Name).ToSeq(), plans.SelectMany(p => p.Plan.Contents.Tables).DistinctBy(t => t.Name).ToSeq(), Seq<Function>.Empty, Seq<Description>.Empty, Seq<Stage>.Empty));
        var helpers = new Dictionary<string, FactTable>();
        var repeats = plans.SelectMany((p, i) => StepsOf(p.Plan).Where(s => s.Step is Repeat).Select(s => (Plan: i, s.Number, Repeat: (Repeat)s.Step)))
            .Where(r => Divider.Grows(plans[r.Plan].Plan, r.Repeat, plans[r.Plan].IsSolved, library)).Select(r => r with { Repeat = Divider.Separated(r.Repeat, helpers) })
            .ToList();
        if (divided.Count + repeats.Count == 0) return;
        var input = new RuleDividing.Input();
        var (tableOf, typeOf) = (new Dictionary<string, TableDeclaration>(), new Dictionary<string, TypeDeclaration>());
        foreach (var (plan, _) in plans)
        {
            foreach (var table in plan.Contents.Tables) tableOf.TryAdd(table.Name, table);
            foreach (var type in plan.Contents.Types) typeOf.TryAdd(type.Name, type);
        }

        foreach (var helper in helpers.Values) tableOf.Add(helper.Name, helper);
        tableOf.TryAdd(Reading.Model.Bytes.Name, Reading.Model.Bytes);
        var tables = new FlatTables(input.Bytes, input.Name, input.Typed, input.Field, input.Declared, name => tableOf[name], name => typeOf.GetValueOrDefault(name));
        var flat = new Flat(tables, (input.Node, input.Inside, input.Together, input.Owner), [([.. divided.Select(d => d.Rule)], false), .. repeats.Select(r => ((IReadOnlyList<Rule>)[.. r.Repeat.Rules], true))], [], null, out var owners);
        var slots = input.Slot.AddRange([.. Enumerable.Range(0, 64).Select(i => new Slot(i))]);
        var rules = new Dictionary<(int Partition, int Step), int>();
        var grown = new List<Range<GrownFact>>();
        foreach (var (repeat, number) in repeats.Select((r, i) => (r.Repeat, i)))
        {
            var before = grown.Sum(g => g.Count);
            grown.Add(input.GrownFact.AddRange([.. repeat.Grows.Select((name, i) => new GrownFact(flat.Groups[number + 1], tables.TableOf(name), helpers.ContainsKey(name), before + i))]));
        }

        var dividedRepeats = new Dictionary<(int Partition, int Step), int>();
        for (var i = 0; i < plans.Count; i++)
        {
            partitions.Add(plans[i].Plan, []);
            foreach (var target in hasCards ? Enum.GetValues<Target>() : [Target.Cpu])
            {
                var place = input.Partition.Add(new(target, isMerged, plans[i].IsSolved, slots));
                partitions[plans[i].Plan].Add(target, place.Index);
                foreach (var (rule, number) in divided.Index().Where(d => d.Item.Plan == i).Select(d => (d.Index, d.Item.Number))) 
                {
                    input.DividedRule.Add(new(place, 2 * number + 1, owners[rule]));
                    rules.Add((place.Index, 2 * number + 1), owners[rule].Index);
                }

                foreach (var (at, number) in repeats.Index().Where(r => r.Item.Plan == i).Select(r => (r.Index, r.Item.Number)))
                {
                    input.DividedRepeat.Add(new(place, 2 * number + 1, flat.Groups[at + 1], grown[at]));
                    dividedRepeats.Add((place.Index, 2 * number + 1), at);
                }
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
        (Parts, Declared, Tables) = (flat.Parts, tables.Tables, [.. tables.Tables.Select(t => t.Name)]);
        Grown = [.. repeats.SelectMany(r => r.Repeat.Grows).Select(name => tables.TableOf(name).Index)];
        Reads = output.FactRead.ToDictionary(r => r.Read.Index, r => (r.Lists.Index, r.Leaf.Index, r.IsOnlyGoneThrough));
        References = output.ReferenceList.ToDictionary(r => r.Reference.Index, r => ((Rule)flat.Owners[r.Rule.Index], r.Leaf.Index));
        ruleNodes = [.. Parts.Index().Where(p => p.Item is Rule).Select(p => p.Index)];
        Handed = output.HandedTo.ToLookup(h => (h.In.Index, h.Body), h => h.Is);
        Counted = output.CountedPart.ToLookup(c => (c.In.Index, c.Body.Of), c => (c.Body, c.Rows));
        Bodies = output.Doing.ToLookup(d => (d.In.Index, d.Body), d => new Does(d.Do, Parts[d.Node.Index], d.Node.Index, d.Number));
        Names = output.AlsoCalled.ToDictionary(n => (n.In.Index, n.Name), n => n.Is);
        Kept = output.KeptAt.ToLookup(k => (k.In.Index, k.Relation.Index), k => ((Local)Parts[k.Variable.Index], k));
        var steps = output.SideStep.ToLookup(s => (s.User.Index, s.Number), s => s.Step.Index);
        Sides = output.SideRows.ToDictionary(s => (s.User.Index, s.Number), s => new Sought(s.From.Index, s.IsSearched, [.. steps[(s.User.Index, s.Number)]]));
        var searched = output.SideRows.Where(s => s.IsSearched).ToLookup(s => s.Rule.Index, s => ((Scan)Parts[s.From.Index]).Table);
        var arguments = output.Argument.ToLookup(a => (a.In.Index, a.At.Step));
        var left = output.MadeTable.ToLookup(t => (t.In.Index, t.Step));
        var made = output.MadeFacts.ToLookup(m => (m.In.Index, m.At.Step));
        var foreign = output.IsForeign.Select(f => f.Relation.Index).ToList();
        foreach (var step in output.Command.GroupBy(c => (c.In.Index, c.At.Step)))
            this.steps.Add((step.Key.Index, (step.Key.Step - 1) / 2), new(step.Key.Index, [.. step], arguments[step.Key].ToLookup(a => a.At), [.. made[step.Key]], [.. (rules.TryGetValue(step.Key, out var rule) ? searched[rule] : OwnersOf(dividedRepeats[step.Key]).SelectMany(o => searched[o])).Distinct()])
            {
                Rules = rules.ContainsKey(step.Key) ? [] : [.. OwnersOf(dividedRepeats[step.Key]).Select(o => (o, ruleNodes[o], (Rule)flat.Owners[o], helpers.ContainsKey(((Emit)((Rule)flat.Owners[o]).Output).Fact)))],
                Grows = rules.ContainsKey(step.Key) ? [] : [.. Enumerable.Range(grown.Take(dividedRepeats[step.Key]).Sum(g => g.Count), grown[dividedRepeats[step.Key]].Count)],
                Foreign = rules.ContainsKey(step.Key) ? [] : [.. foreign.Where(f => OwnersOf(dividedRepeats[step.Key]).Contains(ruleNodes.BinarySearch(f) is var at && at < 0 ? ~at : at))],
                Left = [.. left[step.Key]],
            });

        // Owners follow each other as they were given.
        IEnumerable<int> OwnersOf(int repeat) => Enumerable.Range(divided.Count + repeats.Take(repeat).Sum(r => r.Repeat.Rules.Count), repeats[repeat].Repeat.Rules.Count);
    }

    static Stored StoredAs(char kind) => kind switch { 'w' => Stored.Wide, 's' => Stored.Small, 'b' => Stored.Text, _ => Stored.Narrow };

    /// <summary>Whether there are rules for everything that a step needs.</summary>
    static bool CanDivide(Pipeline plan, PlanStep step, bool isSolved, bool isMerged) =>
        isMerged && step is RunRule { Rule: { Output: Emit } rule } && Nodes.All(rule.Rows).OfType<Relation>().All(r => r is Scan or Unit or Filter or Let or Present or Plan.Expand or Members or Join or Exists or Fewer);
}
