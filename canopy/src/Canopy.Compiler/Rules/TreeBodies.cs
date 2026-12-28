using Canopy.Compiler.Division;
using Canopy.Compiler.Plan;

namespace Canopy.Compiler.Rules;

// What the kernels of trees do, line by line. See Climbing for what each command is for.

/// <summary>The kernel of a command of a tree.</summary>
/// <param name="States">How many states there are.</param>
[Fact(Combine.Any)] public readonly partial record struct TreeBody(Ref<Partition> In, Ref<Node> Tree, int Number, int States);

/// <summary>An expression or a variable of a tree or of its step, by its role there. Those of the step are counted from <see cref="TreeLines.InStep"/>.</summary>
[Fact(Combine.Any)] public readonly partial record struct TreePart(Ref<Node> Tree, int Role, Ref<Node> Is);

/// <summary>That a sequence goes over a range for each row, and not over a whole table.</summary>
[Fact(Combine.Any)] public readonly partial record struct GoesOverRange(Ref<Node> Sequence);

/// <summary>What the lines are, by the number of the command.</summary>
static class TreeLines
{
    public const int InStep = 100, StepRow = InStep, StepState = InStep + 1, Result = InStep + 2;

    const int None = Say.None, Zero = Say.Zero, One = Say.One, Here = Say.Here;

    /// <summary>
    /// How far a row climbs before it gives up. For a climb to be longer by chance is less likely than a fault of the machine. If one is, or if
    /// links form a loop, every row is solved by doubling instead.
    /// </summary>
    const int Furthest = 4096;

    /// <summary>
    /// How many rows of its way a thread remembers. A longer way is done in parts. WebGPU makes what a thread declares zero, which for so many took more than
    /// the climb itself: most ways are short. So there the last few rows of a way have a list of their own, and the long one is only made for what is above them.
    /// </summary>
    const int Remembered = 64, RememberedOfFew = 8;

    /// <summary>How many rows a thread goes on with at once when it climbs from the leaves.</summary>
    const int Turn = 64;

    static Label Made(Ref<TreeBody> t, int number, int part) => Tree.Column(t.Tree.Number, number, part);

    static Label Link(Ref<TreeBody> t) => Tree.Links(t.Tree.Number);

    static Label Put(Ref<TreeBody> t, int number) => Tree.Put(t.Tree.Number, number);

    static Label Ids(Ref<TreeBody> t) => Tree.Index(t.Tree.Number, Tree.Pick);

    static Label Value(Ref<TreeBody> t, int value) =>
        Tree.Value(t.Tree.Kind, t.Tree.Number, t.In.Target == Target.Cpu, t.Tree.IsFree is not null, value, 0);

    static bool IsCpu(Ref<TreeBody> t) => t.In.Target == Target.Cpu;

    static bool IsStored(Ref<TreeBody> t, int value) =>
        t.Tree.NeedsValue.Contains(value) || (IsCpu(t) && value == 1 && t.Tree.IsFree is null && t.Tree.Kind != NodeKind.SolveSequence);

    static SaidLine PutValue(Ref<TreeBody> t, int value, int line) => IsStored(t, value) ? Say.PutAll(Value(t, value), line, Here) : Say.Nothing();

    /// <summary>The role of the start of a tree, and that of what children are together.</summary>
    const int Start = 2, Combined = 5;

    // Some lines that many bodies have.

    /// <summary>The number of the state that a tree starts with.</summary>
    static SaidLine Begin(int i, int at) => i == 0 ? Say.Value(Start) : Say.NumberOf(at);

    const int BeginLines = 2;

    /// <summary>The number of the state after a row, from that of the state before it.</summary>
    static SaidLine Next(int i, int at, int row, int state) => i switch { 0 => Say.StateOf(state, Start), 1 => Say.ValueUnder(Result, row, at), _ => Say.NumberOf(at + 1) };

    const int NextLines = 3;

    /// <summary>The state of a row with those of the siblings before it, from the one of these and the one of its children.</summary>
    static SaidLine Node(int i, int at, int row, int before, int below) => i switch
    {
        0 => Say.StateOf(below, Start), 1 => Say.ValueUnder(Result, row, at), 2 => Say.StateOf(before, Start), 3 => Say.ValueUnder(Combined, at + 2, at + 1), _ => Say.NumberOf(at + 3),
    };

    const int NodeLines = 5;

    /// <summary>Whether a row is there and has no state yet.</summary>
    static SaidLine IsOpen(int i, int at, Label known, int row) => i switch { 0 => Say.IsRow(row), 1 => Say.SeeOrNothing(known, row), 2 => Say.Less(at + 1, Zero), _ => Say.And(at, at + 2) };

    const int OpenLines = 4;

    /// <summary>Whether a row is marked and the one that it links to is not.</summary>
    static SaidLine IsUnmarked(Ref<TreeBody> t, int i) => i switch
    {
        0 => Say.SeeFlag(Made(t, Tree.Marks, 1), Here),
        1 => Say.Get(Link(t), Here),
        2 => Say.IsRow(1),
        3 => Say.SeeOrNothing(Made(t, Tree.Marks, 1), 1),
        4 => Say.AreSame(3, Zero),
        5 => Say.And(2, 4),
        _ => Say.And(0, 5),
    };

    const int UnmarkedLines = 7;

    // Numbers that are counted: whether something is missing or there, and maybe only where something else is so.

    static SaidLine Counts(int i, Label column, bool isMissing, bool hasOther, Label other) => i switch
    {
        0 => Say.Get(column, Here),
        1 => isMissing ? Say.Less(0, Zero) : Say.IsRow(0),
        2 => hasOther ? Say.GetFlag(other, Here) : Say.Nothing(),
        3 => hasOther ? Say.And(2, 1) : Say.Nothing(),
        4 => Say.Give(hasOther ? 3 : 1),
        _ => Say.Nothing(),
    };

    static SaidLine Count(Ref<TreeBody> t, int i)
    {
        var n = t.Tree.Number;
        var ends = Made(t, Tree.Ends, 1);
        return Tree.Role(t.Number) switch
        {
            // A loop that no chain enters does no harm.
            Tree.InLoop => Counts(i, ends, true, t.Tree.Kind == NodeKind.Visit, Made(t, Tree.Second, 1)),
            Tree.EndsOpen => Counts(i, ends, true, false, ends),
            Tree.DownOpen => Counts(i, Tree.Down(n), true, false, ends),
            Tree.DownLoop => Counts(i, Made(t, Tree.DownSlow, 1), false, false, ends),
            Tree.MarkOpen => Counts(i, Made(t, Tree.MarkFew, 2), false, true, Made(t, Tree.MarkFew, 1)),
            Tree.FollowOpen => Counts(i, Made(t, Tree.RoundsOf(t.Number), 1), false, false, ends),
            Tree.WaitOpen => Counts(i, Tree.Known(n, Tree.RoundsOf(t.Number)), true, false, ends),
            Tree.MarkSlowOpen => i < UnmarkedLines ? IsUnmarked(t, i) : i == UnmarkedLines ? Say.Give(UnmarkedLines - 1) : Say.Nothing(),
            _ => Counts(i, Tree.Up(n), true, false, ends),
        };
    }

    // Links, and what else is asked of each row at first.

    static SaidLine PickFlags(Ref<TreeBody> t, int i) => i switch
    {
        0 => Say.Get(Link(t), Here), 1 => Say.Less(0, Zero), 2 => Say.IsSampled(Here), 3 => Say.Op(BinaryKind.Or, 1, 2), 4 => Say.Put(Made(t, Tree.PickFlags, 1), 3, Here), _ => Say.Nothing(),
    };

    // Lets a picked row climb to the next. The room has what the row makes of each state that the row it climbs to could have.
    static SaidLine Climb(Ref<TreeBody> t, int i)
    {
        var states = t.Tree.Kind == NodeKind.SolveDown ? t.States : 0;
        const int Row = 0, To = 2, Taken = 3, Map = 4, Steps = 5;
        var loop = Steps + states * (NextLines + 1);
        var changed = loop + 10;
        var kept = changed + states * (NextLines + 1);
        var rest = kept + states;
        var end = rest + 14;
        if (i < Steps)
            return i switch { Row => Say.Get(Ids(t), Here), 1 => Say.Get(Link(t), Row), To => Say.Vary(1), Taken => Say.Vary(Zero), _ => states > 0 ? Say.Room(states) : Say.Nothing() };
        if (i < loop)
        {
            var state = (i - Steps) / (NextLines + 1);
            var line = (i - Steps) % (NextLines + 1);
            return line < NextLines ? Next(line, i - line, Row, Say.Number(state)) : Say.Into(Map, Say.Number(state), i - 1);
        }

        if (i < changed)
            return (i - loop) switch
            {
                0 => Say.Loop(),
                1 => Say.Look(To),
                2 => Say.IsRow(loop + 1),
                3 => Say.Look(Taken),
                4 => Say.Less(loop + 3, Say.Number(Furthest)),
                5 => Say.GetOrNothing(Made(t, Tree.PickFlags, 1), loop + 1),
                6 => Say.AreSame(loop + 5, Zero),
                7 => Say.And(loop + 4, loop + 6),
                8 => Say.And(loop + 2, loop + 7),
                _ => Say.While(loop + 8),
            };
        if (i < kept)
        {
            var state = (i - changed) / (NextLines + 1);
            var line = (i - changed) % (NextLines + 1);
            return line < NextLines ? Next(line, i - line, loop + 1, Say.Number(state)) : Say.From(Map, i - 1);
        }

        // All of the room is read before any of it changes.
        if (i < rest) return Say.Into(Map, Say.Number(i - kept), changed + (i - kept) * (NextLines + 1) + NextLines);
        if (i < end)
            return (i - rest) switch
            {
                0 => Say.Add(loop + 3, One),
                1 => Say.Set(Taken, rest),
                2 => Say.Get(Link(t), loop + 1),
                3 => Say.Set(To, rest + 2),
                4 => Say.End(),
                5 => Say.Look(To),
                6 => Say.Look(Taken),
                7 => Say.IsRow(rest + 5),
                8 => Say.Less(rest + 6, Say.Number(Furthest)),
                9 => Say.GetOrNothing(Put(t, Tree.PickPlaces), rest + 5),

                // The place of the next one above, or the row's own if it gave up, and how many rows are in between.
                10 => Say.If(rest + 8, rest + 9, Here),
                11 => Say.If(rest + 7, rest + 10, None),
                12 => Say.Put(Made(t, Tree.Climb, 1), rest + 11, Here),
                _ => Say.Put(Made(t, Tree.Climb, 2), rest + 6, Here),
            };
        if (i >= end + 3 * states) return Say.Nothing();
        var last = (i - end) / 3;
        return ((i - end) % 3) switch { 0 => Say.From(Map, Say.Number(last)), 1 => Say.Entry(Here, states, Say.Number(last)), _ => Say.Put(Made(t, Tree.Climb, 3), i - 2, i - 1) };
    }

    // Where chains end.

    /// <summary>Where the first link of a row leads to, and how far that is.</summary>
    static SaidLine First(Ref<TreeBody> t, int i)
    {
        var isFar = t.Number == Tree.Far;
        return i switch
        {
            0 => Say.Get(isFar ? Made(t, Tree.Climb, 1) : Link(t), Here),
            1 => Say.IsRow(0),
            2 => Say.If(1, 0, Here),
            3 => Say.Put(Made(t, t.Number, 1), 2, Here),
            4 => isFar ? Say.Get(Made(t, Tree.Climb, 2), Here) : Say.Nothing(),
            5 => isFar ? Say.Add(4, One) : Say.Nothing(),
            6 => Say.If(1, isFar ? 5 : One, Zero),
            7 => Say.Put(Made(t, t.Number, 2), 6, Here),
            _ => Say.Nothing(),
        };
    }

