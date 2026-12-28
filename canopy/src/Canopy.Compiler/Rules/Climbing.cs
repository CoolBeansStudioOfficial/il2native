using Canopy.Compiler.Division;
using Canopy.Compiler.Plan;

namespace Canopy.Compiler.Rules;

// Trees, chains and graphs: what a row gets from those that it refers to, or that refer to it, in any number of steps.
//
// On the CPU one command goes along the chains and does each step once. It leaves out chains that are too long for one core.
//
// Several threads divide even one long chain. Graphics cards always do it this way, and the CPU does so with what it left out, from the roots
// down. From the leaves up that has twice the steps and is no faster on 24 cores than one core that goes along the chain. One row of 32 is
// picked as if at random. Each picked row climbs to the next picked one, and what happens on the way becomes one step. These few rows are
// solved by doubling, where each round looks at all of them. Then each picked row climbs once more and gives the rows on its way what they
// need, and what is still open climbs to the first row that is solved. A climb takes 32 steps on average whatever the tree looks like, and a
// row is on the way of as many picked rows as there are among those below it, up to the next. So the work grows with the number of rows and
// no faster: 32 is more than the logarithm of any row count, which is what doubling costs for each row.
// (After Hellman and JáJá's list ranking, which does the same on lists.)
//
// The commands of a tree have fixed numbers, so all that one of them makes has a name that the others know. What a command does is said by
// functions of its number, below, and by the bodies of its kernel in Division/Divider.Solving.cs, which use the same names.

/// <summary>A tree that a back end solves.</summary>
/// <param name="Step">The first step of the plan that needs it.</param>
[Fact(Combine.Min)] public readonly partial record struct TreeAt(Ref<Partition> In, Ref<Node> Tree, int Step);

/// <summary>How many values the state of a tree has, or all that is carried in a solution together.</summary>
[Fact(Combine.Only)] public readonly partial record struct StatesOf(Ref<Node> Node, int Number);

/// <summary>Where a solution finds something of its rows.</summary>
/// <param name="First">The name of the first column. Others have the next parts.</param>
[Fact(Combine.Any)] public readonly partial record struct HeldFor(Ref<Partition> In, Ref<Node> Solution, Ref<Node> Variable, Located As, Label First);

/// <summary>That something needs a value that a tree gives each row.</summary>
/// <param name="Value">Its place among those that it gives.</param>
[Fact(Combine.Union)] public readonly partial record struct NeedsValue(Ref<Node> Tree, int Value);

/// <summary>That what the rows of a tree link to is a column of theirs as it stands, by its part among those of the table. Then it is read there, and nothing copies it.</summary>
[Fact(Combine.Only)] public readonly partial record struct LinkColumn(Ref<Node> Tree, int Part);

/// <summary>The variable of the rows of a tree.</summary>
[Fact(Combine.Only)] public readonly partial record struct RowIs(Ref<Node> Tree, Ref<Node> Variable);

/// <summary>A variable that the rows of a sequence have from the row that their range is of, and that something needs after it.</summary>
[Fact(Combine.Any)] public readonly partial record struct PassesOn(Ref<Node> Sequence, Ref<Node> Variable);

[Fact(Combine.Any)] public readonly partial record struct PassesAny(Ref<Node> Sequence);

/// <summary>One of the commands of a tree.</summary>
/// <param name="At">When it comes. What is in a loop has the time of the loop, and its own number after that.</param>
[Fact(Combine.Any)] public readonly partial record struct TreeCommand(Ref<TreeAt> Tree, Time At, int Number, CommandKind Do);

/// <summary>What two states of children are together, by their numbers.</summary>
[Table] public readonly partial record struct Joined(int Is);

/// <summary>What the states of children are together in a tree that has only a few.</summary>
/// <param name="States">How many there are.</param>
/// <param name="Start">The one that they begin with.</param>
/// <param name="All">For each state all others, one after another.</param>
/// <param name="AddsOwn">Whether what a row makes of a state is that together with what it makes of the start.</param>
[Table] public readonly partial record struct ChildrenOf(Ref<Node> Tree, int States, int Start, Range<Joined> All, bool AddsOwn);

/// <summary>
/// That each row of a tree that is climbed can begin with what it adds itself. Then a climb only passes bits on, and looks at no column of the rows that it
/// comes through.
/// </summary>
[Fact(Combine.Any)] public readonly partial record struct HasOwnFirst(Ref<Node> Tree);

/// <summary>That the states of children may be put together in any order and grouping.</summary>
[Fact(Combine.Only)] public readonly partial record struct IsFree(Ref<Node> Tree, int Start);

/// <summary>
/// That a graphics card solves a tree from its leaves by climbing: each child puts its state into its parent's, and the last one to come goes on
/// with that. States are written as sets of bits, so that two together are the bits of both. Then a child puts its state there at once, however
/// many others do, and not at all if its bits are there.
/// </summary>
[Fact(Combine.Only)] public readonly partial record struct CanRise(Ref<Node> Tree, int States);

/// <summary>How many bits the states of such a tree take.</summary>
[Fact(Combine.Only)] public readonly partial record struct CodeBits(Ref<Node> Tree, int Bits);

/// <summary>The bits of each state of such a tree, a byte for each.</summary>
[Fact(Combine.Only)] public readonly partial record struct StateCodes(Ref<Node> Tree, long Codes);

/// <summary>That a solution uses a tree.</summary>
/// <param name="Climbed">The part that says so.</param>
/// <param name="Tree">The same tree in the first solution of the plan that has it, which is solved once for all.</param>
[Table] public readonly partial record struct ClimbedBy(Ref<Partition> In, int Step, Ref<Node> Climbed, Ref<Node> Tree);

/// <summary>The numbers of the commands of a tree, and what each of them makes.</summary>
static class Tree
{
    // For sequences, where the rows of each range follow each other: the ranges, their rows next to each other, and what else is still needed of
    // the row that each range is of.
    public const int Ranges = 0, Members = 1, HandedOn = 2;

    // Links to the next row, and what else is asked of each row at first.
    public const int Link = 8, Second = 9;

    // What one core does with each chain, and the rows that it leaves.
    public const int Once = 10, NoLoop = 11;

    // On a card, a tree whose children may come in any order and whose states only rise is climbed first, and so is one from the roots down. A walk
    // from some rows says whether all of it is near the roots. A climb that solves every row also says that no rows link in a circle. What it leaves
    // open, the way below solves whole, and looks for circles. The climb has no rows
    // where it is not tried, and the way below has none where that solved all. What is left counts the rows that were too far as well.
    public const int FreeWalkers = 14, FreeDeep = 15, FreeRows = 17, FreeBegin = 18, FreeKids = 19, FreeClimb = 20, FreeLeft = 21, FreeOpen = 22, FreeRest = 23;

    /// <summary>One row of how many walks up to see how far the roots are, how far they may be, and how far a climb goes.</summary>
    public const int Apart = 1024, Walk = 64, Longest = 1024;

    /// <summary>
    /// How many words each row has for the climb. If one is enough it has the bits of the state of its children, then one that says whether there are
    /// any, and above that how many are still to come. If the state takes more bits, it has a word of its own before that on CUDA. WebGPU cannot say that
    /// what was written to one word is seen by those that see another, so there it is one word always, and a parent may have fewer children.
    /// </summary>
    public static int CellsOf(Ref<Node> tree, Target target) => target == Target.Cuda && (tree.CodeBits ?? 0) > 3 ? 2 : 1;

    // Picks rows, and lets each climb to the next.
    public const int PickFlags = 32, Pick = 33, PickPlaces = 34, Climb = 35;

    // Where chains end. Each kind of round that is there several times begins at some number.
    public const int Far = 64, FarRounds = 65, FarFound = 72, FarEnds = 73, FarSteps = 74, FarWays = 75, Ends = 76, EndsOpen = 77, EndsRest = 78, EndsSlow = 79, EndsRounds = 80, EndsUpdate = 87,
        InLoop = 88, NoneInLoop = 89;

