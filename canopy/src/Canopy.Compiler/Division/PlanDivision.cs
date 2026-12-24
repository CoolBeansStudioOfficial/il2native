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
    public sealed record Step(int Partition, IReadOnlyList<Command> Commands, ILookup<Time, Argument> Arguments, IReadOnlyList<MadeFacts> Made, IReadOnlyList<string> Searched);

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

    /// <summary>What a name in a partition stands for, and what names stand for in all of them.</summary>
    readonly Dictionary<(int Partition, Label Name), Label> names = [];
    readonly Dictionary<Label, Label> common = [];

    /// <summary>What a name stands for, or null if it is the first one.</summary>
    public Label? this[int partition, Label name] => names.TryGetValue((partition, name), out var own) || common.TryGetValue(name, out own) ? own : null;

    /// <summary>The variables that rows of a relation have once they are stored.</summary>
    public ILookup<int, (Local Variable, Located As)> Kept { get; } = Array.Empty<(Local, Located)>().ToLookup(_ => 0);

    /// <summary>The totals of a group that are needed, and the place of each.</summary>
    public ILookup<int, (Total Total, int Place)> Totals { get; } = Array.Empty<(Total, int)>().ToLookup(_ => 0);

    /// <summary>What a step looks for, by its number and which of its rows it is.</summary>
    public IReadOnlyDictionary<(int User, int Number), Sought> Sides { get; } = new Dictionary<(int, int), Sought>();

    /// <summary>The nodes of the rules that were divided, by their numbers.</summary>
    public IReadOnlyList<object> Parts { get; } = [];

    /// <summary>The names of the tables, by their numbers.</summary>
    public IReadOnlyList<string> Tables { get; } = [];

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
        var slots = input.Slot.AddRange([.. Enumerable.Range(0, 256).Select(i => new Slot(i))]);
        var rules = new Dictionary<(int Partition, int Step), int>();
        input.Digits.Add(new(0, slots));
        for (var i = 0; i < plans.Count; i++)
        {
            partitions.Add(plans[i].Plan, []);
            foreach (var target in hasCards ? Enum.GetValues<Target>() : [Target.Cpu])
            {
                var place = input.Partition.Add(new(target, isMerged, plans[i].IsSolved, slots));
                partitions[plans[i].Plan].Add(target, place.Index);
                var goesToPlaces = Divider.GoesToPlaces(plans[i].Plan, target, isMerged);
                foreach (var (rule, number) in divided.Index().Where(d => d.Item.Plan == i).Select(d => (d.Index, d.Item.Number))) 
                {
                    input.DividedRule.Add(new(place, 2 * number + 1, owners[rule], divided[rule].Rule.Output is Emit emit && goesToPlaces(emit.Fact)));
                    rules.Add((place.Index, 2 * number + 1), owners[rule].Index);
                }
            }
        }

        var layouts = new Layouts(new Library(typeOf.Values.ToSeq(), tableOf.Values.ToSeq(), Seq<Function>.Empty, Seq<Description>.Empty, Seq<Stage>.Empty));
        foreach (var (table, number) in tables.Tables.Select((t, i) => (t, i)))
            for (var column = 0; column < table.Columns.Count; column++)
                foreach (var (leaf, kind) in layouts.Storage(table, column).Index()) input.TableColumn.Add(new(tables.TableOf(table.Name), column, leaf, StoredAs(kind)));
        foreach (var (type, row) in tables.Types)
        {
            foreach (var (leaf, kind) in layouts.Storage(type).Index()) input.TypeColumn.Add(new(row, leaf, StoredAs(kind)));
            if (Divider.HasOneWord(layouts, type)) input.OneWordType.Add(new(row));
        }

        Share(input, flat, owners, [.. divided.Select(d => d.Plan)]);
        var result = RuleDividing.Run(input, Device.SingleCore);
        var output = result.Output ?? throw new InvalidOperationException($"Canopy's own rules did not finish: {result.Status} {result.Problem}");
        (Parts, Tables) = (flat.Parts, [.. tables.Tables.Select(t => t.Name)]);
        Bodies = output.Doing.ToLookup(d => (d.In.Index, d.Body), d => new Does(d.Do, Parts[d.Node.Index], d.Node.Index, d.Number));
        foreach (var name in output.AlsoCalled) names.Add((name.In.Index, name.Name), name.Is);
        foreach (var name in output.NamedAs) common.Add(name.Name, name.Is);
        Kept = output.Keeps.ToLookup(k => k.Relation.Index, k => ((Local)Parts[k.Variable.Index], k.As));
        Totals = output.NeededTotal.ToLookup(t => t.Group.Index, t => ((Total)Parts[t.Total.Index], t.Place));
        var steps = output.SideStep.ToLookup(s => (s.User.Index, s.Number), s => s.Step.Index);
        Sides = output.SideRows.ToDictionary(s => (s.User.Index, s.Number), s => new Sought(s.From.Index, s.IsSearched, [.. steps[(s.User.Index, s.Number)]]));
        var searched = output.SideRows.Where(s => s.IsSearched).ToLookup(s => s.Rule.Index, s => ((Scan)Parts[s.From.Index]).Table);
        var arguments = output.Argument.ToLookup(a => (a.In.Index, a.At.Step));
        var made = output.MadeFacts.ToLookup(m => (m.In.Index, m.At.Step));
        foreach (var step in output.Command.GroupBy(c => (c.In.Index, c.At.Step)))
            this.steps.Add((step.Key.Index, (step.Key.Step - 1) / 2), new(step.Key.Index, [.. step], arguments[step.Key].ToLookup(a => a.At), [.. made[step.Key]], [.. searched[rules[step.Key]].Distinct()]));
    }

    /// <summary>The step whose buckets one uses, and which of its rows these are, if they are not its own.</summary>
    readonly Dictionary<(int User, int Number), (int User, int Number)> shared = [];

    /// <summary>The step that has put the rows into buckets which another one looks for.</summary>
    public (int User, int Number) BucketsOf(int user, int number) => shared.GetValueOrDefault((user, number), (user, number));

    /// <summary>
    /// Finds the steps that look for the same rows by the same keys as others before them. Rules that were made from one have the same
    /// relations. What such rows are must not depend on who needs them, so only those of a table count.
    /// </summary>
    void Share(RuleDividing.Input input, Flat flat, Range<Owner> owners, IReadOnlyList<int> planOf)
    {
        var known = new Dictionary<(int Plan, Relation Relation), List<(Seq<Expr> Keys, Ref<Node> User, int Number)>>(new SameRelation());
        for (var i = 0; i < owners.Count; i++)
        {
            var (nodes, plan) = (input.Owner[owners[i]].Nodes, planOf[i]);
            for (var j = 0; j < nodes.Count; j++)
            {
                var node = nodes[j];
                foreach (var (number, relation, keys) in SidesOf(flat.Parts[node.Index]))
                {
                    if (!IsOfTable(relation)) continue;
                    if (!known.TryGetValue((plan, relation), out var all)) known.Add((plan, relation), all = []);
                    if (all.FirstOrDefault(a => a.Keys.Equals(keys)) is { User: { } first } same)
                    {
                        input.SameSide.Add(new(node, number, first, same.Number));
                        shared.Add((node.Index, number), (first.Index, same.Number));
                    }
                    else
                    {
                        all.Add((keys, node, number));
                    }
                }
            }
        }

        static IEnumerable<(int Number, Relation Relation, Seq<Expr> Keys)> SidesOf(object node) => node switch
        {
            Join join => [(0, join.Right, join.RightKeys)],
            Exists exists => [(0, exists.Other, exists.OtherKeys)],
            Fewer fewer => [(0, fewer.One, fewer.KeysOfOne), (1, fewer.Two, fewer.KeysOfTwo)],
            _ => [],
        };

        static bool IsOfTable(Relation relation) => relation switch
        {
            Scan => true,
            Filter filter => IsOfTable(filter.Input),
            Let let => IsOfTable(let.Input),
            Present present => IsOfTable(present.Input),
            _ => false,
        };
    }

    sealed class SameRelation : IEqualityComparer<(int Plan, Relation Relation)>
    {
        public bool Equals((int Plan, Relation Relation) x, (int Plan, Relation Relation) y) => x.Plan == y.Plan && ReferenceEquals(x.Relation, y.Relation);

        public int GetHashCode((int Plan, Relation Relation) obj) => System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(obj.Relation) ^ obj.Plan;
    }

    static Stored StoredAs(char kind) => kind switch { 'w' => Stored.Wide, 's' => Stored.Small, 'b' => Stored.Text, _ => Stored.Narrow };

    /// <summary>Whether there are rules for everything that a step needs.</summary>
    static bool CanDivide(Pipeline plan, PlanStep step, bool isSolved, bool isMerged) =>
        step is RunRule { Rule: { Output: Emit } rule } && Nodes.All(rule.Rows).OfType<Relation>().All(r => r is Scan or Unit or Filter or Let or Present or Plan.Expand or Members or Join or Exists or Fewer or Group or Plan.Number or RunningTotal);
}