    static SaidLine FarFound(Ref<TreeBody> t, int i) => i switch
    {
        0 => Say.Get(Made(t, Tree.FarRounds, 1), Here),
        1 => Say.IsRow(0),
        2 => Say.Get(Made(t, Tree.Far, 1), Here),
        3 => Say.Get(Ids(t), 2),
        4 => Say.If(1, None, 3),
        5 => Say.Put(Made(t, t.Number, 1), 4, Here),
        _ => Say.Nothing(),
    };

    // Lets each picked row solve those between it and the next one above: its row, how many are between, and the row above. Those that cannot
    // are left out.

    const int WayRow = 0, WayAbove = 6, WayLength = 10, WayLines = 11;

    static SaidLine Way(Ref<TreeBody> t, int i, Label known) => i switch
    {
        WayRow => Say.Get(Ids(t), Here),
        1 => Say.Get(Made(t, Tree.Climb, 1), Here),
        2 => Say.IsRow(1),
        3 => Say.Differ(1, Here),
        4 => Say.And(2, 3),
        5 => Say.Require(4),
        WayAbove => Say.GetOrNothing(Ids(t), 1),
        7 => Say.SeeOrNothing(known, WayAbove),
        8 => Say.IsRow(7),
        9 => Say.Require(8),
        _ => Say.Get(Made(t, Tree.Climb, 2), Here),
    };

    // The distance from above is enough, so the rows can be gone over in any order.
    static SaidLine FarWays(Ref<TreeBody> t, int i)
    {
        const int Last = WayLines, Before = Last + 1, At = Last + 2, Passed = Last + 3;
        var ends = Put(t, Tree.FarEnds);
        var steps = Put(t, Tree.FarSteps);
        return i < WayLines ? Way(t, i, ends) : (i - WayLines) switch
        {
            0 => Say.See(ends, WayAbove),
            1 => Say.See(steps, WayAbove),
            2 => Say.Vary(WayRow),
            3 => Say.Vary(Zero),
            4 => Say.Loop(),
            5 => Say.Look(Passed),
            6 => Say.Less(Last + 5, WayLength),
            7 => Say.While(Last + 6),
            8 => Say.Look(At),
            9 => Say.Get(Link(t), Last + 8),
            10 => Say.Set(At, Last + 9),
            11 => Say.Subtract(WayLength, Last + 5),
            12 => Say.Add(Before, Last + 11),
            13 => Say.Put(ends, Last, Last + 9),
            14 => Say.Put(steps, Last + 12, Last + 9),
            15 => Say.Add(Last + 5, One),
            16 => Say.Set(Passed, Last + 15),
            17 => Say.End(),
            _ => Say.Nothing(),
        };
    }

    // What rows find here goes elsewhere, because one that is solved meanwhile could show its end before its steps.
    static SaidLine Ends(Ref<TreeBody> t, int i)
    {
        const int At = 0, Length = 1;
        var ends = Put(t, Tree.FarEnds);
        var steps = Put(t, Tree.FarSteps);
        return i switch
        {
            At => Say.Vary(Here),
            Length => Say.Vary(Zero),
            2 => Say.Loop(),
            3 => Say.Look(At),
            4 => Say.Get(ends, 3),
            5 => Say.Less(4, Zero),
            6 => Say.Get(Link(t), 3),
            7 => Say.IsRow(6),
            8 => Say.Look(Length),
            9 => Say.Less(8, Say.Number(Furthest)),
            10 => Say.And(7, 9),
            11 => Say.And(5, 10),
            12 => Say.While(11),
            13 => Say.Set(At, 6),
            14 => Say.Add(8, One),
            15 => Say.Set(Length, 14),
            16 => Say.End(),
            17 => Say.Look(At),
            18 => Say.Get(ends, 17),
            19 => Say.Put(Made(t, t.Number, 1), 18, Here),
            20 => Say.Look(Length),
            21 => Say.Get(steps, 17),
            22 => Say.Add(21, 20),
            23 => Say.Put(Made(t, t.Number, 2), 22, Here),
            _ => Say.Nothing(),
        };
    }

    static SaidLine EndsUpdate(Ref<TreeBody> t, int i) => i switch
    {
        0 => Say.Get(Made(t, Tree.EndsRounds, 1), Here),
        1 => Say.IsRow(0),
        2 => Say.Get(Made(t, Tree.EndsSlow, 1), Here),
        3 => Say.If(1, None, 2),
        4 => Say.Put(Made(t, Tree.Ends, 1), 3, Here),
        5 => Say.Get(Made(t, Tree.EndsSlow, 2), Here),
        6 => Say.Put(Made(t, Tree.Ends, 2), 5, Here),
        _ => Say.Nothing(),
    };

    // One round of following links to their ends. Each row takes over what the one it links to has gathered, and then links to where that one did.

    /// <summary>The first links are needed later, so the rounds change a copy.</summary>
    static SaidLine Follow(Ref<TreeBody> t, int i) => i switch
    {
        0 => Say.Get(Tree.FirstLinks(t.Tree.Number, Tree.RoundsOf(t.Number)), Here), 1 => Say.Put(Made(t, t.Number, 1), 0, Here), _ => Say.Nothing(),
    };

    static SaidLine FollowNext(Ref<TreeBody> t, int i, Label links) => i switch
    {
        0 => Say.Get(links, Here), 1 => Say.IsRow(0), 2 => Say.GetOrNothing(links, 0), 3 => Say.If(1, 2, None), 4 => Say.Put(Made(t, t.Number, 1), 3, Here), _ => Say.Nothing(),
    };

    /// <summary>Stores what a row and the one that it links to have together, or what it has if it links to none.</summary>
    static SaidLine FollowJoin(Ref<TreeBody> t, int i)
    {
        var n = t.Tree.Number;
        var rounds = Tree.RoundsOf(t.Number);
        var first = Tree.Gathered(n, rounds, 1);
        var second = Tree.Gathered(n, rounds, 2);
        if (i == 0) return Say.Get(Made(t, rounds, 1), Here);
        if (i == 1) return Say.IsRow(0);
        if (Tree.GathersIn(rounds) == 2)
            return i switch
            {
                2 => Say.GetOrNothing(first, 0),
                3 => Say.Get(first, Here),
                4 => Say.If(1, 2, 3),
                5 => Say.Put(Made(t, t.Number, 1), 4, Here),
                6 => Say.Get(second, Here),
                7 => Say.GetOrNothing(second, 0),
                8 => Say.Add(6, 7),
                9 => Say.If(1, 8, 6),
                10 => Say.Put(Made(t, t.Number, 2), 9, Here),
                _ => Say.Nothing(),
            };
        const int Each = 7;
        var state = (i - 2) / Each;
        var at = 2 + state * Each;
        if (state >= t.States) return Say.Nothing();
        return (i - at) switch
        {
            0 => Say.Entry(0, t.States, Say.Number(state)),
            1 => Say.GetOrNothing(first, at),
            2 => Say.If(1, at + 1, Say.Number(state)),
            3 => Say.Entry(Here, t.States, at + 2),
            4 => Say.Get(first, at + 3),
            5 => Say.Entry(Here, t.States, Say.Number(state)),
            _ => Say.Put(Made(t, t.Number, 1), at + 4, at + 5),
        };
    }

    // States from the roots down.

    /// <summary>What each row makes of each state.</summary>
    static SaidLine Maps(Ref<TreeBody> t, int i)
    {
        const int Each = NextLines + 2;
        var state = i / Each;
        var line = i % Each;
        if (state >= t.States) return Say.Nothing();
        return line < NextLines ? Next(line, i - line, Here, Say.Number(state)) : line == NextLines ? Say.Entry(Here, t.States, Say.Number(state)) : Say.Put(Made(t, t.Number, 1), i - 2, i - 1);
    }

    static SaidLine DownSome(Ref<TreeBody> t, int i) => i switch
    {
        < BeginLines => Begin(i, 0),
        2 => Say.Get(Made(t, Tree.DownRounds, 1), Here),
        3 => Say.IsRow(2),
        4 => Say.Entry(Here, t.States, 1),
        5 => Say.Get(Made(t, Tree.Climb, 3), 4),
        6 => Say.If(3, None, 5),
        7 => Say.Put(Made(t, t.Number, 1), 6, Here),
        _ => Say.Nothing(),
    };

    /// <summary>
    /// Goes along a way of so many links that begins at a row, from its upper end down, and gives each row its state. It stops above that row.
    /// </summary>
    static SaidLine Fill(Ref<TreeBody> t, int i, int at, int row, int length, int above, Label known)
    {
        const int Few = PartOfFill + 2;
        if (t.In.Target != Target.WebGpu) return i < Few ? Say.Nothing() : FillPart(t, i - Few, at + Few, row, length, above, known, Remembered, 0);
        return i switch
        {
            < PartOfFill => FillPart(t, i, at, row, length, above, known, Remembered, RememberedOfFew),
            PartOfFill => Say.Look(at + LeftOfFill),
            PartOfFill + 1 => Say.Look(at + 1),
            _ => FillPart(t, i - Few, at + Few, row, at + PartOfFill, -1 - (at + PartOfFill + 1), known, RememberedOfFew, 0),
        };
    }

    const int PartOfFill = 46, LeftOfFill = 2, FillLines = 2 * PartOfFill + 2, StateOfFill = PartOfFill + 3;

    /// <summary>What a body with that has at most, which is more than what one that climbs from the leaves has.</summary>
    const int FilledLines = 40 + FillLines;

    /// <param name="above">The row above the way, or if it is negative, -1 less the line that has the number of its state.</param>
    /// <param name="most">How many rows are remembered at once.</param>
    /// <param name="until">Ends once so many rows or fewer are left.</param>
    static SaidLine FillPart(Ref<TreeBody> t, int i, int at, int row, int length, int above, Label known, int most, int until)
    {
        var state = at + 1;
        var left = at + LeftOfFill;
        var last = at + 4;
        var path = at + 7;
        var first = at + 9;
        var to = at + 10;
        var passed = at + 11;
        var below = at + 29;
        return i switch
        {
            0 => above < 0 ? Say.Nothing() : Say.See(known, above),
            1 => Say.Vary(above < 0 ? -1 - above : at),
            2 => Say.Vary(length),
            3 => Say.Loop(),

            // The rows are counted from the lower end. This turn has those from after the first up to the last.
            4 => Say.Look(left),
            5 => Say.Less(Say.Number(until), last),
            6 => Say.While(at + 5),
            7 => Say.Room(most),
            8 => Say.Subtract(last, Say.Number(most)),
            9 => Say.Op(BinaryKind.Max, at + 8, Zero),
            10 => Say.Vary(row),
            11 => Say.Vary(Zero),
            12 => Say.Loop(),
            13 => Say.Look(passed),
            14 => Say.Less(at + 13, last),
            15 => Say.While(at + 14),
            16 => Say.Look(to),
            17 => Say.Get(Link(t), at + 16),
            18 => Say.Set(to, at + 17),
            19 => Say.Subtract(at + 13, first),
            20 => Say.IsRow(at + 19),
            21 => Say.When(at + 20),
            22 => Say.Into(path, at + 19, at + 17),
            23 => Say.End(),
            24 => Say.Add(at + 13, One),
            25 => Say.Set(passed, at + 24),
            26 => Say.End(),
            27 => Say.Subtract(last, first),
            28 => Say.Subtract(at + 27, One),
            29 => Say.Vary(at + 28),
            30 => Say.Loop(),
            31 => Say.Look(below),
            32 => Say.IsRow(at + 31),
            33 => Say.While(at + 32),
            34 => Say.From(path, at + 31),
            35 => Say.Look(state),
            < 36 + NextLines => Next(i - 36, at + 36, at + 34, at + 35),
            39 => Say.Set(state, at + 38),
            40 => Say.Put(known, at + 38, at + 34),
            41 => Say.Subtract(at + 31, One),
            42 => Say.Set(below, at + 41),
            43 => Say.End(),
            44 => Say.Set(left, first),
            _ => Say.End(),
        };
    }