    // States from the roots down.
    public const int DownRounds = 96, DownSome = 103, DownKnown = 104, DownWays = 105, DownRows = 106, DownOpen = 107, DownRest = 108, DownMaps = 109, DownSlow = 110, DownLoop = 117, DownNoLoop = 118,
        DownUpdate = 119;

    // Trees from the bottom. The state of a row needs two others: that of the sibling before it, which has all siblings before it in it, and
    // that of its last child. And each row is needed by one: its next sibling, or its parent after the last. So all together are one tree
    // where a row has at most two below it.
    public const int HasParent = 128, WithParent = 129, Parents = 130, ByParent = 131, Sorted = 132, Others = 133, Sibling = 134, Next = 135, Families = 136, LastChildren = 137, Child = 138;

    // Rows that need nothing climb, and take along each row that they are the last to be needed by. So every row that is not above a long way
    // is solved once. What is left has few forks: one for each climb that gave up. Between them, picked rows each make one step of the way up
    // to the next, and only those steps and the forks are solved in rounds that look at all of them.
    public const int UpBegin = 160, UpClimb = 161, UpOpen = 162, UpRest = 163, UpWays = 164, UpPick = 165, UpMaps = 166, UpHasWay = 167, UpWayPick = 168, UpEnds = 169, UpAll = 170, UpPlaces = 171,
        UpFew = 172, UpRounds = 173, UpUpdate = 181, UpFill = 182, UpLeft = 183, UpSlowRest = 184, UpSlow = 185, UpSlowUpdate = 193;

    // Rows that chains from some rows go through. Every start climbs and marks rows until it meets a picked one, or one that is marked.
    // Doubling marks the picked rows above those, and each of these marks the rows on its way. Only a climb that gave up leaves something open.
    public const int Marks = 224, MarkClimb = 225, MarkFew = 226, MarkRounds = 227, MarkOpen = 228, MarkBreak = 229, MarkJump = 230, MarkNext = 231, MarkCarry = 232, MarkPicked = 233, MarkWays = 234,
        MarkSlow = 235, MarkSlowOpen = 236, MarkSlowBreak = 237, MarkSlowClimb = 238;

    // What is given to whoever asked.
    public const int Give = 240, Visited = 241, All = 242;

    // In rounds that follow links, and in those where a row waits for two others, commands have these numbers, whichever rounds they are in.
    public const int Follow = 300, FollowLoop = 301, FollowOpen = 302, FollowBreak = 303, FollowNext = 304, FollowJoin = 305, FollowCarry = 306;
    public const int Wait = 320, WaitMaps = 321, WaitLoop = 322, WaitOpen = 323, WaitBreak = 324, WaitNextMaps = 325, WaitNext = 326, WaitCarry = 327;

    /// <summary>The number of the first command of the rounds that one is in, or -1.</summary>
    public static int RoundsOf(int number) =>
        number is >= FarRounds and < FarRounds + 7 ? FarRounds : number is >= EndsRounds and < EndsRounds + 7 ? EndsRounds
        : number is >= DownRounds and < DownRounds + 7 ? DownRounds : number is >= DownSlow and < DownSlow + 7 ? DownSlow
        : number is >= UpRounds and < UpRounds + 8 ? UpRounds : number is >= UpSlow and < UpSlow + 8 ? UpSlow : -1;

    static bool AreWaits(int rounds) => rounds is UpRounds or UpSlow;

    /// <summary>What a command does, which is its number but for those of rounds.</summary>
    public static int Role(int number) => RoundsOf(number) is var rounds && rounds < 0 ? number : number - rounds + (AreWaits(rounds) ? Wait : Follow);

    /// <summary>The loop that a command is in, or -1.</summary>
    public static int LoopOf(int number)
    {
        var rounds = RoundsOf(number);
        var role = Role(number);
        return role is >= FollowOpen and <= FollowCarry ? rounds + 1 : role is >= WaitOpen and <= WaitCarry ? rounds + 2
            : number is >= MarkOpen and <= MarkCarry ? MarkRounds : number is >= MarkSlowOpen and <= MarkSlowClimb ? MarkSlow : -1;
    }

    // Names.

    static Label Made(Parameter by, int tree, int number, int part) => new(by, Times.Of(tree, number), part);

    /// <summary>One of the columns that a command computes, from 1 on.</summary>
    public static Label Column(int tree, int number, int part) => Made(Parameter.ApplyWrites, tree, number, part);

    public static Label Taken(int tree, int number, int part) => Made(Parameter.TakeTo, tree, number, part);

    public static Label Put(int tree, int number) => Made(Parameter.ScatterResult, tree, number, 0);

    public static Label Kept(int tree, int number) => Made(Parameter.KeepKept, tree, number, 0);

    public static Label Index(int tree, int number) => Made(Parameter.KeepIndex, tree, number, 0);

    public static Label Some(int tree, int number) => Made(Parameter.EitherResult, tree, number, 0);

    public static Label Counted(int tree, int number) => Made(Parameter.CountResults, tree, number, 1);

    public static Label AllRows(int tree) => Made(Parameter.ConcatTotal, tree, UpAll, 0);

    public static Label AllIds(int tree) => Made(Parameter.ConcatTo, tree, UpAll, 1);

    /// <summary>For a sequence: how many rows all ranges have, which row of the table each is, and which row's range it is in.</summary>
    public static Label MembersOf(int tree) => Made(Parameter.ExpandExpanded, tree, Members, 0);

    public static Label MemberOf(int tree) => Made(Parameter.ExpandRow, tree, Members, 0);

    public static Label OwnerOf(int tree) => Made(Parameter.ExpandOwner, tree, Members, 0);

    /// <summary>What a row links to.</summary>
    public static Label Links(int tree) => Column(tree, Link, 1);

    /// <summary>The links that rounds follow: from picked rows to the next, or from all that are left.</summary>
    public static Label FirstLinks(int tree, int rounds) => rounds is FarRounds or DownRounds ? Column(tree, Climb, 1) : Links(tree);

    /// <summary>What rounds gather for each row.</summary>
    public static Label Gathered(int tree, int rounds, int part) => rounds switch
    {
        FarRounds => Column(tree, Far, part),
        EndsRounds => Column(tree, EndsSlow, part),
        DownRounds => Column(tree, Climb, 3),
        _ => Column(tree, DownMaps, 1),
    };

    /// <summary>How many columns that are.</summary>
    public static int GathersIn(int rounds) => rounds is FarRounds or EndsRounds ? 2 : 1;

    // What rounds for rows that wait know of each: its state, the row that a map is from, and the map.
    public static Label Known(int tree, int rounds) => Column(tree, rounds, 1);

    public static Label From(int tree, int rounds) => Column(tree, rounds, 2);

    public static Label Map(int tree, int rounds) => Column(tree, rounds + 1, 1);

    /// <summary>The state after each row, from the roots down and from the leaves up.</summary>
    public static Label Down(int tree) => Put(tree, DownKnown);

    public static Label Up(int tree) => Column(tree, UpBegin, 1);

    /// <summary>Whether each row is on the way of one that chains begin at.</summary>
    public static Label Marked(int tree, bool isCpu) => isCpu ? Made(Parameter.WalkMarks, tree, Once, 0) : Column(tree, Marks, 1);

    /// <summary>The column of a value that a tree gives each row, or of one of its parts.</summary>
    /// <param name="value">Its place among those that this kind of tree gives.</param>
    public static Label Value(NodeKind kind, int tree, bool isCpu, bool isFree, int value, int leaf) => kind switch
    {
        NodeKind.Collapse => Made(Parameter.CollapseGroup, tree, Once, 0),
        NodeKind.Visit => Marked(tree, isCpu),
        NodeKind.SolveSequence => Column(tree, Give, Labels.PartOf(value, leaf)),
        NodeKind.Follow when !isCpu => Column(tree, Ends, value + 1),
        _ => Made(!isCpu ? Parameter.ApplyWrites : kind != NodeKind.SolveUp ? Parameter.ClimbWrites : isFree ? Parameter.RiseWrites : Parameter.AscendWrites, tree, isCpu ? Once : Give, Labels.PartOf(value, leaf)),
    };

