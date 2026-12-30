using Canopy.Compiler.Plan;
using Canopy.Compiler.Rules;
using Task = Canopy.Compiler.Rules.Task;

namespace Canopy.Compiler.Division;

/// <summary>How a repeat is divided, as <see cref="WayFinding"/> says.</summary>
enum RepeatWay { Grows, Spreads, Unites }

/// <summary>
/// What Canopy's own rules make of the rules of plans: commands and what their kernels do, for all plans of a program and all back ends at
/// once. Steps that rules do not divide yet are left to the <see cref="Divider"/>, which also gives everything its number.
/// </summary>
sealed class PlanDivision
{
    /// <summary>What was made for one step.</summary>
    /// <param name="Partition">The number of the partition.</param>
    /// <param name="Arguments">Those of each command, in the order of its record, by the time of the command.</param>
    /// <param name="Results">For a solution: where each of its results goes.</param>
    /// <param name="Searched">The tables in which something is found by the row that it is about.</param>
    public sealed record Step(int Partition, IReadOnlyList<Command> Commands, ILookup<Time, Argument> Arguments, IReadOnlyList<MadeFacts> Made, IReadOnlyList<ResultAlong> Results, IReadOnlyList<string> Searched)
    {
        /// <summary>For a repeat: its rules, with the numbers of their owners and of their nodes.</summary>
        public IReadOnlyList<(int Owner, int Node, Rule Rule, bool IsHelper)> Rules { get; init; } = [];

        /// <summary>How it is divided.</summary>
        public RepeatWay Way { get; init; }

        /// <summary>If rows that are linked are put in groups: the rule that hands the fact on along the links.</summary>
        public Rule? There { get; init; }

        /// <summary>The facts that it makes, by their numbers in <see cref="Grown"/>.</summary>
        public IReadOnlyList<int> Grows { get; init; } = [];

        /// <summary>The parts of its rules, if few kernels make all of it at once.</summary>
        public IReadOnlyList<FlowStageOf> Flows { get; init; } = [];

        /// <summary>For a repeat that has no rounds: which of its rules count what they make, and the words of its facts that are compared.</summary>
        public IReadOnlyList<FlowCounted> Counting { get; init; } = [];

        public IReadOnlyList<FlowHeldWord> HeldWords { get; init; } = [];

        /// <summary>For a repeat that has no rounds: what its kernels are written with for each fact that grows, and how large its tasks are.</summary>
        public IReadOnlyList<FlowShape> Shapes { get; init; } = [];

        public FlowTasks? Tasks { get; init; }

        /// <summary>For a repeat that has no rounds: where its records have what, and which numbers its parts have.</summary>
        public FlowArrangement? Arranged { get; init; }

        /// <summary>The fields of a fold's results, by the places of these and their own, whose columns are written last.</summary>
        public IReadOnlySet<(int Item, int Field)> Last { get; init; } = new HashSet<(int, int)>();

        /// <summary>The tables that it leaves.</summary>
        public IReadOnlyList<MadeTable> Left { get; init; } = [];
    }

    /// <summary>Where the records of a repeat that has no rounds have what, and which numbers its parts have, as <see cref="FlowLayout"/> says.</summary>
    /// <param name="Records">By the place of each fact among those of the repeat, as <paramref name="At"/> has the registers or words of its columns.</param>
    /// <param name="FirstUse">The first use of each source of rows.</param>
    /// <param name="Differs">Of which of the words of a record not all facts have the same.</param>
    public sealed record FlowArrangement(
        FlowKernelOf Kernel, IReadOnlyList<FlowRecord> Records, IReadOnlyList<IReadOnlyList<int>> At, IReadOnlyList<FlowPartAt> Parts, IReadOnlyList<int> FirstUse, IReadOnlyList<FlowTurn> Turns,
        IReadOnlySet<int> Differs);

    /// <summary>One thing that a body does, with the node that it is about.</summary>
    /// <param name="Of">The number of the node.</param>
    /// <param name="Number">As for <see cref="Doing"/>.</param>
    public readonly record struct Does(Task Do, object Node, int Of, int Number);

    /// <summary>The rows that a step looks for.</summary>
    /// <param name="From">The number of the relation that they begin with.</param>
    /// <param name="Steps">The numbers of what is done with a row that was found.</param>
    /// <param name="How">For rows that are searched for in the order of their table.</param>
    public sealed record Sought(int From, bool IsSearched, IReadOnlyList<int> Steps, Finding How);

    readonly Dictionary<(int Partition, int Step), Step> steps = [];
    readonly Dictionary<int, int> inputs = [];
    readonly Dictionary<Pipeline, Dictionary<Target, int>> partitions = new(ReferenceEqualityComparer.Instance);

    /// <summary>What was made for a step of a plan, or null if that is not divided by rules.</summary>
    public Step? this[Pipeline plan, Target target, int step] =>
        partitions.TryGetValue(plan, out var all) && all.TryGetValue(target, out var partition) ? steps.GetValueOrDefault((partition, 2 * step + 1)) : null;

    /// <summary>The number of the relation that a node takes rows of.</summary>
    public int InputOf(int node) => inputs[node];

    /// <summary>The number of a table.</summary>
    public int NumberOf(string table) => numbers[table];

    readonly Dictionary<string, int> numbers = [];

    public int PartitionOf(Pipeline plan, Target target) => partitions[plan][target];

    public static bool IsTree(object node) => node is SolveDown or SolveUp or Follow or Plan.Collapse or Visit or SolveSequence;

    /// <summary>What each body of a partition does, one after another.</summary>
    /// <summary>Puts moments in their order.</summary>
    public static (int, int, int) WhenIs(Moment one) => (one.Place, one.Part, one.Order);