    static SaidLine DownWays(Ref<TreeBody> t, int i) =>
        i < WayLines ? Way(t, i, Tree.Down(t.Tree.Number)) : i < WayLines + FillLines ? Fill(t, i - WayLines, WayLines, WayRow, WayLength, WayAbove, Tree.Down(t.Tree.Number)) : Say.Nothing();

    /// <summary>Each row that is still open solves those from it up to the first that is solved.</summary>
    /// <param name="at">Where the lines begin.</param>
    /// <param name="known">The states after rows, less than 0 where there is none yet.</param>
    static SaidLine DownRows(Ref<TreeBody> t, int i, int at, Label known)
    {
        const int FillFrom = 27, OwnFrom = FillFrom + FillLines;
        var above = at + 4;
        var length = at + 5;
        var own = at + OwnFrom;
        return i switch
        {
            0 => Say.See(known, Here),
            1 => Say.Less(at, Zero),
            2 => Say.Require(at + 1),
            3 => Say.Get(Link(t), Here),
            4 => Say.Vary(at + 3),
            5 => Say.Vary(Zero),
            6 => Say.Loop(),
            7 => Say.Look(above),
            8 => Say.IsRow(at + 7),
            9 => Say.Look(length),
            10 => Say.Less(at + 9, Say.Number(Furthest)),
            11 => Say.SeeOrNothing(known, at + 7),
            12 => Say.Less(at + 11, Zero),
            13 => Say.And(at + 10, at + 12),
            14 => Say.And(at + 8, at + 13),
            15 => Say.While(at + 14),
            16 => Say.Get(Link(t), at + 7),
            17 => Say.Set(above, at + 16),
            18 => Say.Add(at + 9, One),
            19 => Say.Set(length, at + 18),
            20 => Say.End(),
            21 => Say.Look(above),
            22 => Say.IsRow(at + 21),
            23 => Say.Look(length),
            24 => Say.Less(at + 23, Say.Number(Furthest)),
            25 => Say.And(at + 22, at + 24),
            26 => Say.Require(at + 25),
            < OwnFrom => Fill(t, i - FillFrom, at + FillFrom, Here, at + 23, at + 21, known),
            OwnFrom => Say.Look(at + FillFrom + StateOfFill),
            < OwnFrom + 1 + NextLines => Next(i - OwnFrom - 1, own + 1, Here, own),
            OwnFrom + 1 + NextLines => Say.Put(known, own + NextLines, Here),
            _ => Say.Nothing(),
        };
    }

    // Whatever is left lies above a loop, or was not found by a chance that never comes.
    static SaidLine DownUpdate(Ref<TreeBody> t, int i) => i switch
    {
        < BeginLines => Begin(i, 0), 2 => Say.Entry(Here, t.States, 1), 3 => Say.Get(Made(t, Tree.DownMaps, 1), 2), 4 => Say.Put(Tree.Down(t.Tree.Number), 3, Here), _ => Say.Nothing(),
    };

    // What rows that several threads solved give to whoever asked.

    // On the CPU these are the few rows that one core left out.
    static SaidLine GiveEnds(Ref<TreeBody> t, int i) => i switch
    {
        0 => Say.Get(Made(t, Tree.Ends, 1), Here), 1 => Say.Put(Value(t, 0), 0, Here), 2 => Say.Get(Made(t, Tree.Ends, 2), Here), 3 => Say.Put(Value(t, 1), 2, Here), _ => Say.Nothing(),
    };

    /// <summary>
    /// What a row gets from the states after rows in one of two columns: that of a climb that has solved all, or that of the rounds, which have run otherwise.
    /// Both are read as one number, so that what the row gets is worked out once.
    /// </summary>
    static SaidLine GiveDown(Ref<TreeBody> t, int i)
    {
        const int Before = 6, After = 7, Climbed = 8, Lines = 7, Rest = Climbed + Lines, Ends = Rest + 1 + Lines;

        // A sequence has no climb, but only the rounds.
        if (t.Tree.Kind != NodeKind.SolveDown)
            return i switch
            {
                < BeginLines => Begin(i, 0),
                2 => Say.Get(Link(t), Here),
                3 => Say.IsRow(2),
                4 => Say.GetOrNothing(Tree.Down(t.Tree.Number), 2),
                5 => Say.If(3, 4, 1),
                6 => Say.StateOf(5, Start),
                7 => PutValue(t, 0, 6),
                8 => Say.Get(Tree.Down(t.Tree.Number), Here),
                9 => Say.StateOf(8, Start),
                10 => PutValue(t, 1, 9),
                _ => Say.Nothing(),
            };
        return i switch
        {
            < BeginLines => Begin(i, 0),
            2 => Say.Get(Link(t), Here),
            3 => Say.IsRow(2),
            4 => Say.Rows(Tree.Counted(t.Tree.Number, Tree.FreeLeft)),
            5 => Say.AreSame(4, Zero),
            Before or After => Say.Vary(Zero),
            < Rest => NumbersFrom(t, i - Climbed, Climbed, 5, CellsOf(t), Before, After),
            Rest => Say.Not(5),
            < Ends => NumbersFrom(t, i - Rest - 1, Rest + 1, Rest, Tree.Down(t.Tree.Number), Before, After),
            Ends => Say.Look(Before),
            Ends + 1 => Say.StateOf(Ends, Start),
            Ends + 2 => PutValue(t, 0, Ends + 1),
            Ends + 3 => Say.Look(After),
            Ends + 4 => Say.StateOf(Ends + 3, Start),
            Ends + 5 => PutValue(t, 1, Ends + 4),
            _ => Say.Nothing(),
        };
    }

    /// <summary>If something holds, takes the numbers of the states before and after a row from a column with those after each. Line 1 has that of the start.</summary>
    static SaidLine NumbersFrom(Ref<TreeBody> t, int i, int at, int condition, Label known, int before, int after) => i switch
    {
        0 => Say.When(condition),
        1 => IsStored(t, 0) ? Say.GetOrNothing(known, 2) : Say.Nothing(),
        2 => IsStored(t, 0) ? Say.If(3, at + 1, 1) : Say.Nothing(),
        3 => IsStored(t, 0) ? Say.Set(before, at + 2) : Say.Nothing(),
        4 => IsStored(t, 1) ? Say.Get(known, Here) : Say.Nothing(),
        5 => IsStored(t, 1) ? Say.Set(after, at + 4) : Say.Nothing(),
        _ => Say.End(),
    };

    // The climb from the roots down on a card.

    static SaidLine Fallen(Ref<TreeBody> t, int i) => t.Number switch
    {
        // Only the roots are solved from the start.
        Tree.FreeBegin => i switch
        {
            < BeginLines => Begin(i, 0),
            < BeginLines + NextLines => Next(i - BeginLines, BeginLines, Here, 1),
            5 => Say.Get(Link(t), Here),
            6 => Say.IsRow(5),
            7 => Say.If(6, None, 4),
            8 => Say.Put(CellsOf(t), 7, Here),
            _ => Say.Nothing(),
        },
        Tree.FreeDeep => FreeDeep(t, i),
        Tree.FreeClimb => DownRows(t, i, 0, CellsOf(t)),
        _ => i switch { 0 => Say.Get(CellsOf(t), Here), 1 => Say.Less(0, Zero), 2 => Say.Give(1), _ => Say.Nothing() },
    };

    // The state of the last child has all children in it.
    // The climb on a card. What each row has for it is told at Tree.CellsOf.

    static Label CellsOf(Ref<TreeBody> t) => Tree.Column(t.Tree.Number, Tree.FreeBegin, 1);

    static bool IsPacked(Ref<TreeBody> t) => Tree.CellsOf(t.Tree, t.In.Target) == 1;

    /// <summary>How many bits the word with the children that are still to come has before the one that says whether there are any.</summary>
    static int BitsBefore(Ref<TreeBody> t) => IsPacked(t) ? t.Tree.CodeBits ?? 0 : 0;

    static int HasAny(Ref<TreeBody> t) => 1 << BitsBefore(t);

    /// <summary>The places of the state of a row's children, and of how many are still to come.</summary>
    static SaidLine StateAt(Ref<TreeBody> t, int row) => Say.Entry(row, Tree.CellsOf(t.Tree, t.In.Target), Zero);

    static SaidLine ToComeAt(Ref<TreeBody> t, int row) => Say.Entry(row, Tree.CellsOf(t.Tree, t.In.Target), Say.Number(Tree.CellsOf(t.Tree, t.In.Target) - 1));

    static SaidLine ToCome(Ref<TreeBody> t, int word) => Say.Op(BinaryKind.ShiftRightUnsigned, word, Say.Number(BitsBefore(t) + 1));

    /// <summary>The bits of the state in a word that may have others after them.</summary>
    static SaidLine OnlyState(Ref<TreeBody> t, int word) => Say.And(word, Say.Number(IsPacked(t) ? HasAny(t) - 1 : 255));

    /// <summary>The bits of a state.</summary>
    static int Code(Ref<TreeBody> t, int state) => (int)((t.Tree.StateCodes ?? 0L) >> (8 * state)) & 255;

    static int StatesOf(Ref<TreeBody> t) => t.Tree.CanRise ?? 1;

    /// <summary>How many lines it takes to find the number of a state by its bits, or its bits by its number.</summary>
    const int CodeLines = 2 * (Tree.Few - 1);

    /// <summary>The line that has what these lines find, which begin at another.</summary>
    static int Found(Ref<TreeBody> t, int at, bool isCode) => StatesOf(t) < 2 ? Say.Number(isCode ? Code(t, 0) : 0) : at + 2 * (StatesOf(t) - 2) + 1;

    /// <summary>Compares with one state after another. The first needs no look: it is what is not any other.</summary>
    static SaidLine Find(Ref<TreeBody> t, int i, int at, int from, bool isCode)
    {
        var state = i / 2 + 1;
        if (state >= StatesOf(t)) return Say.Nothing();
        if (i % 2 == 0) return Say.AreSame(from, Say.Number(isCode ? state : Code(t, state)));
        return Say.If(at + i - 1, Say.Number(isCode ? Code(t, state) : state), i == 1 ? Say.Number(isCode ? Code(t, 0) : 0) : at + i - 2);
    }

    static SaidLine Climbed(Ref<TreeBody> t, int i) => t.Number switch
    {
        Tree.FreeBegin => FreeBegin(t, i),
        Tree.FreeDeep => FreeDeep(t, i),
        Tree.FreeKids => FreeKids(t, i),
        Tree.FreeClimb => FreeClimb(t, i),
        _ => FreeLeft(t, i),
    };