    /// <summary>Whether one core solves so few states that several may divide a chain, by making every step for each of them. With any more, one core that goes along the chain is as fast.</summary>
    public const int Few = 8;
}

/// <summary>Has the rows stored whose ranges a sequence goes over.</summary>
[Stage(Reads = [typeof(OwnerIn), typeof(Partition), typeof(Slot), typeof(Owner), typeof(Together), typeof(Node), typeof(Typed), typeof(Field), typeof(Declared), typeof(Name), typeof(byte)])]
public static class StoringRanges
{
    [Rule]
    static Facts<Ending> Inputs(Table<OwnerIn> rules) =>
        from one in rules.Rows
        from node in one.Rule.Nodes.Rows
        where node.Kind == NodeKind.SolveSequence
        from input in node.First
        where Shaping.IsStep(input.Kind)
        select new Ending(one.In, one.Step, 0, 0, Purpose.Variables, input, input);
}

/// <summary>Divides trees.</summary>
[Stage(Reads = [
    typeof(Partition), typeof(OwnerIn), typeof(Node), typeof(Inside), typeof(Owner), typeof(Together), typeof(Typed), typeof(Field), typeof(Declared), typeof(Name), typeof(byte), typeof(TypeColumn),
    typeof(Slot), typeof(ChildrenOf), typeof(Joined), typeof(ClimbedBy), typeof(NeededAfter), typeof(StatesIn), typeof(Has), typeof(RowIs)])]
public static class Climbing
{
    /// <summary>Which value of its rows a part of a tree is, or -1.</summary>
    internal static int ValueAt(NodeKind kind, int role) => kind switch
    {
        NodeKind.SolveDown or NodeKind.SolveSequence => role is 5 or 6 ? role - 5 : -1,
        NodeKind.SolveUp => role is 8 or 9 ? role - 8 : -1,
        NodeKind.Follow => role is 3 or 4 ? role - 3 : -1,
        NodeKind.Collapse => role == 4 ? 0 : -1,
        _ => -1,
    };

    internal static bool IsSolved(NodeKind kind) => Generalizing.IsTree(kind) || kind == NodeKind.SolveSequence;

    [Rule] static Facts<TreeAt> InRules(Table<OwnerIn> rules) => from one in rules.Rows from node in one.Rule.Nodes.Rows where IsSolved(node.Kind) select new TreeAt(one.In, node, one.Step);

    [Rule] static Facts<TreeAt> InSolutions(Table<ClimbedBy> all) => from one in all select new TreeAt(one.In, one.Tree, one.Step);

    [Rule] static Facts<StatesOf> States(Table<Inside> parts) => from part in parts.Rows where IsSolved(part.Of.Kind) && part.Part.Kind == NodeKind.Transition select new StatesOf(part.Of, part.Part.Operator);

    [Rule]
    static Facts<NeedsValue> ByRules(Table<Inside> parts) =>
        from part in parts.Rows
        let value = ValueAt(part.Of.Kind, part.Role)
        where value >= 0 && part.Of.NeededAfter.Contains(part.Part)
        select new NeedsValue(part.Of, value);

    [Rule]
    static Facts<PassesOn> FromInput(Table<TreeAt> trees) =>
        from tree in trees.Rows
        where tree.Tree.Kind == NodeKind.SolveSequence
        from input in tree.Tree.First
        from variable in input.Has
        where tree.Tree.NeededAfter.Contains(variable)
        select new PassesOn(tree.Tree, variable);

    [Rule] static Facts<PassesAny> FromInputs(Table<PassesOn> all) => from one in all select new PassesAny(one.Sequence);

    // Something uses a variable if it is a part of anything else than what gives it.
    [Rule]
    static Facts<NeedsValue> BySolutions(Table<ClimbedBy> all, Table<Inside> values, Table<Inside> uses) =>
        from one in all.Rows
        join value in values.Rows on new { Of = one.Climbed, Role = 1 } equals new { value.Of, value.Role }
        join use in uses.Rows on value.Part equals use.Part
        where use.Of != one.Climbed
        select new NeedsValue(one.Tree, value.Place);

    [Rule] static Facts<StatesOf> StatesTogether(Table<StatesIn> all) => from one in all select new StatesOf(one.Solution, one.Number);

    [Rule]
    static Facts<LinkColumn> LinksAsTheyStand(Table<Inside> parts, Table<Inside> rows) =>
        from part in parts.Rows
        where part.Of.Kind is NodeKind.SolveDown or NodeKind.SolveUp or NodeKind.Follow && part.Role == 1 && part.Part.Kind == NodeKind.ColumnOf
        join row in rows.Rows on new { part.Of, Role = 0 } equals new { row.Of, row.Role }
        where part.Part.First == row.Part
        from table in part.Part.Declared
        from field in table.Columns.Rows
        where field.Name == part.Part.Name
        select new LinkColumn(part.Of, Labels.PartOf(table.Columns.IndexOf(field) ?? 0, 0));

    static int Together(Ref<ChildrenOf> all, int one, int other) => all.All.At(one * all.States + other) is { } known ? known.Is : -1;

    /// <summary>
    /// Whether the order and the grouping of children do not matter. With so few states, trying all of them proves what no other look at the
    /// code would: the start changes nothing, two are the same either way round, and three in either grouping.
    /// </summary>
    static bool IsAnyOrder(Ref<ChildrenOf> all)
    {
        for (var a = 0; a < Tree.Few; a++)
        {
            if (a >= all.States) break;
            if (Together(all, all.Start, a) != a) return false;
            for (var b = 0; b < Tree.Few; b++)
            {
                if (b >= all.States) break;
                var both = Together(all, a, b);
                if (both != Together(all, b, a)) return false;
                for (var c = 0; c < Tree.Few; c++)
                {
                    if (c >= all.States) break;
                    if (Together(all, both, c) != Together(all, a, Together(all, b, c))) return false;
                }
            }
        }

        return true;
    }

    [Rule] static Facts<IsFree> Free(Table<ChildrenOf> all) => from one in all.Rows where IsAnyOrder(one) select new IsFree(one.Tree, one.Start);

    /// <summary>Whether a state put together with itself is that state. Then each change of a state is one that it never goes back from.</summary>
    static bool OnlyRises(Ref<ChildrenOf> all)
    {
        for (var a = 0; a < Tree.Few; a++)
        {
            if (a >= all.States) break;
            if (Together(all, a, a) != a) return false;
        }

        return true;
    }

    /// <summary>Whether one state put together with another is that other one, and so nothing that this one does not have.</summary>
    static bool IsWithin(Ref<ChildrenOf> all, int one, int other) => Together(all, one, other) == other;

    /// <summary>
    /// Whether a state gets a bit, which all states have that are not within it. Two states together have the bits of both, because they are within
    /// one if and only if each of them is. A state gets none if those that it is within tell as much, as the largest one always does.
    /// </summary>
    static bool HasOwnBit(Ref<ChildrenOf> all, int state)
    {
        for (var a = 0; a < Tree.Few; a++)
        {
            if (a >= all.States) break;
            var isToldByOthers = IsWithin(all, a, state);
            for (var b = 0; b < Tree.Few; b++)
            {
                if (b >= all.States) break;
                if (b != state && IsWithin(all, state, b) && !IsWithin(all, a, b)) isToldByOthers = true;
            }

            if (!isToldByOthers) return true;
        }

        return false;
    }

    static int BitsOf(Ref<ChildrenOf> all)
    {
        var bits = 0;
        for (var a = 0; a < Tree.Few; a++)
        {
            if (a >= all.States) break;
            if (HasOwnBit(all, a)) bits++;
        }

        return bits;
    }