    /// <summary>What a body computes, what variables mean in it, and what happens in it, in its order.</summary>
    /// <param name="Node">The number of what the body is for, if its marks are of that.</param>
    public sealed record Told(int Node, IReadOnlyDictionary<Mark, Reckoning> Reckoned, ILookup<Mark, Supposed> Supposed, IReadOnlyList<Rules.Binding> Bound, IReadOnlyList<Happens> All);

    /// <summary>The type of a column of a table.</summary>
    public PlanType TypeOf(Ref<Field> field) => fields[field.Index];

    readonly Dictionary<int, PlanType> fields = [];

    /// <summary>What bodies do for which there are rules.</summary>
    public IReadOnlyDictionary<(int Partition, Label Body), Told> Tells { get; } = new Dictionary<(int, Label), Told>();

    /// <summary>For a step that is a repeat: the closure that it is.</summary>
    /// <summary>The form as which the back end of a partition makes a kernel of a form.</summary>
    public IReadOnlyDictionary<(int Partition, KernelForm Form), KernelForm> MadeAs { get; } = new Dictionary<(int, KernelForm), KernelForm>();
    /// <summary>What the back end of each partition does another way than the others.</summary>
    public IReadOnlyDictionary<int, BackEnd> BackEnds { get; } = new Dictionary<int, BackEnd>();

    /// <summary>The commands that are part of the flow of their repeat.</summary>
    public IReadOnlySet<(int Partition, Time At)> InFlows { get; } = new HashSet<(int, Time)>();

    /// <summary>The tables for which a step finds where the rows of each value of their first key begin.</summary>
    public IReadOnlySet<(int Partition, int Step, string Table)> Begun { get; } = new HashSet<(int, int, string)>();

    /// <summary>The bodies of the passes of a fold on a target that has several.</summary>
    public ILookup<int, FoldPass> FoldPasses { get; } = Array.Empty<FoldPass>().ToLookup(_ => 0);
    public IReadOnlyDictionary<(int Partition, int Step), Closure> Closures { get; } = new Dictionary<(int, int), Closure>();

    /// <summary>For the parts that walk from one row to the next: which column says which is next.</summary>
    public IReadOnlyDictionary<(int Partition, Label Body), Label> Walks { get; } = new Dictionary<(int, Label), Label>();

    public ILookup<(int Partition, Label Body), Does> Bodies { get; } = Array.Empty<Does>().ToLookup(_ => default((int, Label)));

    /// <summary>The facts that are finished after a step, with the numbers of their tables.</summary>
    public ILookup<(int Partition, int Step), (FactTable Fact, int Number, Finishing How)> Finished { get; } = Array.Empty<(FactTable, int, Finishing)>().ToLookup(_ => default((int, int)));

    /// <summary>What was made after a step, or before the first one.</summary>
    /// <param name="time">As in <see cref="Time.Step"/>.</param>
    public Step? After(int partition, int time) => steps.GetValueOrDefault((partition, time));

    /// <summary>What a name in a partition stands for, and what names stand for in all of them.</summary>
    readonly Dictionary<(int Partition, Label Name), Label> names = [];
    readonly Dictionary<Label, Label> common = [];

    /// <summary>What a name stands for, or null if it is the first one.</summary>
    public Label? this[int partition, Label name] => names.TryGetValue((partition, name), out var own) || common.TryGetValue(name, out own) ? own : null;

    /// <summary>The names that stand for one in a partition.</summary>
    public IEnumerable<Label> StandingFor(int partition, Label name) =>
        (standing ??= names.Select(n => (n.Key.Partition, n.Value, n.Key.Name)).Concat(common.Select(n => (Partition: -1, n.Value, Name: n.Key))).ToLookup(n => (n.Partition, n.Value), n => n.Name))[(partition, name)]
            .Concat(standing[(-1, name)]);

    ILookup<(int Partition, Label Name), Label>? standing;

    /// <summary>The variables that rows of a relation have once they are stored.</summary>
    public ILookup<int, (Local Variable, Located As)> Kept { get; } = Array.Empty<(Local, Located)>().ToLookup(_ => 0);

    /// <summary>What solutions find of their rows, by the numbers of the partition and of the solution.</summary>
    public ILookup<(int Partition, int Solution), (Local Variable, HeldFor At)> Held { get; } = Array.Empty<(Local, HeldFor)>().ToLookup(_ => default((int, int)));


    /// <summary>What a graphics card makes of a solution.</summary>
    /// <param name="Solution">The number of its node.</param>
    /// <param name="HasMaps">Whether anything is carried along the rows.</param>
    public sealed record Folded(int Solution, bool HasMaps, IReadOnlyList<FoldedResult> Results, IReadOnlyDictionary<int, FoldedInto> Into);

    /// <summary>The solutions for which all of that is quick.</summary>
    public IReadOnlySet<(int Partition, int Solution)> Quick { get; } = new HashSet<(int, int)>();

    /// <summary>The solutions whose state a table finds.</summary>
    public IReadOnlySet<int> Tabled { get; } = new HashSet<int>();

    /// <summary>The partitions in which a solution has more states than a graphics card has room for.</summary>
    /// <summary>For each partition and fact the columns of its places, as <see cref="PlacePart"/> says them.</summary>
    public ILookup<(int Partition, string Fact), (Parameter As, int Part)> Places { get; }

    public IReadOnlySet<int> TooManyStates { get; } = new HashSet<int>();


    public IReadOnlyDictionary<(int Partition, int Step), Folded> Folds { get; } = new Dictionary<(int, int), Folded>();

    /// <summary>What a step looks for, by its number and which of its rows it is.</summary>
    public IReadOnlyDictionary<(int User, int Number), Sought> Sides { get; } = new Dictionary<(int, int), Sought>();