    /// <summary>Whether a row has no state yet. Whoever comes to a row last goes on with it, or else its parent waits for it for ever.</summary>
    static SaidLine FreeLeft(Ref<TreeBody> t, int i) => i switch
    {
        0 => ToComeAt(t, Here),
        1 => Say.Get(CellsOf(t), 0),
        2 => ToCome(t, 1),
        3 => Say.Differ(2, Zero),
        4 => Say.Give(3),
        _ => Say.Nothing(),
    };

    /// <summary>Whether a row has what it adds itself from the start. Then its state before that is not known any more.</summary>
    static bool BeginsWithOwn(Ref<TreeBody> t) => t.Tree.HasOwnFirst && !t.Tree.NeedsValue.Contains(0);

    /// <summary>The state of no children has no bits.</summary>
    static SaidLine FreeBegin(Ref<TreeBody> t, int i) => i switch
    {
        0 => StateAt(t, Here),
        1 => Say.Put(CellsOf(t), BeginsWithOwn(t) ? Found(t, OwnCodes, true) : Zero, 0),
        2 => ToComeAt(t, Here),
        3 => IsPacked(t) ? Say.Nothing() : Say.Put(CellsOf(t), Zero, 2),
        >= OwnPart and < OwnPart + NextLines => BeginsWithOwn(t) ? Next(i - OwnPart, OwnPart, Here, Say.Number(t.Tree.IsFree ?? 0)) : Say.Nothing(),
        >= OwnCodes and < OwnCodes + CodeLines => BeginsWithOwn(t) ? Find(t, i - OwnCodes, OwnCodes, OwnPart + NextLines - 1, true) : Say.Nothing(),
        _ => Say.Nothing(),
    };

    const int OwnPart = 4, OwnCodes = OwnPart + NextLines;

    /// <summary>Whether a row of those that walk does not reach a root within so many steps.</summary>
    static SaidLine FreeDeep(Ref<TreeBody> t, int i) => i switch
    {
        0 => Say.Rows(Climbing.CountOf(Climbing.TableOf(t.Tree))),
        2 => Say.Op(BinaryKind.Multiply, Here, Say.Number(Tree.Apart)),
        4 => Say.Vary(2),
        5 => Say.Vary(Zero),
        6 => Say.Loop(),
        7 => Say.Look(4),
        8 => Say.Look(5),
        9 => Say.IsRow(7),
        10 => Say.Less(8, Say.Number(Tree.Walk)),
        11 => Say.And(9, 10),
        13 => Say.While(11),
        14 => Say.GetOrNothing(Link(t), 7),
        15 => Say.Set(4, 14),
        16 => Say.Add(8, One),
        17 => Say.Set(5, 16),
        18 => Say.End(),
        19 => Say.Look(4),
        20 => Say.IsRow(19),
        // Or whether a parent may have more children than can be counted.
        22 => Say.Op(BinaryKind.ShiftRightUnsigned, 0, Say.Number(31 - BitsBefore(t))),
        23 => Say.Differ(22, Zero),
        24 => Say.Op(BinaryKind.Or, 20, 23),
        25 => Say.Give(24),
        _ => Say.Nothing(),
    };

    static SaidLine FreeKids(Ref<TreeBody> t, int i) => i switch
    {
        3 => Say.Get(Link(t), Here),
        4 => Say.IsRow(3),
        5 => Say.When(4),
        6 => ToComeAt(t, 3),
        7 => Say.Gain(CellsOf(t), 6, Say.Number(2 * HasAny(t)), false),
        // What the addition gives says who came first.
        8 => ToCome(t, 7),
        10 => Say.AreSame(8, Zero),
        11 => Say.When(10),
        12 => Say.Unite(CellsOf(t), 6, Say.Number(HasAny(t))),
        13 => Say.End(),
        14 => Say.End(),
        _ => Say.Nothing(),
    };

    const int ClimbNumbers = 60, ClimbCodes = ClimbNumbers + CodeLines, ClimbLines = ClimbCodes + CodeLines;

    /// <summary>
    /// From each row without children upward: the bits of the row's state are added to its parent's if one of them is missing there, and the last
    /// child to come goes on with the parent.
    /// </summary>
    static SaidLine FreeClimb(Ref<TreeBody> t, int i)
    {
        var cells = CellsOf(t);
        const int At = 8, Turns = 9, Going = 11, Known = 12, Held = 16, Mine = 17, Up = 21, Seen = 27, Left = 35;
        var isOwn = BeginsWithOwn(t);
        var bits = isOwn ? Mine : Found(t, ClimbCodes, true);
        return i switch
        {
            // What the row has itself, if it is not in the word that says how many are still to come.
            0 => isOwn && !IsPacked(t) ? StateAt(t, Here) : Say.Nothing(),
            1 => isOwn && !IsPacked(t) ? Say.See(cells, 0) : Say.Nothing(),
            2 => isOwn ? OnlyState(t, IsPacked(t) ? 4 : 1) : Say.Nothing(),
            3 => ToComeAt(t, Here),
            4 => Say.See(cells, 3),
            5 => Say.And(4, Say.Number(HasAny(t))),
            6 => Say.AreSame(5, Zero),
            7 => Say.Require(6),
            At => Say.Vary(Here),
            Turns => Say.Vary(Zero),
            10 => Say.AreSame(Zero, Zero),
            Going => Say.Vary(10),
            Known => Say.Vary(isOwn ? 2 : Zero),
            13 => Say.Loop(),
            14 => Say.Look(Going),
            15 => Say.While(14),
            Held => Say.Look(At),
            Mine => Say.Look(Known),
            > Mine and <= Mine + NextLines => isOwn ? Say.Nothing() : Next(i - Mine - 1, Mine + 1, Held, Found(t, ClimbNumbers, false)),
            Up => Say.Get(Link(t), Held),
            22 => Say.IsRow(Up),
            23 => Say.When(22),
            24 => StateAt(t, Up),

            // Most children often have nothing to add. Then what the parent has is not looked at: that is far away, and as slow as the change that follows.
            25 => Say.Differ(bits, Zero),
            26 => Say.When(25),
            Seen => Say.See(cells, 24),
            28 => Say.Op(BinaryKind.Or, Seen, bits),
            29 => Say.Differ(28, Seen),
            30 => Say.When(29),
            31 => Say.Unite(cells, 24, bits),
            32 => Say.End(),
            33 => Say.End(),
            34 => ToComeAt(t, Up),
            // What is in one word is changed in one order for all. If the state has its own, what it has become is seen by the one that comes last.
            Left => Say.Gain(cells, 34, Say.Number(-2 * HasAny(t)), !IsPacked(t)),
            36 => IsPacked(t) ? OnlyState(t, Left) : Say.See(cells, 24),
            37 => ToCome(t, Left),
            38 => Say.AreSame(37, One),
            39 => Say.Set(At, Up),
            40 => Say.Set(Known, 36),
            41 => Say.Look(Turns),
            42 => Say.Add(41, One),
            43 => Say.Set(Turns, 42),
            44 => Say.Less(42, Say.Number(Tree.Longest)),
            45 => Say.And(38, 44),
            46 => Say.Set(Going, 45),
            47 => Say.End(),
            48 => Say.Not(22),
            49 => Say.When(48),
            50 => Say.Set(Going, 22),
            51 => Say.End(),
            52 => Say.End(),
            >= ClimbNumbers when isOwn => Say.Nothing(),
            >= ClimbNumbers and < ClimbNumbers + CodeLines => Find(t, i - ClimbNumbers, ClimbNumbers, Mine, false),
            >= ClimbCodes and < ClimbCodes + CodeLines => Find(t, i - ClimbCodes, ClimbCodes, Mine + NextLines, true),
            _ => Say.Nothing(),
        };
    }

    /// <summary>What a row gets after a climb that has solved all, or else after the rounds, which have run then.</summary>
    static SaidLine GiveRisen(Ref<TreeBody> t, int i)
    {
        // One number for both, so that what the row gets is worked out once.
        const int Number = 2, Rest = 9, Ends = Rest + 10 + NextLines, Numbers = 40;

        // It is that before the row, or after it if rows begin with what they add.
        var isOwn = BeginsWithOwn(t);
        return i switch
        {
            0 => Say.Rows(Tree.Counted(t.Tree.Number, Tree.FreeLeft)),
            1 => Say.AreSame(0, Zero),
            Number => Say.Vary(Zero),
            3 => Say.When(1),
            4 => StateAt(t, Here),
            5 => Say.Get(CellsOf(t), 4),
            6 => OnlyState(t, 5),
            7 => Say.Set(Number, Found(t, Numbers, false)),
            8 => Say.End(),
            >= Numbers and < Numbers + CodeLines => Find(t, i - Numbers, Numbers, 6, false),
            Rest => Say.Not(1),
            Rest + 1 => Say.When(Rest),
            < Rest + 2 + BeginLines => Begin(i - Rest - 2, Rest + 2),
            Rest + 4 => Say.Get(Put(t, Tree.Child), Here),
            Rest + 5 => Say.IsRow(Rest + 4),
            Rest + 6 => Say.GetOrNothing(Tree.Up(t.Tree.Number), Rest + 4),
            Rest + 7 => Say.If(Rest + 5, Rest + 6, Rest + 3),
            < Rest + 8 + NextLines => isOwn ? Next(i - Rest - 8, Rest + 8, Here, Rest + 7) : Say.Nothing(),
            Rest + 8 + NextLines => Say.Set(Number, isOwn ? Rest + 7 + NextLines : Rest + 7),
            Rest + 9 + NextLines => Say.End(),
            Ends => Say.Look(Number),
            Ends + 1 => Say.StateOf(Ends, Start),
            Ends + 2 => PutValue(t, 0, Ends + 1),
            Ends + 3 => isOwn ? Say.Nothing() : Say.ValueUnder(Result, Here, Ends + 1),
            Ends + 4 => PutValue(t, 1, isOwn ? Ends + 1 : Ends + 3),
            _ => Say.Nothing(),
        };
    }

    static SaidLine GiveUp(Ref<TreeBody> t, int i) => t.Tree.CanRise is not null && !IsCpu(t) ? GiveRisen(t, i) : i switch
    {
        < BeginLines => Begin(i, 0),
        2 => Say.Get(Put(t, Tree.Child), Here),
        3 => Say.IsRow(2),
        4 => Say.GetOrNothing(Tree.Up(t.Tree.Number), 2),
        5 => Say.If(3, 4, 1),
        6 => Say.StateOf(5, Start),
        7 => PutValue(t, 0, 6),
        8 => Say.ValueUnder(Result, Here, 6),
        9 => PutValue(t, 1, 8),
        _ => Say.Nothing(),
    };

    // Trees from the leaves up: who needs whom.

    static SaidLine HasParent(Ref<TreeBody> t, int i) => i switch { 0 => Say.Get(Link(t), Here), 1 => Say.IsRow(0), 2 => Say.Put(Made(t, t.Number, 1), 1, Here), _ => Say.Nothing() };

    /// <summary>The row before or after this one if it has the same parent. Rows are in the order of their parents.</summary>
    static SaidLine Other(Ref<TreeBody> t, int i, int at, int by)
    {
        var n = t.Tree.Number;
        return i switch
        {
            0 => Say.Add(Here, Say.Number(by)),
            1 => Say.IsRow(at),
            2 => Say.Rows(Tree.Kept(n, Tree.WithParent)),
            3 => Say.Less(at, at + 2),
            4 => Say.And(at + 1, at + 3),
            5 => Say.GetOrNothing(Tree.Taken(n, Tree.Sorted, 2), at),
            6 => Say.Get(Tree.Taken(n, Tree.Sorted, 2), Here),
            7 => Say.AreSame(at + 5, at + 6),
            8 => Say.And(at + 4, at + 7),
            _ => Say.GetOrNothing(Tree.Taken(n, Tree.Sorted, 1), at),
        };
    }