    static long CodesOf(Ref<ChildrenOf> all)
    {
        var codes = 0L;
        var bit = 0;
        for (var a = 0; a < Tree.Few; a++)
        {
            if (a >= all.States) break;
            if (HasOwnBit(all, a))
            {
                for (var b = 0; b < Tree.Few; b++)
                {
                    if (b >= all.States) break;
                    if (!IsWithin(all, b, a)) codes |= 1L << (8 * b + bit);
                }

                bit++;
            }
        }

        return codes;
    }

    [Rule] static Facts<CanRise> Rising(Table<ChildrenOf> all) => from one in all.Rows where IsAnyOrder(one) && OnlyRises(one) select new CanRise(one.Tree, one.States);

    [Rule] static Facts<CodeBits> Bits(Table<ChildrenOf> all) => from one in all.Rows where IsAnyOrder(one) && OnlyRises(one) select new CodeBits(one.Tree, BitsOf(one));

    [Rule] static Facts<HasOwnFirst> OwnFirst(Table<ChildrenOf> all) => from one in all.Rows where one.AddsOwn && IsAnyOrder(one) && OnlyRises(one) select new HasOwnFirst(one.Tree);

    [Rule] static Facts<StateCodes> Codes(Table<ChildrenOf> all) => from one in all.Rows where IsAnyOrder(one) && OnlyRises(one) select new StateCodes(one.Tree, CodesOf(one));

    internal static bool IsRisingCard(Ref<TreeAt> tree) => tree.In.Target != Target.Cpu && tree.Tree.Kind == NodeKind.SolveUp && tree.Tree.CanRise is not null;

    // Commands.

    /// <summary>
    /// Whether a card solves a tree from its roots by letting each row climb to the first one that is solved. Rows are done nearly in their order, and
    /// most are after the one that they link to, so that is near.
    /// </summary>
    internal static bool IsFallingCard(Ref<TreeAt> tree) => tree.In.Target != Target.Cpu && tree.Tree.Kind == NodeKind.SolveDown;

    static bool IsClimbedFirst(Ref<TreeAt> tree) => IsRisingCard(tree) || IsFallingCard(tree);

    static bool IsCpu(Ref<TreeAt> tree) => tree.In.Target == Target.Cpu;

    /// <summary>Whether several threads divide chains. The cores of a processor do so by where they begin.</summary>
    static bool IsInParts(Ref<TreeAt> tree) => !IsCpu(tree) && tree.Tree.Kind != NodeKind.Collapse;

    static bool IsMade(Ref<TreeAt> tree, int number)
    {
        var kind = tree.Tree.Kind;
        var isWanted = tree.Tree.NeedsValue.Contains(0) || tree.Tree.NeedsValue.Contains(1);
        if (number is >= Tree.FreeWalkers and <= Tree.FreeRest) return IsRisingCard(tree) || (IsFallingCard(tree) && number != Tree.FreeKids);
        if (kind == NodeKind.SolveSequence)
            return number is Tree.Ranges or Tree.Members || (number == Tree.HandedOn && tree.Tree.PassesAny)
                || (isWanted && (number is Tree.Link or Tree.DownMaps or Tree.Give || Tree.RoundsOf(number) == Tree.DownSlow));
        return number switch
        {
            Tree.Ranges or Tree.Members or Tree.HandedOn => false,
            Tree.Link => tree.Tree.LinkColumn is null,
            Tree.Second => kind is NodeKind.Visit or NodeKind.Collapse || (kind == NodeKind.SolveUp && IsCpu(tree) && tree.Tree.IsFree is null),
            Tree.Once => IsCpu(tree) || kind == NodeKind.Collapse,
            Tree.NoLoop => IsCpu(tree) && kind != NodeKind.Collapse,
            Tree.Visited => kind == NodeKind.Visit && tree.Tree.Owner.Kind == OwnerKind.Rule,
            Tree.Give => IsInParts(tree) && (IsCpu(tree) || (kind is NodeKind.SolveDown or NodeKind.SolveUp && isWanted)),
            _ => IsInParts(tree) && (number < Tree.Far || (number < Tree.DownRounds ? kind != NodeKind.SolveDown
                : number < Tree.HasParent ? kind == NodeKind.SolveDown : number < Tree.Marks ? kind == NodeKind.SolveUp : kind == NodeKind.Visit)),
        };
    }

    static CommandKind OnceFor(Ref<Node> tree) => tree.Kind switch
    {
        NodeKind.SolveUp => tree.IsFree is null ? CommandKind.Ascend : CommandKind.Rise,
        NodeKind.Visit => CommandKind.Walk,
        NodeKind.Collapse => CommandKind.Collapse,
        _ => CommandKind.Climb,
    };

    /// <summary>What a command is, or Unsupported if there is none with that number.</summary>
    static CommandKind KindOf(Ref<TreeAt> tree, int number) => Tree.Role(number) switch
    {
        Tree.FreeWalkers => CommandKind.Quotient,
        Tree.FreeBegin => CommandKind.Apply,
        Tree.FreeKids or Tree.FreeClimb => CommandKind.Update,
        Tree.FreeDeep or Tree.FreeLeft => CommandKind.Count,
        Tree.FreeOpen => CommandKind.Tally,
        Tree.FreeRows or Tree.FreeRest => CommandKind.Either,
        Tree.Second when tree.Tree.Kind == NodeKind.SolveUp => CommandKind.Gather,
        Tree.Once => OnceFor(tree.Tree),
        Tree.Give when IsCpu(tree) && tree.Tree.Kind != NodeKind.SolveSequence => CommandKind.Update,
        Tree.Members => CommandKind.Expand,
        Tree.Ranges or Tree.HandedOn or Tree.Link or Tree.Second or Tree.PickFlags or Tree.Climb or Tree.Far or Tree.FarFound or Tree.Ends or Tree.EndsSlow or Tree.DownSome or Tree.DownMaps or Tree.HasParent or Tree.Others or Tree.UpBegin
            or Tree.UpWays or Tree.UpMaps or Tree.UpHasWay or Tree.UpFew or Tree.Marks or Tree.MarkFew or Tree.MarkNext or Tree.Give or Tree.Follow or Tree.FollowNext or Tree.FollowJoin or Tree.Wait or Tree.WaitMaps
            or Tree.WaitNextMaps or Tree.WaitNext => CommandKind.Apply,
        Tree.FarWays or Tree.EndsUpdate or Tree.DownWays or Tree.DownRows or Tree.DownUpdate or Tree.UpClimb or Tree.UpUpdate or Tree.UpFill or Tree.UpSlowUpdate or Tree.MarkClimb or Tree.MarkJump or Tree.MarkPicked
            or Tree.MarkWays or Tree.MarkSlowClimb => CommandKind.Update,
        Tree.EndsOpen or Tree.InLoop or Tree.DownOpen or Tree.DownLoop or Tree.UpOpen or Tree.UpLeft or Tree.MarkOpen or Tree.MarkSlowOpen or Tree.FollowOpen or Tree.WaitOpen => CommandKind.Count,
        Tree.NoLoop or Tree.NoneInLoop or Tree.DownNoLoop => CommandKind.MustEqual,
        Tree.EndsRest or Tree.DownRest or Tree.UpRest or Tree.UpSlowRest => CommandKind.Either,
        Tree.Pick or Tree.WithParent or Tree.Families or Tree.UpPick or Tree.UpWayPick or Tree.Visited => CommandKind.Keep,
        Tree.PickPlaces or Tree.FarEnds or Tree.FarSteps or Tree.DownKnown or Tree.Sibling or Tree.Next or Tree.Child or Tree.UpPlaces => CommandKind.Scatter,
        Tree.Parents or Tree.Sorted or Tree.LastChildren or Tree.UpEnds => CommandKind.Take,
        Tree.ByParent => CommandKind.Sort,
        Tree.UpAll => CommandKind.Concat,
        Tree.MarkRounds or Tree.MarkSlow or Tree.FollowLoop or Tree.WaitLoop => CommandKind.Loop,
        Tree.MarkBreak or Tree.MarkSlowBreak or Tree.FollowBreak or Tree.WaitBreak => CommandKind.Break,
        Tree.MarkCarry or Tree.FollowCarry or Tree.WaitCarry => CommandKind.Carry,
        _ => CommandKind.Unsupported,
    };