    /// <summary>The nodes of the rules that were divided, by their numbers.</summary>
    public IReadOnlyList<object> Parts { get; } = [];

    /// <summary>The tables, by their numbers, and their names.</summary>
    public IReadOnlyList<TableDeclaration> Declared { get; } = [];

    public IReadOnlyList<string> Tables { get; } = [];

    /// <summary>The facts that repeats make, as the numbers of their tables.</summary>
    public IReadOnlyList<int> Grown { get; } = [];


    /// <summary>What is handed to bodies that are not about rules.</summary>
    public ILookup<(int Partition, Label Body), Label> Handed { get; } = Array.Empty<Label>().ToLookup(_ => default((int, Label)));

    /// <summary>What a kernel that counts goes over, by the place of its command.</summary>
    public ILookup<(int Partition, int Place), (Label Body, Label Rows)> Counted { get; } = Array.Empty<(Label, Label)>().ToLookup(_ => default((int, int)));

    readonly List<int> ruleNodes = [];

    /// <summary>The rule that a node is in.</summary>
    public Rule RuleOf(int number) => (Rule)Parts[RuleNodeOf(number)];

    public int RuleNodeOf(int number) => ruleNodes[ruleNodes.BinarySearch(number) is var at && at < 0 ? ~at : at];


    /// <summary>The places for the pieces of each output that writes bytes, by the number of its node.</summary>
    public IReadOnlyDictionary<int, IReadOnlyList<Divider.Slot>> Pieces { get; } = new Dictionary<int, IReadOnlyList<Divider.Slot>>();

    /// <summary>How many values all that is carried in each solution can have together.</summary>
    public IReadOnlyDictionary<object, int> StatesIn { get; } = new Dictionary<object, int>();

    /// <summary>For rules of repeats whose facts spread, by the numbers of their owners: what reads the facts that they wait for.</summary>
    public ILookup<int, int> WaitsOf { get; } = Array.Empty<int>().ToLookup(_ => 0);

    /// <summary>The parts of bodies of such repeats that go over rows of their own. See <see cref="Rules.SpreadPart"/>.</summary>
    public ILookup<(int Partition, Label Body), (int Part, Label Rows, int Earlier)> SpreadParts { get; } = Array.Empty<int>().ToLookup(_ => (0, default(Label)), _ => (0, default(Label), 0));

    /// <summary>The rows that wait for facts while they spread, by partition and step. See <see cref="Rules.SpreadUse"/>.</summary>
    public ILookup<(int Partition, int Step), (int Fact, int Read, Label Start, Label Members, Label Target, bool IsOnlyWait)> SpreadUses { get; } =
        Array.Empty<int>().ToLookup(_ => (0, 0), _ => (0, 0, default(Label), default(Label), default(Label), false));

    /// <summary>What the kernels of a step call each fact that spreads. See <see cref="Rules.SpreadNumbered"/>.</summary>
    public ILookup<(int Partition, int Step), SpreadNumbered> SpreadNumbers { get; } = Array.Empty<SpreadNumbered>().ToLookup(_ => (0, 0));

    /// <summary>The form of the kernel in which facts spread without rounds, by partition and step. See <see cref="Rules.SpreadVariant"/>.</summary>
    public IReadOnlyDictionary<(int Partition, int Step), int> SpreadVariants { get; } = new Dictionary<(int, int), int>();

    /// <summary>The steps of a plan, by their numbers.</summary>
    public static IEnumerable<(int Number, PlanStep Step)> StepsOf(Pipeline plan) => plan.Contents.Stages.SelectMany(s => s.Steps).Index();

    readonly Dictionary<Pipeline, IReadOnlyDictionary<Target, FactUses>> factUses = new(ReferenceEqualityComparer.Instance);

    /// <summary>What a plan does with its facts.</summary>
    public FactUses UsesOf(Pipeline plan, Target target) => factUses[plan][target];

    /// <summary>How all values and all columns are stored.</summary>
    public ColumnsKept Columns { get; }

    /// <summary>What two states of children are together, for the trees for which that is known.</summary>
    public IReadOnlyDictionary<SolveUp, StatesTogether> Together { get; }