    static SaidLine Others(Ref<TreeBody> t, int i) => i switch
    {
        < 10 => Other(t, i, 0, -1),
        < 20 => Other(t, i - 10, 10, 1),
        20 => Say.If(8, 9, None),
        21 => Say.Put(Made(t, t.Number, 1), 20, Here),
        22 => Say.If(18, 19, 16),
        23 => Say.Put(Made(t, t.Number, 2), 22, Here),
        24 => Say.If(18, 19, None),
        25 => Say.Less(24, Zero),
        26 => Say.Put(Made(t, t.Number, 3), 25, Here),
        _ => Say.Nothing(),
    };

    // Climbs from the leaves.

    static SaidLine UpBegin(Ref<TreeBody> t, int i) => i switch
    {
        0 => Say.Get(Put(t, Tree.Sibling), Here),
        1 => Say.IsRow(0),
        2 => Say.If(1, One, Zero),
        3 => Say.Get(Put(t, Tree.Child), Here),
        4 => Say.IsRow(3),
        5 => Say.If(4, One, Zero),
        6 => Say.Add(2, 5),
        7 => Say.Put(Tree.Up(t.Tree.Number), None, Here),
        8 => Say.Put(Made(t, t.Number, 2), 6, Here),
        9 => Say.AreSame(6, Zero),
        10 => Say.Put(Made(t, t.Number, 3), 9, Here),
        _ => Say.Nothing(),
    };

    /// <summary>
    /// The state of a row that another thread may have solved. That may be seen a little later than that it did. If it takes too long, the row
    /// is left for later.
    /// </summary>
    static SaidLine Awaited(Ref<TreeBody> t, int i, int at, int column, int row, int start) => i switch
    {
        0 => Say.Get(Put(t, column), row),
        1 => Say.Await(Tree.Up(t.Tree.Number), at),
        2 => Say.IsRow(at),
        3 => Say.Less(at + 1, Zero),
        4 => Say.And(at + 2, at + 3),
        5 => Say.When(at + 4),
        6 => Say.Stop(),
        7 => Say.End(),
        _ => Say.If(at + 2, at + 1, start),
    };

    static SaidLine UpClimb(Ref<TreeBody> t, int i)
    {
        const int At = 2, Turns = 3, Row = 5, Began = 12, OfSibling = 13, OfChild = 22, Whole = 31, Rest = Whole + NodeLines;
        return i switch
        {
            0 => Say.GetFlag(Made(t, Tree.UpBegin, 3), Here),
            1 => Say.Require(0),
            At => Say.Vary(Here),
            Turns => Say.Vary(Zero),
            4 => Say.Loop(),
            Row => Say.Look(At),
            6 => Say.IsRow(Row),
            7 => Say.Look(Turns),
            8 => Say.Less(7, Say.Number(Turn)),
            9 => Say.And(6, 8),
            10 => Say.While(9),
            < OfSibling => Begin(i - 11, 11),
            < OfChild => Awaited(t, i - OfSibling, OfSibling, Tree.Sibling, Row, Began),
            < Whole => Awaited(t, i - OfChild, OfChild, Tree.Child, Row, Began),
            < Rest => Node(i - Whole, Whole, Row, OfChild - 1, Whole - 1),
            Rest => Say.Put(Tree.Up(t.Tree.Number), Rest - 1, Row),
            Rest + 1 => Say.Get(Put(t, Tree.Next), Row),
            Rest + 2 => Say.Set(At, Rest + 1),
            Rest + 3 => Say.IsRow(Rest + 1),
            Rest + 4 => Say.When(Rest + 3),
            Rest + 5 => Say.TakeOne(Made(t, Tree.UpBegin, 2), Rest + 1),
            Rest + 6 => Say.Differ(Rest + 5, One),
            Rest + 7 => Say.When(Rest + 6),
            Rest + 8 => Say.Set(At, None),
            Rest + 9 => Say.End(),
            Rest + 10 => Say.End(),
            Rest + 11 => Say.Add(7, One),
            Rest + 12 => Say.Set(Turns, Rest + 11),
            Rest + 13 => Say.End(),
            _ => Say.Nothing(),
        };
    }

    // What is left over: rows on ways, each of which needs one row that is still open, and the others.

    static SaidLine UpWays(Ref<TreeBody> t, int i)
    {
        const int OfSibling = OpenLines, OfChild = 2 * OpenLines + 1, Rest = 3 * OpenLines + 2;
        var known = Tree.Up(t.Tree.Number);
        return i switch
        {
            < OfSibling => IsOpen(i, 0, known, Here),
            OfSibling => Say.Get(Put(t, Tree.Sibling), Here),
            < OfChild => IsOpen(i - OfSibling - 1, OfSibling + 1, known, OfSibling),
            OfChild => Say.Get(Put(t, Tree.Child), Here),
            < Rest => IsOpen(i - OfChild - 1, OfChild + 1, known, OfChild),
            Rest => Say.Differ(OfChild - 1, Rest - 1),
            Rest + 1 => Say.IsSampled(Here),
            Rest + 2 => Say.Not(Rest + 1),
            Rest + 3 => Say.And(Rest, Rest + 2),
            Rest + 4 => Say.And(OfSibling - 1, Rest + 3),
            Rest + 5 => Say.Put(Made(t, t.Number, 1), Rest + 4, Here),
            Rest + 6 => Say.Not(Rest + 4),
            Rest + 7 => Say.And(OfSibling - 1, Rest + 6),
            Rest + 8 => Say.Put(Made(t, t.Number, 2), Rest + 7, Here),
            _ => Say.Nothing(),
        };
    }

    /// <summary>Goes along a way from a row on. The fifth line has the row that it is at, and after the last is what is done with that.</summary>
    static SaidLine Ways(Ref<TreeBody> t, int i, int at, int from) => i switch
    {
        0 => Say.Get(Put(t, Tree.Next), from),
        1 => Say.Vary(at),
        2 => Say.Vary(Zero),
        3 => Say.Loop(),
        4 => Say.Look(at + 1),
        5 => Say.IsRow(at + 4),
        6 => Say.Look(at + 2),
        7 => Say.Less(at + 6, Say.Number(Furthest)),
        8 => Say.GetOrNothing(Made(t, Tree.UpWays, 1), at + 4),
        9 => Say.Differ(at + 8, Zero),
        10 => Say.And(at + 7, at + 9),
        11 => Say.And(at + 5, at + 10),
        _ => Say.While(at + 11),
    };

    const int WaysLines = 13;

    static SaidLine OnWays(Ref<TreeBody> t, int i, int at, int ways) => i switch
    {
        0 => Say.Get(Put(t, Tree.Next), ways + 4), 1 => Say.Set(ways + 1, at), 2 => Say.Add(ways + 6, One), 3 => Say.Set(ways + 2, at + 2), _ => Say.End(),
    };

    const int OnWaysLines = 5;

    /// <summary>The state of a row on a way from that of the one row it needs that is still open: everything the row does is a map from it.</summary>
    static SaidLine Through(Ref<TreeBody> t, int i, int at, int row, int state, int start) => i switch
    {
        < 6 => Held(t, i, at, Tree.Sibling, row, state, start),
        < 12 => Held(t, i - 6, at + 6, Tree.Child, row, state, start),
        _ => Node(i - 12, at + 12, row, at + 5, at + 11),
    };

    const int ThroughLines = 12 + NodeLines;

    static SaidLine Held(Ref<TreeBody> t, int i, int at, int column, int row, int state, int start) => i switch
    {
        0 => Say.Get(Put(t, column), row),
        1 => Say.SeeOrNothing(Tree.Up(t.Tree.Number), at),
        2 => Say.IsRow(at + 1),
        3 => Say.If(at + 2, at + 1, state),
        4 => Say.IsRow(at),
        _ => Say.If(at + 4, at + 3, start),
    };

    // The last row of each way stands for all of it.
    static SaidLine UpMaps(Ref<TreeBody> t, int i)
    {
        const int Map = 1, Last = 2, Began = 4, Each = ThroughLines + 2, Own = 5;
        var states = t.States;
        var ways = Own + states;
        var visits = ways + WaysLines;
        var visited = visits + states * Each;
        var end = visited + 1 + OnWaysLines;
        if (i < Own) return i switch { 0 => Say.Get(Tree.Index(t.Tree.Number, Tree.UpPick), Here), Map => Say.Room(states), Last => Say.Vary(None), _ => Begin(i - 3, 3) };
        if (i < ways) return Say.Into(Map, Say.Number(i - Own), Say.Number(i - Own));
        if (i < visits) return Ways(t, i - ways, ways, 0);
        if (i < visited)
        {
            var state = (i - visits) / Each;
            var line = (i - visits) % Each;
            var at = i - line;
            return line == 0 ? Say.From(Map, Say.Number(state)) : line <= ThroughLines ? Through(t, line - 1, at + 1, ways + 4, at, Began) : Say.Into(Map, Say.Number(state), i - 1);
        }

        if (i == visited) return Say.Set(Last, ways + 4);
        if (i < end) return OnWays(t, i - visited - 1, visited + 1, ways);
        if (i == end) return Say.Look(Last);
        if (i == end + 1) return Say.Put(Made(t, t.Number, 1), end, Here);
        var entry = (i - end - 2) / 3;
        if (entry >= states) return Say.Nothing();
        return ((i - end - 2) % 3) switch { 0 => Say.From(Map, Say.Number(entry)), 1 => Say.Entry(Here, states, Say.Number(entry)), _ => Say.Put(Made(t, t.Number, 2), i - 2, i - 1) };
    }

    static SaidLine UpHasWay(Ref<TreeBody> t, int i) => i switch { 0 => Say.Get(Made(t, Tree.UpMaps, 1), Here), 1 => Say.IsRow(0), 2 => Say.Put(Made(t, t.Number, 1), 1, Here), _ => Say.Nothing() };

    /// <summary>One of the two that a row needs: its place among those that are left if it is open, and its state otherwise.</summary>
    static SaidLine Needed(Ref<TreeBody> t, int i, int at, int column, int row, int start, int part) => i switch
    {
        0 => Say.Get(Put(t, column), row),
        <= OpenLines => IsOpen(i - 1, at + 1, Tree.Up(t.Tree.Number), at),
        5 => Say.GetOrNothing(Put(t, Tree.UpPlaces), at),
        6 => Say.If(at + 4, at + 5, None),
        7 => Say.Put(Made(t, t.Number, part + 2), at + 6, Here),
        8 => Say.Not(at + 4),
        9 => Say.And(at + 1, at + 8),
        10 => Say.If(at + 9, at + 2, start),
        _ => Say.Put(Made(t, t.Number, part), at + 10, Here),
    };

    // Both together, numbered anew: the picked rows first. A row for a way is a map from the picked row it begins at.
    static SaidLine UpFew(Ref<TreeBody> t, int i)
    {
        const int Row = 8, OfSibling = 9, OfChild = 21, End = 33;
        var n = t.Tree.Number;
        return i switch
        {
            0 => Say.Rows(Tree.Kept(n, Tree.UpPick)),
            1 => Say.Subtract(Here, 0),
            2 => Say.IsRow(1),
            3 => Say.GetOrNothing(Tree.Index(n, Tree.UpWayPick), 1),
            4 => Say.If(2, 3, None),
            5 => Say.Put(Made(t, t.Number, 1), 4, Here),
            < Row => Begin(i - 6, 6),
            Row => Say.Get(Tree.AllIds(n), Here),
            < OfChild => Needed(t, i - OfSibling, OfSibling, Tree.Sibling, Row, 7, 2),
            < End => Needed(t, i - OfChild, OfChild, Tree.Child, Row, 7, 3),
            _ => Say.Nothing(),
        };
    }