    static Time TimeOf(Ref<TreeAt> tree, int number) =>
        Tree.LoopOf(number) is var loop && loop < 0 ? new(tree.Step, Times.Of(tree.Tree.Number, number), 0) : new(tree.Step, Times.Of(tree.Tree.Number, loop), Times.Of(tree.Tree.Number, number));

    [Rule]
    static Facts<TreeCommand> Steps(Table<TreeAt> trees) =>
        from tree in trees.Rows
        from slot in tree.In.Slots.Part(0, Tree.All).Rows
        let kind = KindOf(tree, slot.Number)
        where kind != CommandKind.Unsupported && IsMade(tree, slot.Number)
        select new TreeCommand(tree, TimeOf(tree, slot.Number), slot.Number, kind);

    [Rule] static Facts<Command> Commands(Table<TreeCommand> all) => from one in all select new Command(one.Tree.In, one.At, one.Do, RuleOf(one.Tree.Tree));

    /// <summary>What a tree costs is part of the rule that has it. Solutions share theirs.</summary>
    static Ref<Owner>? RuleOf(Ref<Node> tree) => tree.Owner.Kind == OwnerKind.Rule ? tree.Owner : null;

    // Rows.

    internal static Label CountOf(Ref<Declared>? table) => table is { } known ? new(Parameter.TableRows, known.Number, 0) : Labels.Never();

    /// <summary>The table whose rows a tree is over.</summary>
    internal static Ref<Declared>? TableOf(Ref<Node> tree) => tree.RowIs is { } row && row.Type is { } type ? type.Declared : null;

    /// <summary>The rows of a tree.</summary>
    static Label RowsOfTree(Ref<Node> tree) => tree.Kind == NodeKind.SolveSequence ? Tree.MembersOf(tree.Number) : CountOf(TableOf(tree));

    /// <summary>Those that several threads divide: all, or what is left of them.</summary>
    static Label Divided(Ref<TreeAt> tree) => RowsOfTree(tree.Tree);

    /// <summary>The rows that a command goes over.</summary>
    static Label RowsOf(Ref<TreeAt> tree, int number)
    {
        var n = tree.Tree.Number;
        var rounds = Tree.RoundsOf(number);
        if (tree.Tree.Kind == NodeKind.SolveSequence) return number is Tree.Ranges or Tree.Members && tree.Tree.First is { } input ? Labels.RowsOf(input) : Tree.MembersOf(n);
        if (rounds >= 0)
            return rounds is Tree.FarRounds or Tree.DownRounds ? Tree.Kept(n, Tree.Pick) : rounds == Tree.EndsRounds ? Tree.Some(n, Tree.EndsRest) : rounds == Tree.DownSlow ? Tree.Some(n, Tree.DownRest)
                : rounds == Tree.UpRounds ? Tree.AllRows(n) : Tree.Some(n, Tree.UpSlowRest);
        if (IsClimbedFirst(tree) && number is >= Tree.FreeWalkers and <= Tree.FreeRest)
            return number switch
            {
                Tree.FreeDeep => new Label(Parameter.QuotientResult, Times.Of(n, Tree.FreeWalkers), 0),
                Tree.FreeWalkers or Tree.FreeRows or Tree.FreeRest => RowsOfTree(tree.Tree),
                _ => Tree.Some(n, Tree.FreeRows),
            };

        return Tree.Role(number) switch
        {
            Tree.Link or Tree.Second when tree.Tree.Kind == NodeKind.Collapse => CountOf(tree.Tree.Declared),
            Tree.Link or Tree.Second or Tree.Once or Tree.Visited => RowsOfTree(tree.Tree),
            Tree.PickPlaces or Tree.Climb or Tree.Far or Tree.FarFound or Tree.FarEnds or Tree.FarSteps or Tree.FarWays or Tree.DownSome or Tree.DownKnown or Tree.DownWays or Tree.MarkFew or Tree.MarkOpen
                or Tree.MarkJump or Tree.MarkNext or Tree.MarkPicked or Tree.MarkWays => Tree.Kept(n, Tree.Pick),
            Tree.EndsSlow or Tree.EndsUpdate => Tree.Some(n, Tree.EndsRest),
            Tree.DownMaps or Tree.DownLoop or Tree.DownUpdate => Tree.Some(n, Tree.DownRest),
            Tree.Parents or Tree.ByParent or Tree.Sorted or Tree.Others or Tree.Sibling or Tree.Next or Tree.Families => Tree.Kept(n, Tree.WithParent),
            Tree.LastChildren or Tree.Child => Tree.Kept(n, Tree.Families),
            Tree.UpWays or Tree.UpPick => Tree.Some(n, Tree.UpRest),
            Tree.UpMaps or Tree.UpHasWay or Tree.UpWayPick or Tree.UpFill => Tree.Kept(n, Tree.UpPick),
            Tree.UpEnds => Tree.Kept(n, Tree.UpWayPick),
            Tree.UpPlaces or Tree.UpFew or Tree.UpUpdate => Tree.AllRows(n),
            Tree.UpSlowUpdate => Tree.Some(n, Tree.UpSlowRest),
            // What goes over all rows goes over none if the climb has solved them, but what gives each row what it gets.
            _ => number >= Tree.PickFlags && number != Tree.Give ? Open(tree) : Divided(tree),
        };
    }

    /// <summary>The rows that are left after a climb: all or none where there is one.</summary>
    static Label Open(Ref<TreeAt> tree) => IsClimbedFirst(tree) ? Tree.Some(tree.Tree.Number, Tree.FreeRest) : Divided(tree);

    // Arguments that are one thing.

    internal static bool HasKernel(CommandKind kind) => kind is CommandKind.Apply or CommandKind.Update or CommandKind.Count or CommandKind.Climb or CommandKind.Rise or CommandKind.Ascend;

    /// <summary>Whether several threads change the same places.</summary>
    static KernelForm FormOf(CommandKind kind, int number) => kind switch
    {
        CommandKind.Apply => KernelForm.Each,
        CommandKind.Update => number is Tree.UpClimb or Tree.FreeKids or Tree.FreeClimb ? KernelForm.SharedChange : KernelForm.Change,
        CommandKind.Count => KernelForm.Count,
        CommandKind.Climb => KernelForm.Climb,
        CommandKind.Ascend => KernelForm.Ascend,
        _ => KernelForm.Rise,
    };

    /// <summary>Whether each row has an entry for each state.</summary>
    static bool IsMap(int number) =>
        Tree.Role(number) is Tree.DownMaps or Tree.UpMaps or Tree.WaitMaps or Tree.WaitNextMaps || (Tree.Role(number) == Tree.FollowJoin && Tree.RoundsOf(number) is Tree.DownRounds or Tree.DownSlow);

    static int ScaleOf(Ref<Node> tree, Target target, int number) => number == Tree.FreeBegin ? Tree.CellsOf(tree, target)
        : IsMap(number) || (number == Tree.Climb && tree.Kind == NodeKind.SolveDown) ? tree.StatesOf ?? 1 : 1;