    /// <param name="hasCards">Whether there are kernels for graphics cards.</param>
    public PlanDivision(IReadOnlyList<(Pipeline Plan, bool IsSolved)> plans, bool isMerged, bool hasCards, IReadOnlyList<Chosen>? measured = null)
    {
        foreach (var (plan, found) in plans.Zip(FactUses.Of(plans, isMerged))) factUses[plan.Plan] = found;
        Together = StatesTogether.Of(plans.SelectMany(p => Nodes.All(p.Plan.Contents).OfType<SolveUp>().Select(tree => (p.Plan.Contents, tree))));

        // The rules come first among all owners, and then the solutions.
        var divided = plans.SelectMany((p, i) => StepsOf(p.Plan).Where(s => CanDivide(s.Step)).Select(s => (Plan: i, s.Number, s.Step))).OrderBy(s => s.Step is Solved).ToList();

        var helpers = new Dictionary<string, FactTable>();
        var written = plans.SelectMany((p, i) => StepsOf(p.Plan).Where(s => s.Step is Repeat).Select(s => (Plan: i, s.Number, Repeat: (Repeat)s.Step))).ToList();
        var input = new RuleDividing.Input();
        input.Chosen.AddRange([.. measured ?? Measured.All]);
        var (tableOf, typeOf) = (new Dictionary<string, TableDeclaration>(), new Dictionary<string, TypeDeclaration>());
        foreach (var (plan, _) in plans)
        {
            foreach (var table in plan.Contents.Tables) tableOf.TryAdd(table.Name, table);
            foreach (var type in plan.Contents.Types) typeOf.TryAdd(type.Name, type);
        }

        tableOf.TryAdd(Reading.Model.Bytes.Name, Reading.Model.Bytes);
        var repeats = written.Zip(Separating.Of([.. written.Select(r => r.Repeat)], helpers, tableOf, typeOf), (r, separated) => (r.Plan, r.Number, Repeat: separated)).ToList();
        foreach (var helper in helpers.Values) tableOf.Add(helper.Name, helper);
        var tables = new FlatTables(input.Bytes, input.Name, input.Typed, input.Field, input.Declared, name => tableOf[name], name => typeOf.GetValueOrDefault(name));
        tables.LearnTable(Reading.Model.Bytes.Name);
        foreach (var fact in plans.SelectMany(p => p.Plan.Contents.Tables.OfType<FactTable>())) tables.LearnTable(fact.Name);
        var flat = new Flat(tables, (input.Node, input.Inside, input.Together, input.Owner), [([.. divided.Select(d => d.Step).OfType<RunRule>().Select(s => s.Rule)], false), .. repeats.Select(r => ((IReadOnlyList<Rule>)[.. r.Repeat.Rules], true))],
            [.. divided.Select(d => d.Step).OfType<Solved>()], null, out var places);
        var ruled = divided.Count(d => d.Step is RunRule);
        var repeated = repeats.Sum(r => r.Repeat.Rules.Count);
        List<Ref<Owner>> owners = [.. divided.Select((_, at) => places[at < ruled ? at : at + repeated])];
        var slots = input.Slot.AddRange([.. Enumerable.Range(0, 256).Select(i => new Slot(i))]);
        var rules = new Dictionary<(int Partition, int Step), int>();
        var grown = new List<Range<GrownFact>>();
        foreach (var (repeat, number) in repeats.Select((r, i) => (r.Repeat, i)))
        {
            var before = grown.Sum(g => g.Count);
            grown.Add(input.GrownFact.AddRange([.. repeat.Grows.Select((name, i) => new GrownFact(flat.Groups[number + 1], tables.TableOf(name), helpers.ContainsKey(name), before + i))]));
        }

        foreach (var (at, (plan, number, repeat)) in repeats.Index())
        {
            var first = repeats.Take(at).Sum(r => r.Repeat.Rules.Count);
            for (var i = 0; i < repeat.Rules.Count; i++) input.RuleIn.Add(new(places[ruled + first + i], i));
            var earlier = StepsOf(plans[plan].Plan).Where(s => s.Number < number).SelectMany(s => Reading.Model.RulesOf(s.Step)).Select(r => r.Output).OfType<Emit>().Select(e => e.Fact).ToHashSet();
            for (var i = 0; i < repeat.Grows.Count; i++)
                if (earlier.Contains(repeat.Grows[i])) input.MadeEarlier.Add(new(grown[at][i]));
        }

        var dividedRepeats = new Dictionary<(int Partition, int Step), int>();
        input.Digits.Add(new(0, slots));
        input.InPlace.AddRange([.. plans.SelectMany(p => UsesOf(p.Plan, Target.Cpu).InPlace).Distinct().Where(tables.HasName).Order(StringComparer.Ordinal).Select(name => new InPlace(tables.NameOf(name)))]);

        // A tree is solved once for all solutions of a plan that use it.
        var climbed = new List<(int Plan, int Step, Ref<Node> Part, Ref<Node> Tree)>();
        var trees = new Dictionary<(int Plan, object Tree), Ref<Node>>();
        var contents = plans.Select(p => new Layouts(p.Plan.Contents)).ToList();
        var digits = new Dictionary<int, int>();
        // A list is the pieces of an output or of a description, which every call of it names: there is one of each description.
        var rowsOfPieces = new List<(int List, int Number)>();
        var listed = new Dictionary<int, List<(Piece Piece, int Choice, int Branch)>>();
        var described = new Dictionary<(int Plan, string Description), Ref<PieceList>>();
        var writtenBy = new Dictionary<int, (int Plan, int List)>();
        foreach (var (plan, step, owner) in divided.Select((d, at) => (d.Plan, 2 * d.Number + 1, owners[at])))
        {
            var nodes = input.Owner[owner].Nodes;
            for (var i = 0; i < nodes.Count; i++)
                switch (flat.Parts[nodes[i].Index])
                {
                    case Climbed: climbed.Add((plan, step, nodes[i], TreeOf(plan, input.Node[nodes[i]].First!))); break;
                    case Solved solved:
                        input.SolutionStates.Add(new(nodes[i], owner, solved.Parts.OfType<CarriedState>().Count()));
                        break;
                    case CarriedState state:
                        var place = digits.GetValueOrDefault(owner.Index);
                        input.CarriedCount.Add(new(nodes[i], owner, place, new Divider.States(contents[plan], state.Before.Type).Count));
                        digits[owner.Index] = place + 1;
                        break;
                    case Plan.WriteBytes write:
                        input.WritesBytes.Add(new(nodes[i]));
                        writtenBy.Add(nodes[i].Index, (plan, ListPieces(plan, nodes[i], write.Pieces).Index));
                        break;
                    case SolveSequence: inputs.Add(nodes[i].Index, input.Node[nodes[i]].First!.Index); break;
                    case SolveUp up when Together.TryGetValue(up, out var known): input.ChildrenOf.Add(new(nodes[i], known.States, known.Start, input.Joined.AddRange([.. known.All.Select(s => new Joined(s))]), known.AddsOwn)); break;
                }
        }

        Ref<Node> TreeOf(int plan, Ref<Node> tree) => trees.TryGetValue((plan, flat.Parts[tree.Index]), out var first) ? first : trees[(plan, flat.Parts[tree.Index])] = tree;

        Ref<PieceList> ListPieces(int plan, Ref<Node>? output, Seq<Piece> all)
        {
            var list = input.PieceList.Add(new(output));
            listed.Add(list.Index, []);
            var last = (Choice: -2, Branch: 0);
            List(all, -1, 0);
            return list;

            // Every piece is told to the rules, with what it is a part of.
            void List(Seq<Piece> pieces, int choice, int branch)
            {
                var place = 0;
                foreach (var piece in pieces)
                {
                    var calls = piece is CallPiece call ? Described(plan, call.Description) : null;
                    var number = listed[list.Index].Count;
                    listed[list.Index].Add((piece, choice, branch));
                    rowsOfPieces.Add((list.Index, number));
                    input.PieceRow.Add(new(list, number, choice, branch, place++, piece is ChoosePiece, calls, piece is RangePiece or TextPiece ? tables.TableOf(Reading.Model.Bytes.Name) : null, Divider.BytesOf(piece), last == (choice, branch)));
                    last = (choice, branch);
                    if (piece is not ChoosePiece choose) continue;
                    List(choose.IfTrue, number, 0);
                    List(choose.IfFalse, number, 1);
                }
            }
        }

        // The list of a description, made when it is first called. No description calls itself: the build refuses that.
        Ref<PieceList> Described(int plan, string name)
        {
            if (described.TryGetValue((plan, name), out var known)) return known;
            return described[(plan, name)] = ListPieces(plan, null, contents[plan].Description(name).Pieces);
        }

        for (var i = 0; i < plans.Count; i++)
        {
            partitions.Add(plans[i].Plan, []);
            foreach (var target in hasCards ? Enum.GetValues<Target>() : [Target.Cpu])
            {
                var place = input.Partition.Add(new(target, isMerged, plans[i].IsSolved, slots));
                partitions[plans[i].Plan].Add(target, place.Index);
                var uses = UsesOf(plans[i].Plan, target);
                foreach (var (at, (_, number, step)) in divided.Index().Where(d => d.Item.Plan == i))
                {
                    input.DividedRule.Add(new(place, 2 * number + 1, owners[at], step is RunRule { Rule.Output: Emit emit } && uses.GoesToPlaces((FactTable)tableOf[emit.Fact])));
                    rules.Add((place.Index, 2 * number + 1), owners[at].Index);
                }

                foreach (var (at, number) in repeats.Index().Where(r => r.Item.Plan == i).Select(r => (r.Index, r.Item.Number)))
                {
                    input.RepeatStep.Add(new(place, 2 * number + 1, flat.Groups[at + 1], grown[at]));
                    dividedRepeats.Add((place.Index, 2 * number + 1), at);
                }

                foreach (var fact in plans[i].Plan.Contents.Tables.OfType<FactTable>())
                {
                    var use = uses.Of(fact.Name);
                    input.FactIn.Add(new(
                        place, tables.TableOf(fact.Name), use.IsDirect, use.HasPlaces, use.IsOfOneRule, use.First, use.Last, use.GrownAt, use.IsGrownInOrder, use.Way, use.IsRead, use.HasTable, use.IsSortedByOne, use.IsOfPairs));
                }

                if (!divided.Any(d => d.Plan == i && d.Step is Solved)) continue;
                input.ClimbedBy.AddRange([.. climbed.Where(c => c.Plan == i).Select(c => new ClimbedBy(place, c.Step, c.Part, c.Tree))]);
                var known = tables.Tables.Select(t => t.Name).ToHashSet();
                foreach (var tiling in plans[i].Plan.Assumes.Where(t => known.Contains(t.Owner) && known.Contains(t.Table)))
                    input.CoveredBy.Add(new(place, tables.TableOf(tiling.Owner), tables.NameOf(tiling.Column), tables.TableOf(tiling.Table)));
            }
        }

        var layouts = new Layouts(new Library(typeOf.Values.ToSeq(), tableOf.Values.ToSeq(), Seq<Function>.Empty, Seq<Description>.Empty, Seq<Stage>.Empty, Seq<Known>.Empty));
        // All that the plans have is asked for at once, each by the types that its plan knows.
        Columns = new();
        Columns.Learn(tables.Types.Keys.Select(layouts.KindOf).Concat(tables.Tables.SelectMany(t => Enumerable.Range(0, t.Columns.Count).Select(c => layouts.KindOf(t, c))))
            .Concat(plans.Index().SelectMany(p => p.Item.Plan.Contents.Tables.SelectMany(t => Enumerable.Range(0, t.Columns.Count).Select(c => contents[p.Index].KindOf(t, c))))));
        foreach (var (table, number) in tables.Tables.Select((t, i) => (t, i)))
            for (var column = 0; column < table.Columns.Count; column++)
                foreach (var (leaf, kind) in Columns.Of(layouts.KindOf(table, column)).Index()) input.TableColumn.Add(new(tables.TableOf(table.Name), column, leaf, StoredAs(kind)));
        foreach (var (type, row) in tables.Types)
        {
            foreach (var (leaf, kind) in Columns.Of(layouts.KindOf(type)).Index()) input.TypeColumn.Add(new(row, leaf, StoredAs(kind)));
        }

        Number(input, flat, owners, [.. divided.Select(d => d.Plan)]);
        var result = OwnRules.Finish(options => RuleDividing.Run(input, Device.SingleCore, options));
        var output = result.Output ?? throw new InvalidOperationException($"Canopy's own rules did not finish: {result.Status} {result.Problem}");
        (Parts, Declared, Tables) = (flat.Parts, tables.Tables, [.. tables.Tables.Select(t => t.Name)]);
        WaitsOf = output.WaitsOn.OrderBy(w => w.Read.Index).ToLookup(w => w.Rule.Index, w => w.Read.Index);
        SpreadParts = output.SpreadPart.OrderBy(x => x.Part).ToLookup(x => (x.In.Index, x.Body), x => (x.Part, x.Rows, Earlier: x.Earlier is { } of ? of.Index : -1));
        SpreadUses = output.SpreadUse.OrderBy(u => (u.Rule, u.Read.Index)).ToLookup(u => (u.In.Index, u.Step), u => (Fact: u.Fact.Index, Read: u.Read.Index, u.Start, u.Members, u.Target, u.IsOnlyWait));
        SpreadNumbers = output.SpreadNumbered.ToLookup(f => (f.In.Index, f.Step));
        SpreadVariants = output.SpreadVariant.ToDictionary(v => (v.In.Index, v.Step), v => v.Form);
        Grown = [.. repeats.SelectMany(r => r.Repeat.Grows).Select(name => tables.TableOf(name).Index)];
        var width = output.PieceWidth.ToDictionary(w => rowsOfPieces[w.Of.Index], w => w.Width);
        var pieceAt = output.PieceAt.ToDictionary(a => rowsOfPieces[a.Of.Index], a => a.At);
        var slotsOf = plans.Select((_, plan) => new PieceSlots(
            contents[plan], listed, name => described[(plan, name)].Index, (list, number) => pieceAt[(list, number)], (list, number) => width[(list, number)])).ToList();
        Pieces = writtenBy.ToDictionary(w => w.Key, w => slotsOf[w.Value.Plan].Of(w.Value.List));
        StatesIn = output.StatesIn.DistinctBy(s => Parts[s.Solution.Index]).ToDictionary(s => Parts[s.Solution.Index], s => s.Number);
        ruleNodes = [.. Parts.Index().Where(p => p.Item is Rule).Select(p => p.Index)];
        Handed = output.HandedTo.ToLookup(h => (h.In.Index, h.Body), h => h.Is);
        Counted = output.CountedPart.ToLookup(c => (c.In.Index, c.Body.Of), c => (c.Body, c.Rows));
        foreach (var (number, name) in Tables.Index()) numbers.Add(name, number);
        var reckoned = output.Reckoning.ToLookup(k => (k.In.Index, k.Body));
        var supposed = output.Supposed.ToLookup(s => (s.In.Index, s.Body));
        var about = output.Doing.Where(d => d.Do is Rules.Task.Solve or Rules.Task.Carry or Rules.Task.Fold).ToDictionary(d => (d.In.Index, d.Body), d => d.Node.Index);
        var bound = output.Binding.ToLookup(b => (b.In.Index, b.Body));
        var happens = output.Happens.ToLookup(h => (h.In.Index, h.Body));
        foreach (var table in tables.Tables)
        {
            var columns = input.Declared[tables.TableOf(table.Name)].Columns;
            for (var i = 0; i < table.Columns.Count; i++) fields.Add(columns[i].Index, table.Columns[i].Type);
        }

        Tells = output.Doing.Select(d => (d.In.Index, d.Body)).Concat(output.Happens.Select(h => (h.In.Index, h.Body))).Distinct().ToDictionary(
            b => b, b => new Told(about.GetValueOrDefault(b, -1), reckoned[b].ToDictionary(k => k.Is), supposed[b].ToLookup(s => s.Of), [.. bound[b].OrderBy(v => WhenIs(v.At))], [.. happens[b].OrderBy(h => WhenIs(h.At))]));
        Bodies = output.Doing.Select(d => (d.In, d.Body, Does: new Does(d.Do, Parts[d.Node.Index], d.Node.Index, d.Number))).ToLookup(d => (d.In.Index, d.Body), d => d.Does);
        Closures = output.Closure.ToDictionary(x => (x.In.Index, x.Step));
        MadeAs = output.MadeAs.ToDictionary(m => (m.In.Index, m.Form), m => m.As);
        FoldPasses = output.FoldPass.OrderBy(p => p.Number).ToLookup(p => p.In.Index);
        BackEnds = output.BackEnd.ToDictionary(b => b.In.Index);
        InFlows = output.IsInItsFlow.Select(f => (f.In.Index, f.At)).ToHashSet();
        Begun = output.BegunAt.Select(b => (b.In.Index, b.Step, tables.Tables[b.Table.Index].Name)).ToHashSet();
        Walks = output.Walks.ToDictionary(w => (w.In.Index, w.Body), w => w.Next);
        Quick = output.IsSmoothAlong.Select(q => (q.In.Index, q.Solved.Index)).ToHashSet();
        Tabled = output.TabledBy.Select(t => t.Solved.Index).Concat(output.ClassedBy.Select(c => c.Solved.Index)).ToHashSet();
        shared = output.UsesBucketsOf.ToDictionary(s => (s.User.Index, s.Number), s => (s.First.Index, s.FirstNumber));
        Finished = output.Finishing.ToLookup(f => (f.In.Index, f.Last), f => ((FactTable)tables.Tables[f.Fact.Index], f.Fact.Index, f));
        foreach (var name in output.AlsoCalled) names.Add((name.In.Index, name.Name), name.Is);
        foreach (var name in output.NamedAs) common.Add(name.Name, name.Is);
        Kept = output.Keeps.ToLookup(k => k.Relation.Index, k => ((Local)Parts[k.Variable.Index], k.As));
        Held = output.HeldFor.ToLookup(k => (k.In.Index, k.Solution.Index), k => ((Local)Parts[k.Variable.Index], k));
        var steps = output.SideStep.ToLookup(s => (s.User.Index, s.Number), s => s.Step.Index);
        var how = output.SearchedBy.ToDictionary(s => (s.User.Index, s.Number), s => s.How);
        Sides = output.SideRows.ToDictionary(s => (s.User.Index, s.Number), s => new Sought(s.From.Index, s.IsSearched, [.. steps[(s.User.Index, s.Number)]], how.GetValueOrDefault((s.User.Index, s.Number))));
        var searched = output.SideRows.Where(s => s.IsSearched).ToLookup(s => s.Rule.Index, s => ((Scan)Parts[s.From.Index]).Table);
        var arguments = output.Argument.ToLookup(a => (a.In.Index, a.At.Step));
        var left = output.MadeTable.ToLookup(t => (t.In.Index, t.Step));
        var made = output.MadeFacts.ToLookup(m => (m.In.Index, m.At.Step));
        var folds = output.HasMaps.Select(h => h.Folding.Index).ToHashSet();
        var folded = output.FoldedResult.ToLookup(r => r.Of.Index);
        var into = output.FoldedInto.ToLookup(r => r.Of.Index);
        Folds = output.Folding.Index().ToDictionary(f => (f.Item.In.Index, f.Item.Step), f => new Folded(f.Item.Solved.Index, folds.Contains(f.Index), [.. folded[f.Index].OrderBy(r => r.Number)], into[f.Index].ToDictionary(r => r.Number)));
        Places = output.PlacePart.ToLookup(p => (p.In.Index, tables.Tables[p.Fact.Index].Name), p => (p.As, p.Part));
        TooManyStates = output.HasTooManyStates.Select(h => h.In.Index).ToHashSet();
        // The commands for a node have places for drives below 64, and 63 means a drive of its own: a higher one would take the places of the next
        // node without a word. Equal reads are one (a rule that reads one relation 66 times has 2 drives), so it takes 63 different reads to come here.
        if (output.DriveOf.Any(d => d.Number >= Routing.OwnDrive)) throw new InvalidOperationException($"A rule of the project begins at {Routing.OwnDrive} reads or more, and there are no places for so many.");
        var results = output.ResultAlong.ToLookup(r => (r.In.Index, r.At.Step));
        var flows = output.FlowStageOf.ToLookup(f => (f.In.Index, f.Step));
        var (counting, heldWords) = (output.FlowCounted.ToLookup(c => (c.In.Index, c.Step)), output.FlowHeldWord.ToLookup(w => (w.In.Index, w.Step)));
        var (united, spreading) = (output.UnitedRepeat.ToDictionary(r => (r.In.Index, r.Step), r => (Rule)flat.Owners[r.There.Index]), output.SpreadRepeat.Select(r => (r.In.Index, r.Step)).ToHashSet());
        var shapes = output.FlowShape.ToLookup(s => (s.In.Index, s.Step));
        var lastly = output.FoldLast.ToLookup(f => (f.In.Index, f.Step), f => (f.Item, f.Field));
        var tasks = output.FlowTasks.ToDictionary(t => (t.In.Index, t.Step));
        var records = output.FlowRecord.ToLookup(r => (r.In.Index, r.Step));
        var columnsAt = output.FlowColumnAt.ToLookup(a => (a.In.Index, a.Step));
        var (partsAt, sourcesAt) = (output.FlowPartAt.ToLookup(p => (p.In.Index, p.Step)), output.FlowSourceAt.ToLookup(p => (p.In.Index, p.Step)));
        var (turns, differs) = (output.FlowTurn.ToLookup(t => (t.In.Index, t.Step)), output.FlowDiffers.ToLookup(d => (d.In.Index, d.Step), d => d.Which));
        var arranged = output.FlowKernelOf.ToDictionary(k => (k.In.Index, k.Step), k =>
        {
            var step = (k.In.Index, k.Step);
            var columns = columnsAt[step].ToLookup(a => a.Item);
            List<FlowRecord> facts = [.. records[step].OrderBy(r => r.Item)];
            return new FlowArrangement(
                k, facts, [.. facts.Select(f => (IReadOnlyList<int>)[.. columns[f.Item].OrderBy(a => a.Number).Select(a => a.At)])], [.. partsAt[step].OrderBy(p => p.Number)],
                [.. sourcesAt[step].OrderBy(s => s.Number).Select(s => s.FirstUse)], [.. turns[step].OrderBy(t => t.Turn)], differs[step].ToHashSet());
        });
        foreach (var step in output.Command.GroupBy(c => (c.In.Index, c.At.Step)))
            this.steps.Add(step.Key, new(step.Key.Index, [.. step], arguments[step.Key].ToLookup(a => a.At), [.. made[step.Key]], [.. results[step.Key].OrderBy(r => r.Number)], [.. OwnersFor(step.Key).SelectMany(o => searched[o]).Distinct()])
            {
                Rules = !dividedRepeats.ContainsKey(step.Key) ? [] : [.. OwnersOf(dividedRepeats[step.Key]).Select(o => (o, ruleNodes[o], (Rule)flat.Owners[o], helpers.ContainsKey(((Emit)((Rule)flat.Owners[o]).Output).Fact)))],
                There = united.GetValueOrDefault(step.Key),
                Way = united.ContainsKey(step.Key) ? RepeatWay.Unites : spreading.Contains(step.Key) ? RepeatWay.Spreads : RepeatWay.Grows,
                Grows = !dividedRepeats.ContainsKey(step.Key) ? [] : [.. Enumerable.Range(grown.Take(dividedRepeats[step.Key]).Sum(g => g.Count), grown[dividedRepeats[step.Key]].Count)],
                Flows = [.. flows[step.Key]],
                Counting = [.. counting[step.Key].OrderBy(c => c.Number)],
                HeldWords = [.. heldWords[step.Key]],
                Shapes = [.. shapes[step.Key].OrderBy(s => s.Item)],
                Tasks = tasks.TryGetValue(step.Key, out var sizes) ? sizes : null,
                Arranged = arranged.GetValueOrDefault(step.Key),
                Left = [.. left[step.Key]],
                Last = lastly[step.Key].ToHashSet(),
            });

        // Owners follow each other as they were given.
        IEnumerable<int> OwnersFor((int, int) step) => rules.TryGetValue(step, out var rule) ? [rule] : dividedRepeats.TryGetValue(step, out var repeat) ? OwnersOf(repeat) : [];

        IEnumerable<int> OwnersOf(int repeat) => Enumerable.Range(ruled + repeats.Take(repeat).Sum(r => r.Repeat.Rules.Count), repeats[repeat].Repeat.Rules.Count);
    }