    static SaidLine UpUpdate(Ref<TreeBody> t, int i) => i switch
    {
        0 => Say.Get(Tree.Known(t.Tree.Number, t.Number == Tree.UpUpdate ? Tree.UpRounds : Tree.UpSlow), Here),
        1 => t.Number == Tree.UpUpdate ? Say.Get(Tree.AllIds(t.Tree.Number), Here) : Say.Nothing(),
        2 => Say.Put(Tree.Up(t.Tree.Number), 0, t.Number == Tree.UpUpdate ? 1 : Here),
        _ => Say.Nothing(),
    };

    static SaidLine UpFill(Ref<TreeBody> t, int i)
    {
        const int Solved = 2, Began = 4, OfWays = 5, State = OfWays + WaysLines, Whole = State + 1, Rest = Whole + ThroughLines;
        return i switch
        {
            0 => Say.Get(Tree.Index(t.Tree.Number, Tree.UpPick), Here),
            1 => Say.See(Tree.Up(t.Tree.Number), 0),
            Solved => Say.Vary(1),
            < OfWays => Begin(i - 3, 3),
            < State => Ways(t, i - OfWays, OfWays, 0),
            State => Say.Look(Solved),
            < Rest => Through(t, i - Whole, Whole, OfWays + 4, State, Began),

            // A row that stands for its way is solved already, and to the same state.
            Rest => Say.Set(Solved, Rest - 1),
            Rest + 1 => Say.Put(Tree.Up(t.Tree.Number), Rest - 1, OfWays + 4),
            < Rest + 2 + OnWaysLines => OnWays(t, i - Rest - 2, Rest + 2, OfWays),
            _ => Say.Nothing(),
        };
    }

    // The same in rounds. A row that knows both others is finished, a row that knows one becomes a map from the other, and a map from a map
    // becomes one map. So both wide and deep trees shrink fast. In the first kind of rounds rows are picked ones and those that stand for ways,
    // and the latter are maps from the start.

    static bool AreFew(Ref<TreeBody> t) => Tree.RoundsOf(t.Number) == Tree.UpRounds;

    static Label Known(Ref<TreeBody> t) => Tree.Known(t.Tree.Number, Tree.RoundsOf(t.Number));

    static Label MapFrom(Ref<TreeBody> t) => Tree.From(t.Tree.Number, Tree.RoundsOf(t.Number));

    static Label Map(Ref<TreeBody> t) => Tree.Map(t.Tree.Number, Tree.RoundsOf(t.Number));

    static SaidLine Wait(Ref<TreeBody> t, int i) => i switch
    {
        0 => Say.Put(Known(t), None, Here), 1 => AreFew(t) ? Say.Get(Made(t, Tree.UpFew, 1), Here) : Say.Nothing(), 2 => Say.Put(MapFrom(t), AreFew(t) ? 1 : None, Here), _ => Say.Nothing(),
    };

    static SaidLine WaitMaps(Ref<TreeBody> t, int i)
    {
        const int Each = 5;
        var isFew = AreFew(t);
        if (i < 2) return !isFew ? Say.Nothing() : i == 0 ? Say.Get(Made(t, Tree.UpFew, 1), Here) : Say.IsRow(0);
        var state = (i - 2) / Each;
        var at = 2 + state * Each;
        if (state >= t.States) return Say.Nothing();
        return (i - at) switch
        {
            0 => isFew ? Say.Entry(0, t.States, Say.Number(state)) : Say.Nothing(),
            1 => isFew ? Say.GetOrNothing(Made(t, Tree.UpMaps, 2), at) : Say.Nothing(),
            2 => isFew ? Say.If(1, at + 1, Zero) : Say.Nothing(),
            3 => Say.Entry(Here, t.States, Say.Number(state)),
            _ => Say.Put(Map(t), isFew ? at + 2 : Zero, at + 3),
        };
    }

    // What a round knows of a row first: the row that its map is from, the one that the map of that one is from, and the states of the sibling
    // and of the child, or what stands for them if a row does not have one here.

    const int From = 0, IsMap = 1, FromKnown = 2, FromOf = 6, IsSibling = 11, OfSibling = 13, OfChild = 17, KnowsLines = 18;

    static SaidLine Knows(Ref<TreeBody> t, int i)
    {
        var isFew = AreFew(t);
        return i switch
        {
            From => Say.Get(MapFrom(t), Here),
            IsMap => Say.IsRow(From),
            FromKnown => Say.GetOrNothing(Known(t), From),
            3 => Say.Less(FromKnown, Zero),
            4 => Say.And(IsMap, 3),
            5 => Say.GetOrNothing(MapFrom(t), From),

            // A finished row is from none.
            FromOf => Say.If(4, 5, None),
            7 => isFew ? Say.Get(Made(t, Tree.UpFew, 2), Here) : Begin(0, 7),
            8 => isFew ? Say.Get(Made(t, Tree.UpFew, 3), Here) : Begin(1, 7),
            9 => Say.Get(isFew ? Made(t, Tree.UpFew, 4) : Put(t, Tree.Sibling), Here),
            10 => Say.GetOrNothing(Known(t), 9),
            IsSibling => Say.IsRow(9),
            12 => Say.Get(isFew ? Made(t, Tree.UpFew, 5) : Put(t, Tree.Child), Here),
            OfSibling => Say.If(IsSibling, 10, isFew ? 7 : 8),
            14 => Say.GetOrNothing(Known(t), 12),
            15 => Say.IsRow(12),
            16 => Say.Nothing(),
            _ => Say.If(15, 14, 8),
        };
    }

    static SaidLine WaitNextMaps(Ref<TreeBody> t, int i)
    {
        const int Row = KnowsLines, IsFromMap = Row + 1, HasSibling = Row + 2, HasChild = Row + 3, Entries = Row + 4, Each = NodeLines + 10;
        var isFew = AreFew(t);
        if (i < Entries)
            return i switch
            {
                Row => isFew ? Say.Get(Tree.AllIds(t.Tree.Number), Here) : Say.Nothing(),
                IsFromMap => Say.IsRow(FromOf),
                HasSibling => Say.IsRow(OfSibling),
                HasChild => Say.IsRow(OfChild),
                _ => Knows(t, i),
            };
        var state = (i - Entries) / Each;
        var at = Entries + state * Each;
        if (state >= t.States) return Say.Nothing();
        return (i - at) switch
        {
            0 => Say.If(HasSibling, OfSibling, Say.Number(state)),
            1 => Say.If(HasChild, OfChild, Say.Number(state)),
            < 2 + NodeLines => Node(i - at - 2, at + 2, isFew ? Row : Here, at, at + 1),
            7 => Say.Entry(From, t.States, Say.Number(state)),
            8 => Say.GetOrNothing(Map(t), at + 7),
            9 => Say.If(IsFromMap, at + 8, Say.Number(state)),
            10 => Say.Entry(Here, t.States, at + 9),
            11 => Say.GetOrNothing(Map(t), at + 10),
            12 => Say.If(IsMap, at + 11, at + 6),
            13 => Say.Entry(Here, t.States, Say.Number(state)),
            _ => Say.Put(Made(t, t.Number, 1), at + 12, at + 13),
        };
    }

    static SaidLine WaitNext(Ref<TreeBody> t, int i)
    {
        const int Own = KnowsLines, At = Own + 1;
        return i < Own ? Knows(t, i) : (i - Own) switch
        {
            0 => Say.Get(Known(t), Here),
            1 => Say.IsRow(Own),

            // With both, every state the map is asked for gives the same.
            2 => Say.IsRow(OfSibling),
            3 => Say.IsRow(OfChild),
            4 => Say.And(Own + 2, Own + 3),
            5 => Say.Entry(Here, t.States, Zero),
            6 => Say.Get(Made(t, t.Number - 1, 1), Own + 5),
            7 => Say.If(Own + 4, Own + 6, None),
            8 => Say.IsRow(FromKnown),
            9 => Say.Entry(Here, t.States, FromKnown),
            10 => Say.GetOrNothing(Map(t), Own + 9),
            11 => Say.If(Own + 8, Own + 10, None),
            12 => Say.If(IsMap, Own + 11, Own + 7),
            13 => Say.If(At, Own, Own + 12),
            14 => Say.Put(Made(t, t.Number, 1), Own + 13, Here),
            15 => Say.If(Own + 3, None, 12),
            16 => Say.If(Own + 3, 9, None),
            17 => Say.If(Own + 2, Own + 15, Own + 16),
            18 => Say.IsRow(FromOf),
            19 => Say.If(Own + 18, FromOf, From),
            20 => Say.If(IsMap, Own + 19, Own + 17),
            21 => Say.Put(Made(t, t.Number, 2), Own + 20, Here),
            _ => Say.Nothing(),
        };
    }

    // Rows that chains go through.

    static SaidLine Marks(Ref<TreeBody> t, int i) => i switch { 0 => Say.Get(Made(t, Tree.Second, 1), Here), 1 => Say.Put(Made(t, Tree.Marks, 1), 0, Here), _ => Say.Nothing() };

    /// <summary>Marks the rows above one, up to the next that is picked, or that is marked.</summary>
    static SaidLine MarkAbove(Ref<TreeBody> t, int i, int at, int condition, int row, bool stopsAtMarks)
    {
        var marks = Made(t, Tree.Marks, 1);
        var flags = Made(t, Tree.PickFlags, 1);
        return i switch
        {
            0 => Say.Require(condition),
            1 => Say.Get(Link(t), row),
            2 => Say.Vary(at + 1),
            3 => Say.Vary(Zero),
            4 => Say.Loop(),
            5 => Say.Look(at + 2),
            6 => Say.IsRow(at + 5),
            7 => Say.Look(at + 3),
            8 => Say.Less(at + 7, Say.Number(Furthest)),
            9 => Say.SeeOrNothing(stopsAtMarks ? marks : flags, at + 5),
            10 => Say.AreSame(at + 9, Zero),
            11 => Say.And(at + 8, at + 10),
            12 => Say.And(at + 6, at + 11),
            13 => Say.While(at + 12),
            14 => Say.Put(marks, One, at + 5),
            15 => stopsAtMarks ? Say.GetFlag(flags, at + 5) : Say.Nothing(),
            16 => stopsAtMarks ? Say.When(at + 15) : Say.Nothing(),
            17 => stopsAtMarks ? Say.Set(at + 3, Say.Number(Furthest)) : Say.Nothing(),
            18 => stopsAtMarks ? Say.End() : Say.Nothing(),
            19 => Say.Get(Link(t), at + 5),
            20 => Say.Set(at + 2, at + 19),
            21 => Say.Look(at + 3),
            22 => Say.Add(at + 21, One),
            23 => Say.Set(at + 3, at + 22),
            24 => Say.End(),
            _ => Say.Nothing(),
        };
    }

    static SaidLine MarkFew(Ref<TreeBody> t, int i) => i switch
    {
        0 => Say.Get(Ids(t), Here),
        1 => Say.Get(Made(t, Tree.Marks, 1), 0),
        2 => Say.Put(Made(t, t.Number, 1), 1, Here),
        3 => Say.Get(Made(t, Tree.Climb, 1), Here),
        4 => Say.Put(Made(t, t.Number, 2), 3, Here),
        _ => Say.Nothing(),
    };