    /// <summary>What a command with a kernel is given after the rows that it goes over.</summary>
    static Handed WithKernel(Ref<TreeCommand> one, int number)
    {
        var tree = one.Tree;
        var place = number - 2 - (one.Do == CommandKind.Apply ? 1 : 0);
        if (number == 0) return Hand.Kernel(FormOf(one.Do, one.Number), new Label(Parameter.ApplyKernel, Times.Of(tree.Tree.Number, one.Number), 0));
        if (number == 1) return Hand.Count(RowsOf(tree, one.Number));
        if (place < 0) return Hand.Number(ScaleOf(tree.Tree, tree.In.Target, one.Number));
        if (place == 0) return Hand.ColumnsRead();
        if (place == 1) return Hand.CountsRead();
        return one.Do switch
        {
            CommandKind.Count => place == 2 ? Hand.NewColumn(Stored.Narrow) : Hand.Nothing(),
            CommandKind.Climb => place switch
            {
                2 => Hand.Column(Tree.Links(tree.Tree.Number)), 3 => Hand.NewColumn(Stored.Small), 5 => Hand.NewCount(), _ => Hand.Nothing(),
            },
            CommandKind.Rise => place switch
            {
                2 => Hand.Column(Tree.Links(tree.Tree.Number)), 3 => Hand.NewColumn(Stored.Narrow), 4 => Hand.Number(tree.Tree.IsFree ?? 0), 6 => Hand.NewCount(), _ => Hand.Nothing(),
            },
            CommandKind.Ascend => place switch
            {
                2 => Hand.Column(Tree.Links(tree.Tree.Number)), 3 => Hand.Column(new Label(Parameter.GatherStart, Times.Of(tree.Tree.Number, Tree.Second), 0)),
                4 => Hand.Column(new Label(Parameter.GatherMembers, Times.Of(tree.Tree.Number, Tree.Second), 0)), 5 => Hand.NewColumn(Stored.Narrow), 7 => Hand.NewCount(), _ => Hand.Nothing(),
            },
            _ => Hand.Nothing(),
        };
    }

    /// <summary>Which rows a command keeps.</summary>
    static Label FlagsOf(Ref<TreeAt> tree, int number) =>
        number == Tree.Visited ? Tree.Marked(tree.Tree.Number, IsCpu(tree))
        : Tree.Column(tree.Tree.Number, number switch { Tree.Pick => Tree.PickFlags, Tree.WithParent => Tree.HasParent, Tree.Families => Tree.Others, Tree.UpPick => Tree.UpWays, _ => Tree.UpHasWay },
            number == Tree.Families ? 3 : number == Tree.UpPick ? 2 : 1);

    /// <summary>What a command puts at other rows' places: where, and what.</summary>
    static Label PutBy(int n, int number, bool isValue) => number switch
    {
        Tree.PickPlaces => isValue ? Labels.RowNumber() : Tree.Index(n, Tree.Pick),
        Tree.FarEnds => isValue ? Tree.Column(n, Tree.FarFound, 1) : Tree.Index(n, Tree.Pick),
        Tree.FarSteps => isValue ? Tree.Column(n, Tree.Far, 2) : Tree.Index(n, Tree.Pick),
        Tree.DownKnown => isValue ? Tree.Column(n, Tree.DownSome, 1) : Tree.Index(n, Tree.Pick),
        Tree.Sibling => isValue ? Tree.Column(n, Tree.Others, 1) : Tree.Taken(n, Tree.Sorted, 1),
        Tree.Next => isValue ? Tree.Column(n, Tree.Others, 2) : Tree.Taken(n, Tree.Sorted, 1),
        Tree.Child => isValue ? Tree.Taken(n, Tree.LastChildren, 2) : Tree.Taken(n, Tree.LastChildren, 1),
        _ => isValue ? Labels.RowNumber() : Tree.AllIds(n),
    };

    static Label TakenBy(int n, int number) => number switch
    {
        Tree.Parents => Tree.Index(n, Tree.WithParent),
        Tree.Sorted => new(Parameter.SortOrder, Times.Of(n, Tree.ByParent), 0),
        Tree.LastChildren => Tree.Index(n, Tree.Families),
        _ => Tree.Index(n, Tree.UpWayPick),
    };

    /// <summary>What a command without a kernel is given.</summary>
    static Handed WithoutKernel(Ref<TreeCommand> one, int number)
    {
        var tree = one.Tree;
        var n = tree.Tree.Number;
        var isOnce = one.Number == Tree.NoLoop;
        return one.Do switch
        {
            CommandKind.Keep => number switch { 0 => Hand.Column(FlagsOf(tree, one.Number)), 1 => Hand.Count(RowsOf(tree, one.Number)), 2 => Hand.NewCount(), 3 => Hand.NewColumn(Stored.Narrow), _ => Hand.Nothing() },
            CommandKind.Scatter => number switch
            {
                0 => Hand.Column(PutBy(n, one.Number, false)), 1 => Hand.Column(PutBy(n, one.Number, true)), 2 => Hand.Count(RowsOf(tree, one.Number)),
                3 => Hand.Count(one.Number == Tree.UpPlaces ? Tree.Some(n, Tree.UpRest) : Open(tree)), 4 => Hand.NewColumn(Stored.Narrow), 5 => Hand.Number(one.Number == Tree.FarSteps ? 0 : -1), _ => Hand.Nothing(),
            },
            CommandKind.Take => number switch { 0 => Hand.Column(TakenBy(n, one.Number)), 1 => Hand.Count(RowsOf(tree, one.Number)), _ => Hand.Nothing() },
            CommandKind.Sort => number switch { 1 => Hand.Count(RowsOf(tree, one.Number)), 2 => Hand.NewColumn(Stored.Narrow), _ => Hand.Nothing() },
            CommandKind.Quotient => number switch { 0 => Hand.Count(RowsOf(tree, one.Number)), 1 => Hand.Number(Tree.Apart), 2 => Hand.NewCount(), _ => Hand.Nothing() },
            CommandKind.Either => number switch
            {
                0 => Hand.Count(RowsOf(tree, one.Number)), 1 => Hand.Count(Tree.Counted(n, one.Number == Tree.FreeRest ? Tree.FreeLeft : one.Number == Tree.FreeRows ? Tree.FreeDeep : one.Number - 1)),
                2 => Hand.NewCount(), 3 => one.Number == Tree.FreeRows ? Hand.Flag(true) : Hand.Nothing(), _ => Hand.Nothing(),
            },
            CommandKind.Tally => number switch { 0 => Hand.Count(Tree.Counted(n, Tree.FreeLeft)), 1 => Hand.Count(Tree.Counted(n, Tree.FreeDeep)), _ => Hand.Nothing() },
            CommandKind.MustEqual => number switch
            {
                0 => Hand.Count(Labels.Never()), 1 => Hand.Count(isOnce ? new Label(LoopsOf(OnceFor(tree.Tree)), Times.Of(n, Tree.Once), 0) : Tree.Counted(n, one.Number - 1)),
                2 => new Handed(Giving.FormsLoop, Labels.One(), Stored.Narrow, 0), _ => Hand.Nothing(),
            },
            CommandKind.Loop => number switch
            {
                0 => Hand.Number(Tree.Role(one.Number) is Tree.WaitLoop or Tree.MarkSlow ? 0 : Doublings), 1 => new Handed(Giving.Rounds, Labels.One(), Stored.Narrow, (int)RoundsIn(tree.Tree, one.Number)), _ => Hand.Nothing(),
            },
            CommandKind.Gather => number switch
            {
                0 => Hand.Column(Tree.Links(n)), 1 => Hand.Column(Labels.RowNumber()), 2 or 3 => Hand.Count(RowsOfTree(tree.Tree)), 4 or 5 => Hand.NewColumn(Stored.Narrow), _ => Hand.Nothing(),
            },
            CommandKind.Expand => number switch
            {
                0 => Hand.Column(Tree.Column(n, Tree.Ranges, 1)), 1 => Hand.Column(Tree.Column(n, Tree.Ranges, 2)), 2 => Hand.Count(RowsOf(tree, one.Number)), 3 => Hand.NewCount(), 4 or 5 => Hand.NewColumn(Stored.Narrow),
                _ => Hand.Nothing(),
            },
            CommandKind.Concat => number == 2 ? Hand.NewCount() : Hand.Nothing(),
            CommandKind.Walk => number switch
            {
                0 => Hand.Column(Tree.Column(n, Tree.Second, 1)), 1 => Hand.Column(Tree.Links(n)), 2 => Hand.Count(RowsOfTree(tree.Tree)), 3 => Hand.NewColumn(Stored.Narrow), 4 => Hand.NewCount(), _ => Hand.Nothing(),
            },
            CommandKind.Collapse => number switch
            {
                0 => Hand.Column(Tree.Links(n)), 1 => Hand.Column(Tree.Column(n, Tree.Second, 1)), 2 => Hand.Count(CountOf(tree.Tree.Declared)), 3 => Hand.Count(RowsOfTree(tree.Tree)), 4 => Hand.NewColumn(Stored.Narrow), 5 => Hand.Flag(false), _ => Hand.Nothing(),
            },
            _ => Hand.Nothing(),
        };
    }