    /// <summary>The step whose buckets one uses, and which of its rows these are, if they are not its own.</summary>
    readonly Dictionary<(int User, int Number), (int User, int Number)> shared;

    /// <summary>The step that has put the rows into buckets which another one looks for. A step that finds them in the order of their table has not.</summary>
    public (int User, int Number) BucketsOf(int user, int number) => shared.TryGetValue((user, number), out var first) ? first : (user, number);

    /// <summary>
    /// Gives the rows that steps look for numbers, which <see cref="SideNumbering"/> says: it is told of each side what relation and keys it
    /// has, by numbers that are equal where those are the same, and whether its lists are met.
    /// </summary>
    static void Number(RuleDividing.Input input, Flat flat, IReadOnlyList<Ref<Owner>> owners, IReadOnlyList<int> planOf)
    {
        var said = new SideNumbering.Input();
        var (relations, expressions) = (new Dictionary<Relation, int>(ReferenceEqualityComparer.Instance), new Dictionary<Expr, int>());
        var (tables, columns) = (new Dictionary<string, int>(), new Dictionary<string, int>());
        var sides = new List<(Ref<Node> Node, int Number)>();
        static int Of<T>(Dictionary<T, int> numbers, T one) where T : notnull => numbers.TryGetValue(one, out var known) ? known : numbers[one] = numbers.Count;

        for (var i = 0; i < planOf.Count; i++)
        {
            var (nodes, plan) = (input.Owner[owners[i]].Nodes, planOf[i]);

            // The orders that the rows of each join may be in where lists are met, with the join that each is from. Rules choose.
            var orders = new Dictionary<Join, List<(int Join, Expr Key)>>();
            void Offer(Join of, int from, Expr key)
            {
                if (!orders.TryGetValue(of, out var all)) orders.Add(of, all = []);
                all.Add((from, key));
            }

            for (var j = 0; j < nodes.Count; j++)
                if (flat.Parts[nodes[j].Index] is Join { Meets: true } far)
                {
                    Offer(far, j, far.RightKeys[^1]);
                    var near = (Join)far.Left;
                    while (near.Meets) near = (Join)near.Left;
                    Offer(near, j, far.LeftKeys[^1]);
                }

            for (var j = 0; j < nodes.Count; j++)
                foreach (var (number, relation, keys) in SidesOf(flat.Parts[nodes[j].Index]))
                {
                    var join = flat.Parts[nodes[j].Index] as Join;
                    List<(int Join, Expr Key)>? offered = null;
                    var isMet = join is not null && orders.TryGetValue(join, out offered);
                    List<Expr> by = [.. keys];
                    if (isMet && join!.Meets) by.RemoveAt(by.Count - 1);

                    var scan = isMet ? relation as Scan : null;
                    var side = said.SideSaid.Add(new(sides.Count, plan, Of(relations, relation), scan is null ? -1 : Of(tables, scan.Table), by.Count, isMet));
                    sides.Add((nodes[j], number));
                    int NamedBy(Expr key) => scan is not null && key is ColumnOf of && of.Row.Equals(scan.Row) && of.Table == scan.Table ? Of(columns, of.Name) : -1;
                    for (var k = 0; k < by.Count; k++) said.SideKeySaid.Add(new(side, k, Of(expressions, by[k]), NamedBy(by[k]), !isMet && k == by.Count - 1));
                    foreach (var (from, key) in offered ?? []) said.SideOrder.Add(new(side, from, Of(expressions, key), NamedBy(key)));
                }
        }

        var result = OwnRules.Finish(options => SideNumbering.Run(said, Device.SingleCore, options));
        var output = result.Output ?? throw new InvalidOperationException($"Canopy's own rules did not finish: {result.Status} {result.Problem}");
        var rows = output.NumberOfSide.ToDictionary(n => n.Side.Index, n => n.Rows);
        foreach (var (place, side) in sides.Index()) input.SideOfStep.Add(new(side.Node, side.Number, rows[place]));

        static IEnumerable<(int Number, Relation Relation, Seq<Expr> Keys)> SidesOf(object node) => node switch
        {
            Join join => [(0, join.Right, join.RightKeys)],
            Exists exists => [(0, exists.Other, exists.OtherKeys)],
            Fewer fewer => [(0, fewer.One, fewer.KeysOfOne), (1, fewer.Two, fewer.KeysOfTwo)],
            _ => [],
        };
    }

    static Stored StoredAs(char kind) => kind switch { 'w' => Stored.Wide, 's' => Stored.Small, 'b' => Stored.Text, _ => Stored.Narrow };

    /// <summary>Whether a step is divided by rules. Repeats are not yet.</summary>
    static bool CanDivide(PlanStep step) => step is Solved or RunRule;
}