    static SaidLine MarkJump(Ref<TreeBody> t, int i) => i switch
    {
        0 => Say.SeeFlag(Made(t, Tree.MarkFew, 1), Here),
        1 => Say.Get(Made(t, Tree.MarkFew, 2), Here),
        2 => Say.IsRow(1),
        3 => Say.And(0, 2),
        4 => Say.Require(3),
        5 => Say.Put(Made(t, Tree.MarkFew, 1), One, 1),
        _ => Say.Nothing(),
    };

    static SaidLine MarkPicked(Ref<TreeBody> t, int i) => i switch
    {
        0 => Say.GetFlag(Made(t, Tree.MarkFew, 1), Here), 1 => Say.Require(0), 2 => Say.Get(Ids(t), Here), 3 => Say.Put(Made(t, Tree.Marks, 1), One, 2), _ => Say.Nothing(),
    };

    static SaidLine MarkClimb(Ref<TreeBody> t, int i) => i == 0 ? Say.GetFlag(Made(t, Tree.Second, 1), Here) : MarkAbove(t, i - 1, 1, 0, Here, true);

    static SaidLine MarkWays(Ref<TreeBody> t, int i) => i switch { 0 => Say.GetFlag(Made(t, Tree.MarkFew, 1), Here), 1 => Say.Get(Ids(t), Here), _ => MarkAbove(t, i - 2, 2, 0, 1, false) };

    static SaidLine MarkSlow(Ref<TreeBody> t, int i) => i < UnmarkedLines ? IsUnmarked(t, i) : MarkAbove(t, i - UnmarkedLines, UnmarkedLines, UnmarkedLines - 1, Here, true);

    // Along ranges, where each row follows the one before it.

    static SaidLine Ranges(Ref<TreeBody> t, int i)
    {
        var first = Made(t, Tree.Ranges, 1);
        var count = Made(t, Tree.Ranges, 2);
        if (t.Tree.GoesOverRange) return i switch { 0 => Say.Value(1), 1 => Say.PutAll(first, 0, Here), _ => Say.Nothing() };
        var table = t.Tree.RowIs is { } row && row.Type is { } type && type.Declared is { } declared ? declared.Number : 0;
        return i switch { 0 => Say.Put(first, Zero, Here), 1 => Say.Rows(new Label(Parameter.TableRows, table, 0)), 2 => Say.Put(count, 1, Here), _ => Say.Nothing() };
    }

    static SaidLine Before(Ref<TreeBody> t, int i) => i switch
    {
        0 => Say.Subtract(Here, One),
        1 => Say.IsRow(0),
        2 => Say.GetOrNothing(Tree.OwnerOf(t.Tree.Number), 0),
        3 => Say.Get(Tree.OwnerOf(t.Tree.Number), Here),
        4 => Say.AreSame(2, 3),
        5 => Say.And(1, 4),
        6 => Say.If(5, 0, None),
        7 => Say.Put(Link(t), 6, Here),
        _ => Say.Nothing(),
    };

    static SaidLine GiveAlong(Ref<TreeBody> t, int i) => i switch
    {
        < BeginLines => Begin(i, 0),
        2 => Say.Get(Link(t), Here),
        3 => Say.IsRow(2),
        4 => Say.Entry(2, t.States, 1),
        5 => Say.GetOrNothing(Made(t, Tree.DownMaps, 1), 4),
        6 => Say.If(3, 5, 1),
        7 => Say.StateOf(6, Start),
        8 => PutValue(t, 0, 7),
        9 => Say.Entry(Here, t.States, 1),
        10 => Say.Get(Made(t, Tree.DownMaps, 1), 9),
        11 => Say.StateOf(10, Start),
        12 => PutValue(t, 1, 11),
        _ => Say.Nothing(),
    };

    static SaidLine Sequence(Ref<TreeBody> t, int i) => Tree.Role(t.Number) switch
    {
        Tree.Ranges => Ranges(t, i),
        Tree.Link => Before(t, i),
        Tree.DownMaps => Maps(t, i),
        Tree.Follow => Follow(t, i),
        Tree.FollowNext => FollowNext(t, i, Made(t, Tree.RoundsOf(t.Number), 1)),
        Tree.FollowJoin => FollowJoin(t, i),
        Tree.Give => GiveAlong(t, i),
        _ => Counts(t.Number) ? Count(t, i) : Say.Nothing(),
    };

    /// <summary>The role of what a row links to, and what a visit or groups of rows ask besides.</summary>
    static int LinkOf(NodeKind kind) => kind == NodeKind.Visit ? 2 : 1;

    static int SecondOf(NodeKind kind) => kind == NodeKind.Visit ? 1 : 2;

    static SaidLine Stores(Ref<TreeBody> t, int i, int part) => i switch { 0 => Say.Value(part), 1 => Say.PutAll(Made(t, t.Number, 1), 0, Here), _ => Say.Nothing() };

    static bool Counts(int number) =>
        Tree.Role(number) is Tree.EndsOpen or Tree.InLoop or Tree.DownOpen or Tree.DownLoop or Tree.UpOpen or Tree.UpLeft or Tree.MarkOpen or Tree.MarkSlowOpen or Tree.FollowOpen or Tree.WaitOpen;

    /// <summary>Which variable the first and the second value is for that something of a step, or what children are together, is computed under.</summary>
    public static int SupposedIn(int part, int number) => (part == Result ? StepRow : 3) + number;

    /// <summary>Whether a part of a tree is a variable for the rows of its table.</summary>
    public static bool IsRow(NodeKind kind, int role) => role == StepRow || kind switch
    {
        NodeKind.SolveDown => role is 0 or 4, NodeKind.SolveUp => role is 0 or 7, NodeKind.Follow => role is 0 or 2, NodeKind.Visit => role is 0 or 3, NodeKind.SolveSequence => role == 4, _ => role == 0,
    };

    /// <summary>The line that has the row which a body is about.</summary>
    public static int RowOf(Ref<TreeBody> t) => Tree.RoundsOf(t.Number) == Tree.UpRounds && Tree.Role(t.Number) == Tree.WaitNextMaps ? KnowsLines : Here;

    /// <summary>A line of a body.</summary>
    public static SaidLine Of(Ref<TreeBody> t, int i) =>
        t.Number == Tree.Once ? Along(t, i)
        : t.Tree.Kind == NodeKind.SolveSequence ? Sequence(t, i)
        : Counts(t.Number) ? Count(t, i)
        : t.Number >= Tree.Marks && t.Number < Tree.Give ? Marking(t, i)
        : t.Tree.Kind == NodeKind.SolveUp && t.Number is >= Tree.FreeDeep and <= Tree.FreeLeft ? Climbed(t, i)
        : t.Tree.Kind == NodeKind.SolveDown && t.Number is >= Tree.FreeDeep and <= Tree.FreeLeft ? Fallen(t, i)
        : t.Tree.Kind == NodeKind.SolveUp && t.Number >= Tree.HasParent ? Upwards(t, i)
        : Tree.Role(t.Number) switch
        {
            Tree.Link => Stores(t, i, LinkOf(t.Tree.Kind)),
            Tree.Second => Stores(t, i, SecondOf(t.Tree.Kind)),
            Tree.PickFlags => PickFlags(t, i),
            Tree.Climb => Climb(t, i),
            Tree.Far or Tree.EndsSlow => First(t, i),
            Tree.FarFound => FarFound(t, i),
            Tree.FarWays => FarWays(t, i),
            Tree.Ends => Ends(t, i),
            Tree.EndsUpdate => EndsUpdate(t, i),
            Tree.Follow => Follow(t, i),
            Tree.FollowNext => FollowNext(t, i, Made(t, Tree.RoundsOf(t.Number), 1)),
            Tree.FollowJoin => FollowJoin(t, i),
            Tree.DownSome => DownSome(t, i),
            Tree.DownWays => DownWays(t, i),
            Tree.DownRows => DownRows(t, i, 0, Tree.Down(t.Tree.Number)),
            Tree.DownMaps => Maps(t, i),
            Tree.DownUpdate => DownUpdate(t, i),
            Tree.Give => t.Tree.Kind == NodeKind.Follow ? GiveEnds(t, i) : GiveDown(t, i),
            _ => Say.Nothing(),
        };

    static SaidLine Marking(Ref<TreeBody> t, int i) => t.Number switch
    {
        Tree.Marks => Marks(t, i),
        Tree.MarkClimb => MarkClimb(t, i),
        Tree.MarkFew => MarkFew(t, i),
        Tree.MarkJump => MarkJump(t, i),
        Tree.MarkNext => FollowNext(t, i, Made(t, Tree.MarkFew, 2)),
        Tree.MarkPicked => MarkPicked(t, i),
        Tree.MarkWays => MarkWays(t, i),
        _ => MarkSlow(t, i),
    };

    static SaidLine Upwards(Ref<TreeBody> t, int i) => Tree.Role(t.Number) switch
    {
        Tree.HasParent => HasParent(t, i),
        Tree.Others => Others(t, i),
        Tree.UpBegin => UpBegin(t, i),
        Tree.UpClimb => UpClimb(t, i),
        Tree.UpWays => UpWays(t, i),
        Tree.UpMaps => UpMaps(t, i),
        Tree.UpHasWay => UpHasWay(t, i),
        Tree.UpFew => UpFew(t, i),
        Tree.UpUpdate or Tree.UpSlowUpdate => UpUpdate(t, i),
        Tree.UpFill => UpFill(t, i),
        Tree.Wait => Wait(t, i),
        Tree.WaitMaps => WaitMaps(t, i),
        Tree.WaitNextMaps => WaitNextMaps(t, i),
        Tree.WaitNext => WaitNext(t, i),
        Tree.Give => GiveUp(t, i),
        _ => Say.Nothing(),
    };

    /// <summary>How many lines a body may have.</summary>
    public static int LengthOf(int number, int states) =>
        Tree.Role(number) switch
        {
            Tree.DownMaps => states * (NextLines + 2),
            Tree.Climb => 29 + states * (2 * NextLines + 6),
            Tree.FollowJoin => 11 + 7 * states,
            Tree.UpMaps => 27 + states * (ThroughLines + 6),
            Tree.WaitMaps => 2 + 5 * states,
            Tree.WaitNextMaps => KnowsLines + 4 + states * (NodeLines + 10),
            Tree.Once => Parts * PartLines,
            Tree.FreeClimb or Tree.DownRows or Tree.DownWays => FilledLines,
            _ => 80,
        };

    // The CPU's commands that go along each chain once. Their kernels have parts: what a chain begins with, what a row does with that, and for
    // children what each does with those before it. What a part is given has numbers of its own.

    public const int Parts = 3, PartLines = 16;

    static SaidLine Along(Ref<TreeBody> t, int i)
    {
        var part = i / PartLines;
        var line = i % PartLines;
        var at = part * PartLines;
        if (t.Tree.Kind == NodeKind.Follow) return part == 0 ? (line < 2 ? Say.Give(None) : Say.Nothing()) : part == 1 ? FollowOn(t, line, at) : Say.Nothing();
        if (part == 0) return line switch { 0 => Say.Value(Start), 1 => Say.GiveAll(0), _ => Say.Nothing() };
        if (t.Tree.Kind == NodeKind.SolveDown) return part == 1 ? DownOn(t, line, at) : Say.Nothing();
        if (t.Tree.IsFree is not null) return part == 1 ? RiseOn(t, line, at) : Say.Nothing();
        return part == 1 ? (line switch { 0 => Say.ValueUnder(Combined, Say.Given, Say.Given + 1), 1 => Say.GiveAll(at), _ => Say.Nothing() }) : UpOn(t, line, at);
    }