    /// <summary>Enough rounds to follow a chain through every row a table can have, when each doubles the distance.</summary>
    const int Doublings = 32;

    static Parallel.Rounds RoundsIn(Ref<Node> tree, int number) =>
        Tree.Role(number) is Tree.FollowLoop or Tree.MarkRounds && TableOf(tree) is { } table && !table.IsFact ? Parallel.Rounds.DoublingsInInput : Parallel.Rounds.Doublings;

    static Parameter LoopsOf(CommandKind kind) => kind switch
    {
        CommandKind.Rise => Parameter.RiseLoops,
        CommandKind.Ascend => Parameter.AscendLoops,
        CommandKind.Walk => Parameter.WalkLoops,
        _ => Parameter.ClimbLoops,
    };

    static Ref<Declared>? SaidOf(Ref<TreeCommand> one, Handed value) => value.Is == Giving.FormsLoop ? one.Tree.Tree.Declared : null;

    [Rule]
    static Facts<Argument> Single(Table<TreeCommand> all) =>
        from one in all.Rows
        from slot in one.Tree.In.Slots.Part(0, 11).Rows
        let value = HasKernel(one.Do) ? WithKernel(one, slot.Number) : WithoutKernel(one, slot.Number)
        where value.Is != Giving.Nothing
        select new Argument(one.Tree.In, one.At, (Parameter)(32 * (int)one.Do) + slot.Number, 0, 0, 0, value, SaidOf(one, value));

    // Arguments that are lists.

    /// <summary>How many columns a command computes, takes or puts together for all rows.</summary>
    static int NewIn(int number) => Tree.Role(number) switch
    {
        Tree.Climb or Tree.Others or Tree.UpBegin => 3,
        Tree.Ranges or Tree.Far or Tree.Ends or Tree.EndsSlow or Tree.UpWays or Tree.UpMaps or Tree.MarkFew or Tree.Wait or Tree.WaitNext or Tree.Sorted or Tree.LastChildren => 2,
        Tree.FollowJoin => Tree.GathersIn(Tree.RoundsOf(number)),
        Tree.UpFew => 5,
        Tree.Give or Tree.HandedOn => 0,
        _ => 1,
    };

    static Parameter NewOf(CommandKind kind) => kind switch
    {
        CommandKind.Apply => Parameter.ApplyWrites, CommandKind.Take => Parameter.TakeTo, CommandKind.Concat => Parameter.ConcatTo, CommandKind.Count => Parameter.CountResults, _ => Parameter.One,
    };

    // Only what goes down is gathered on the way from one picked row to the next.
    static bool IsNew(Ref<TreeCommand> one, int item) => item <= NewIn(one.Number) && !(one.Number == Tree.Climb && item == 3 && one.Tree.Tree.Kind != NodeKind.SolveDown);

    [Rule]
    static Facts<Argument> Lists(Table<TreeCommand> all) =>
        from one in all.Rows
        where NewOf(one.Do) != Parameter.One
        from slot in one.Tree.In.Slots.Part(1, 5).Rows
        where IsNew(one, slot.Number)
        select new Argument(one.Tree.In, one.At, NewOf(one.Do), 0, 0, slot.Number, one.Do == CommandKind.Count ? Hand.NewCount() : Hand.NewColumn(Stored.Narrow), null);

    static Label AnyOf(int number, Label first, Label second, Label third) => number switch { 1 => first, 2 => second, 3 => third, _ => Labels.One() };

    static Label Only(int number, Label first) => number == 1 ? first : Labels.One();

    /// <summary>What a command is given a list of: the columns that it takes, changes or hands on, or the counts that end a loop. One where there is no more.</summary>
    static Label ItemOf(Ref<TreeAt> tree, int number, int item)
    {
        var n = tree.Tree.Number;
        var rounds = Tree.RoundsOf(number);
        return Tree.Role(number) switch
        {
            Tree.FarWays => AnyOf(item, Tree.Put(n, Tree.FarEnds), Tree.Put(n, Tree.FarSteps), Labels.One()),
            Tree.EndsUpdate => AnyOf(item, Tree.Column(n, Tree.Ends, 1), Tree.Column(n, Tree.Ends, 2), Labels.One()),
            Tree.DownWays or Tree.DownRows or Tree.DownUpdate => Only(item, Tree.Down(n)),
            Tree.UpClimb => AnyOf(item, Tree.Up(n), Tree.Column(n, Tree.UpBegin, 2), Labels.One()),
            Tree.FreeKids or Tree.FreeClimb => Only(item, Tree.Column(n, Tree.FreeBegin, 1)),
            Tree.UpUpdate or Tree.UpFill or Tree.UpSlowUpdate => Only(item, Tree.Up(n)),
            Tree.MarkClimb or Tree.MarkPicked or Tree.MarkWays or Tree.MarkSlowClimb => Only(item, Tree.Marked(n, false)),
            Tree.MarkJump => Only(item, Tree.Column(n, Tree.MarkFew, 1)),
            Tree.Parents => Only(item, Tree.Links(n)),
            Tree.ByParent => Only(item, Tree.Taken(n, Tree.Parents, 1)),
            Tree.Sorted => AnyOf(item, Tree.Index(n, Tree.WithParent), Tree.Taken(n, Tree.Parents, 1), Labels.One()),
            Tree.LastChildren => AnyOf(item, Tree.Taken(n, Tree.Sorted, 2), Tree.Taken(n, Tree.Sorted, 1), Labels.One()),
            Tree.UpEnds => Only(item, Tree.Column(n, Tree.UpMaps, 1)),
            Tree.UpAll => AnyOf(item, Tree.Kept(n, Tree.UpPick), Tree.Kept(n, Tree.UpWayPick), Labels.One()),
            Tree.MarkBreak or Tree.MarkSlowBreak or Tree.FollowBreak or Tree.WaitBreak => Only(item, Tree.Counted(n, number - 1)),
            Tree.MarkCarry => Only(item, Tree.Column(n, Tree.MarkNext, 1)),
            Tree.FollowCarry => item > 1 + Tree.GathersIn(rounds) ? Labels.One() : AnyOf(item, Tree.Column(n, number - 2, 1), Tree.Column(n, number - 1, 1), Tree.Column(n, number - 1, 2)),
            Tree.WaitCarry => AnyOf(item, Tree.Column(n, number - 1, 1), Tree.Column(n, number - 1, 2), Tree.Column(n, number - 2, 1)),
            _ => Labels.One(),
        };
    }

    static Parameter ItemsOf(CommandKind kind) => kind switch
    {
        CommandKind.Update => Parameter.UpdateChanges, CommandKind.Take => Parameter.TakeFrom, CommandKind.Sort => Parameter.SortWords, CommandKind.Concat => Parameter.ConcatRows,
        CommandKind.Break => Parameter.BreakCounts, CommandKind.Carry => Parameter.CarryFrom, _ => Parameter.One,
    };

    static Handed AsItem(CommandKind kind, Label label) => kind is CommandKind.Break or CommandKind.Concat ? Hand.Count(label) : Hand.Column(label);

    [Rule]
    static Facts<Argument> Items(Table<TreeCommand> all) =>
        from one in all.Rows
        where ItemsOf(one.Do) != Parameter.One
        from slot in one.Tree.In.Slots.Part(1, 3).Rows
        let item = ItemOf(one.Tree, one.Number, slot.Number)
        where item.As != Parameter.One
        select new Argument(one.Tree.In, one.At, ItemsOf(one.Do), 0, 0, slot.Number, AsItem(one.Do, item), null);