    static SaidLine FollowOn(Ref<TreeBody> t, int i, int at) => i switch
    {
        0 => Say.Less(Say.Given, Zero),
        1 => Say.If(at, Here, Say.Given),
        2 => Say.Add(Say.Given + 1, One),
        3 => Say.Put(Value(t, 0), at + 1, Here),
        4 => Say.Put(Value(t, 1), at + 2, Here),
        5 => Say.Give(at + 1),
        6 => Say.Give(at + 2),
        _ => Say.Nothing(),
    };

    static SaidLine DownOn(Ref<TreeBody> t, int i, int at) => i switch
    {
        0 => PutValue(t, 0, Say.Given), 1 => Say.ValueUnder(Result, Here, Say.Given), 2 => PutValue(t, 1, at + 1), 3 => Say.GiveAll(at + 1), _ => Say.Nothing(),
    };

    static SaidLine RiseOn(Ref<TreeBody> t, int i, int at) => i switch
    {
        0 => Say.StateOf(Say.Given, Start), 1 => PutValue(t, 0, at), 2 => Say.ValueUnder(Result, Here, at), 3 => PutValue(t, 1, at + 2), 4 => Say.NumberOf(at + 2), 5 => Say.Give(at + 4), _ => Say.Nothing(),
    };

    static SaidLine UpOn(Ref<TreeBody> t, int i, int at) => i switch { 0 => PutValue(t, 0, Say.Given), 1 => Say.ValueUnder(Result, Here, Say.Given), 2 => PutValue(t, 1, at + 1), _ => Say.Nothing() };
}

/// <summary>Finds what the bodies of trees are about.</summary>
[Stage(Reads = [
    typeof(Partition), typeof(Node), typeof(Inside), typeof(Owner), typeof(Together), typeof(Typed), typeof(Field), typeof(Declared), typeof(Name), typeof(TreeCommand), typeof(TreeAt), typeof(StatesOf)])]
public static class TreeReading
{
    [Rule] static Facts<TreeBody> Bodies(Table<TreeCommand> all) => from one in all where Climbing.HasKernel(one.Do) select new TreeBody(one.Tree.In, one.Tree.Tree, one.Number, one.Tree.Tree.StatesOf ?? 0);

    [Rule] static Facts<TreePart> Own(Table<Inside> parts) => from part in parts.Rows where Climbing.IsSolved(part.Of.Kind) select new TreePart(part.Of, part.Role, part.Part);

    [Rule]
    static Facts<TreePart> OfSteps(Table<Inside> parts, Table<Inside> steps) =>
        from step in steps.Rows
        where Climbing.IsSolved(step.Of.Kind) && step.Part.Kind == NodeKind.Transition
        join part in parts.Rows on step.Part equals part.Of
        select new TreePart(step.Of, TreeLines.InStep + part.Role, part.Part);

    [Rule] static Facts<GoesOverRange> Ranges(Table<Inside> parts) => from part in parts.Rows where part.Of.Kind == NodeKind.SolveSequence && part.Role == 1 select new GoesOverRange(part.Of);
}

/// <summary>A line of the body of a tree.</summary>
[Fact(Combine.Any)] public readonly partial record struct TreeLine(Ref<TreeBody> Of, int Number, SaidLine Is);

/// <summary>Writes the lines.</summary>
[Stage(Reads = [
    typeof(Partition), typeof(Node), typeof(Inside), typeof(Owner), typeof(Together), typeof(Typed), typeof(Field), typeof(Declared), typeof(Name), typeof(Slot), typeof(TreeBody), typeof(GoesOverRange), typeof(NeedsValue),
    typeof(RowIs), typeof(IsFree), typeof(CanRise), typeof(CodeBits), typeof(HasOwnFirst), typeof(StateCodes)])]
public static class TreeWriting
{
    /// <summary>How many slots there are.</summary>
    const int Slots = 256;

    [Rule]
    static Facts<TreeLine> Lines(Table<TreeBody> bodies) =>
        from body in bodies.Rows
        let length = TreeLines.LengthOf(body.Number, body.States)
        from high in body.In.Slots.Part(0, length / Slots + 1).Rows
        from low in body.In.Slots.Rows
        let number = high.Number * Slots + low.Number
        where number < length
        let line = TreeLines.Of(body, number)
        where Say.IsThere(line)
        select new TreeLine(body, number, line);
}

/// <summary>Says what the lines are in the words that all bodies are told in.</summary>
[Stage(Reads = [
    typeof(Partition), typeof(Node), typeof(Inside), typeof(Owner), typeof(Together), typeof(Typed), typeof(Field), typeof(Declared), typeof(Name), typeof(Slot), typeof(TreeBody), typeof(TreeLine), typeof(TreePart),
    typeof(Keeps), typeof(PassesOn)])]
public static class TreeTelling
{
    // The rows that a sequence is at: that of the table, and the one that its range is of.
    const int Member = 1 << 17, OwnerRow = Member + 1;

    static Label BodyOf(Ref<TreeBody> body) => new(Parameter.ApplyKernel, Times.Of(body.Tree.Number, body.Number), 0);

    static Mark MarkOf(Ref<TreeBody> body, int line, int own) => Say.MarkOf(body.Tree.Number, line, own);

    static Label Nowhere() => new(Parameter.RowNumber, 0, 0);

    static Moment When(Ref<TreeBody> body, int line) => new(body.Number == Tree.Once ? line / TreeLines.PartLines : 0, 1, line);

    [Rule]
    static Facts<Reckoning> Plain(Table<TreeLine> lines) =>
        from line in lines.Rows
        where line.Is.Word >= 0 && line.Is.Part < 0
        select new Reckoning(
            line.Of.In, BodyOf(line.Of), MarkOf(line.Of, line.Number, 0), (Reckoned)line.Is.Word, line.Is.Number, line.Is.At, Nowhere(), null,
            MarkOf(line.Of, line.Is.A, 0), MarkOf(line.Of, line.Is.B, 0), MarkOf(line.Of, line.Is.C, 0));

    [Rule]
    static Facts<Reckoning> OfPlan(Table<TreeLine> lines, Table<TreePart> parts) =>
        from line in lines.Rows
        where line.Is.Word >= 0 && line.Is.Part >= 0
        join part in parts.Rows on new { line.Of.Tree, Role = line.Is.Part } equals new { part.Tree, part.Role }
        select new Reckoning(
            line.Of.In, BodyOf(line.Of), MarkOf(line.Of, line.Number, 0), (Reckoned)line.Is.Word, line.Is.Number, line.Is.At, Nowhere(), part.Is,
            MarkOf(line.Of, line.Is.A, 0), MarkOf(line.Of, line.Is.B, 0), MarkOf(line.Of, line.Is.C, 0));

    [Rule]
    static Facts<Happens> Effects(Table<TreeLine> lines) =>
        from line in lines.Rows
        where line.Is.Word < 0
        select new Happens(
            line.Of.In, BodyOf(line.Of), When(line.Of, line.Number), line.Is.Do, line.Is.Number, line.Is.At,
            MarkOf(line.Of, line.Is.A, line.Number), MarkOf(line.Of, line.Is.B, line.Number), MarkOf(line.Of, line.Is.C, line.Number), null, null, Nowhere());

    // What variables are in an expression: the row and the state that a step is for, or what children before one have and what it has.
    [Rule]
    static Facts<Supposed> Supposes(Table<TreeLine> lines, Table<TreePart> parts) =>
        from line in lines.Rows
        where line.Is.Word == (int)Reckoned.Under && line.Is.Number == 1
        from slot in line.Of.In.Slots.Part(0, 2).Rows
        let value = slot.Number == 0 ? line.Is.A : line.Is.B
        where value != Say.Here
        join part in parts.Rows on new { line.Of.Tree, Role = TreeLines.SupposedIn(line.Is.Part, slot.Number) } equals new { part.Tree, part.Role }
        select new Supposed(line.Of.In, BodyOf(line.Of), MarkOf(line.Of, line.Number, 0), part.Is, MarkOf(line.Of, value, 0));

    // The rows that expressions are about.

    [Rule]
    static Facts<Binding> Rows(Table<TreeBody> bodies, Table<TreePart> parts) =>
        from body in bodies.Rows
        join part in parts.Rows on body.Tree equals part.Tree
        where TreeLines.IsRow(body.Tree.Kind, part.Role)
        from slot in body.In.Slots.Part(0, body.Number == Tree.Once ? TreeLines.Parts : 1).Rows
        select new Binding(body.In, BodyOf(body), new Moment(slot.Number, 0, 0), part.Is, BoundAs.Row, null, MarkOf(body, body.Tree.Kind == NodeKind.SolveSequence ? Member : TreeLines.RowOf(body), 0), new Label(Parameter.RowNumber, 0, 0));

    [Rule]
    static Facts<Reckoning> RowsAlong(Table<TreeBody> bodies) =>
        from body in bodies.Rows
        where body.Tree.Kind == NodeKind.SolveSequence
        from slot in body.In.Slots.Part(0, 2).Rows
        let n = body.Tree.Number
        select new Reckoning(
            body.In, BodyOf(body), MarkOf(body, Member + slot.Number, 0), Reckoned.Column, 0, slot.Number == 0 ? Tree.MemberOf(n) : Tree.OwnerOf(n), Nowhere(), null, Marks.Kernel(), Marks.Kernel(), Marks.Kernel());

    // What is known of the row that a range is of is looked up there.

    static Mark InputOf(Ref<TreeBody> body) => body.Number == Tree.Ranges ? Marks.Kernel() : MarkOf(body, OwnerRow, 0);

    [Rule]
    static Facts<Binding> InputRows(Table<TreeBody> bodies) =>
        from body in bodies.Rows
        where body.Tree.Kind == NodeKind.SolveSequence
        from input in body.Tree.First
        where input.Kind == NodeKind.Scan
        from row in input.First
        select new Binding(body.In, BodyOf(body), new Moment(0, 0, 0), row, BoundAs.Row, null, InputOf(body), new Label(Parameter.RowNumber, 0, 0));

    [Rule]
    static Facts<Binding> Inputs(Table<TreeBody> bodies, Table<Keeps> kept) =>
        from body in bodies.Rows
        where body.Tree.Kind == NodeKind.SolveSequence
        from input in body.Tree.First
        where input.Kind != NodeKind.Scan
        join variable in kept.Rows on input equals variable.Relation
        select new Binding(body.In, BodyOf(body), new Moment(0, 0, 0), variable.Variable, BoundAs.Kept, input, InputOf(body), new Label(Parameter.RowNumber, 0, 0));

    [Rule]
    static Facts<Happens> HandsOn(Table<TreeBody> bodies, Table<PassesOn> variables) =>
        from body in bodies.Rows
        where body.Number == Tree.HandedOn
        join given in variables.Rows on body.Tree equals given.Sequence
        select new Happens(
            body.In, BodyOf(body), new Moment(0, 1, given.Variable.Operator), Happening.PutVariable, 0, Tree.Column(body.Tree.Number, Tree.HandedOn, Labels.PartOf(given.Variable.Operator, 0)),
            Marks.Kernel(), Marks.Kernel(), Marks.Kernel(), given.Variable, null, Nowhere());
}