    /// <summary>What a round hands on takes the place of this.</summary>
    static Label InPlaceOf(Ref<TreeAt> tree, int number, int item)
    {
        var n = tree.Tree.Number;
        var rounds = Tree.RoundsOf(number);
        return Tree.Role(number) switch
        {
            Tree.MarkCarry => Only(item, Tree.Column(n, Tree.MarkFew, 2)),
            Tree.FollowCarry => item > 1 + Tree.GathersIn(rounds) ? Labels.One() : AnyOf(item, Tree.Column(n, rounds, 1), Tree.Gathered(n, rounds, 1), Tree.Gathered(n, rounds, 2)),
            _ => AnyOf(item, Tree.Known(n, rounds), Tree.From(n, rounds), Tree.Map(n, rounds)),
        };
    }

    [Rule]
    static Facts<Argument> Replaced(Table<TreeCommand> all) =>
        from one in all.Rows
        where one.Do == CommandKind.Carry
        from slot in one.Tree.In.Slots.Part(1, 3).Rows
        let item = InPlaceOf(one.Tree, one.Number, slot.Number)
        where item.As != Parameter.One
        select new Argument(one.Tree.In, one.At, Parameter.CarryTo, 0, 0, slot.Number, Hand.Column(item), null);

    // The picked rows, and the ends of their ways.
    [Rule]
    static Facts<Argument> Joined(Table<TreeCommand> all) =>
        from one in all.Rows
        where one.Do == CommandKind.Concat
        from slot in one.Tree.In.Slots.Part(0, 4).Rows
        let item = slot.Number / 2
        select new Argument(
            one.Tree.In, one.At, Parameter.ConcatFrom, item, 0, slot.Number % 2,
            slot.Number % 2 == 0 ? new Handed(Giving.List, Labels.One(), Stored.Narrow, 0)
            : Hand.Column(item == 0 ? Tree.Index(one.Tree.Tree.Number, Tree.UpPick) : Tree.Taken(one.Tree.Tree.Number, Tree.UpEnds, 1)), null);

    // What each row gets.

    /// <summary>Whether a value has columns. One core that goes along a chain needs what it knows of the row before.</summary>
    static bool IsStored(Ref<TreeAt> tree, int value) =>
        tree.Tree.NeedsValue.Contains(value) || tree.Tree.Kind is NodeKind.Follow or NodeKind.Collapse || (IsCpu(tree) && value == 1 && tree.Tree.IsFree is null && tree.Tree.Kind != NodeKind.SolveSequence);

    static Parameter GivenBy(CommandKind kind, int number, bool isFollow) => kind switch
    {
        CommandKind.Climb => Parameter.ClimbWrites,
        CommandKind.Rise => Parameter.RiseWrites,
        CommandKind.Ascend => Parameter.AscendWrites,
        CommandKind.Apply when number == Tree.Give => Parameter.ApplyWrites,
        CommandKind.Update when number == Tree.Give => Parameter.UpdateChanges,
        _ => Parameter.One,
    };

    [Rule]
    static Facts<Argument> Given(Table<TreeCommand> all, Table<Inside> parts, Table<TypeColumn> columns) =>
        from one in all.Rows
        where GivenBy(one.Do, one.Number, false) != Parameter.One
        join part in parts.Rows on one.Tree.Tree equals part.Of
        let value = ValueAt(part.Of.Kind, part.Role)
        where value >= 0 && IsStored(one.Tree, value)
        from type in part.Part.Type
        join column in columns.Rows on type equals column.Type
        select new Argument(
            one.Tree.In, one.At, GivenBy(one.Do, one.Number, false), 0, 0, Labels.PartOf(value, column.Leaf),
            one.Do == CommandKind.Update ? Hand.Column(Tree.Value(part.Of.Kind, part.Of.Number, true, false, value, column.Leaf)) : Hand.NewColumn(column.As), null);

    [Rule]
    static Facts<Argument> Handed(Table<TreeCommand> all, Table<PassesOn> variables, Table<TypeColumn> columns) =>
        from one in all.Rows
        where one.Number == Tree.HandedOn
        join given in variables.Rows on one.Tree.Tree equals given.Sequence
        from type in given.Variable.Type
        join column in columns.Rows on type equals column.Type
        select new Argument(one.Tree.In, one.At, Parameter.ApplyWrites, 0, 0, Labels.PartOf(given.Variable.Operator, column.Leaf), Hand.NewColumn(column.As), null);

    // Where all of it is.

    static Label NameOf(Ref<Node> tree, Ref<Node> variable, int leaf) => new(Parameter.RelationColumn, tree.Number, Labels.PartOf(variable.Operator, leaf));

    [Rule]
    static Facts<AlsoCalled> Links(Table<TreeAt> trees) =>
        from tree in trees.Rows
        from part in tree.Tree.LinkColumn
        from table in TableOf(tree.Tree)
        select new AlsoCalled(tree.In, Tree.Links(tree.Tree.Number), new Label(Parameter.TableColumn, table.Number, part));

    [Rule]
    static Facts<AlsoCalled> HandedVariables(Table<TreeAt> trees, Table<PassesOn> variables, Table<TypeColumn> columns) =>
        from tree in trees.Rows
        join given in variables.Rows on tree.Tree equals given.Sequence
        from type in given.Variable.Type
        join column in columns.Rows on type equals column.Type
        select new AlsoCalled(tree.In, NameOf(tree.Tree, given.Variable, column.Leaf), Tree.Column(tree.Tree.Number, Tree.HandedOn, Labels.PartOf(given.Variable.Operator, column.Leaf)));

    [Rule]
    static Facts<AlsoCalled> Values(Table<TreeAt> trees, Table<Inside> parts, Table<TypeColumn> columns) =>
        from tree in trees.Rows
        join part in parts.Rows on tree.Tree equals part.Of
        let value = ValueAt(part.Of.Kind, part.Role)
        where value >= 0 && IsStored(tree, value)
        from type in part.Part.Type
        join column in columns.Rows on type equals column.Type
        select new AlsoCalled(tree.In, NameOf(tree.Tree, part.Part, column.Leaf), Tree.Value(part.Of.Kind, part.Of.Number, IsCpu(tree), part.Of.IsFree is not null, value, column.Leaf));

    [Rule]
    static Facts<AlsoCalled> OwnRow(Table<TreeAt> trees) =>
        from tree in trees.Rows
        where tree.Tree.Kind is NodeKind.Visit or NodeKind.SolveSequence
        from row in tree.Tree.RowIs
        select new AlsoCalled(tree.In, NameOf(tree.Tree, row, 0), tree.Tree.Kind == NodeKind.Visit ? Tree.Index(tree.Tree.Number, Tree.Visited) : Tree.MemberOf(tree.Tree.Number));

    // A solution goes over the same rows, or looks up what a tree gave them.
    [Rule]
    static Facts<HeldFor> ForSolutions(Table<ClimbedBy> all, Table<Inside> values) =>
        from one in all.Rows
        join value in values.Rows on new { Of = one.Climbed, Role = 1 } equals new { value.Of, value.Role }
        where one.Tree.NeedsValue.Contains(value.Place)
        select new HeldFor(
            one.In, one.Climbed.Owner.Root, value.Part, Located.Columns, Tree.Value(one.Tree.Kind, one.Tree.Number, one.In.Target == Target.Cpu, one.Tree.IsFree is not null, value.Place, 0));

    [Rule]
    static Facts<AlsoCalled> HowMany(Table<TreeAt> trees) =>
        from tree in trees.Rows select new AlsoCalled(tree.In, Labels.RowsOf(tree.Tree), tree.Tree.Kind == NodeKind.Visit ? Tree.Kept(tree.Tree.Number, Tree.Visited) : RowsOfTree(tree.Tree));

    // What kernels do.

    [Rule]
    static Facts<Doing> Bodies(Table<TreeCommand> all) =>
        from one in all where HasKernel(one.Do) select new Doing(one.Tree.In, new Label(Parameter.ApplyKernel, Times.Of(one.Tree.Tree.Number, one.Number), 0), 0, Task.Solve, one.Tree.Tree, one.Number);
}
