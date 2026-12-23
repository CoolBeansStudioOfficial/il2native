using Canopy.Compiler.Plan;
using CommandKind = Canopy.Compiler.Rules.CommandKind;
using Rounds = Canopy.Parallel.Rounds;

namespace Canopy.Compiler.Division;

/// <summary>
/// Trees that several threads divide even if they are one long chain. Graphics cards always do it this way. The CPU
/// back end does so from the roots down if a tree has a chain too long for one core. From the leaves up that has twice the
/// steps and is no faster on 24 cores than one core that goes along the chain. One row of 32 is picked as if at random. Each picked row climbs to the next picked one, and
/// what happens on the way becomes one step. These few rows are solved by doubling, where each round looks at all of them.
/// Then each picked row climbs once more and gives the rows on its way what they need, and what is still open climbs to
/// the first row that is solved. A climb takes 32 steps on average whatever the tree looks like, and a row is on the way of
/// as many picked rows as there are among those below it, up to the next. So the work grows with the number of rows and no
/// faster: 32 is more than the logarithm of any row count, which is what doubling costs for each row.
/// (After Hellman and JáJá's list ranking, which does the same on lists.)
/// </summary>
sealed partial class Divider
{
    /// <summary>
    /// How far a row climbs before it gives up. For a climb to be longer by chance is less likely than a fault of the
    /// machine. If one is, or if links form a loop, every row is solved by doubling instead.
    /// </summary>
    const int Furthest = 4096;

    /// <summary>How many rows of its way a thread remembers. A longer way is done in parts.</summary>
    const int Remembered = 64;

    /// <summary>The picked rows, which include every root.</summary>
    /// <param name="Flags">Whether each row is one of them.</param>
    /// <param name="Ids">Their numbers.</param>
    /// <param name="Places">Where each row is among them, or -1.</param>
    /// <param name="Link">The place of the next one above, or the row's own if it gave up.</param>
    /// <param name="Steps">How many rows are in between.</param>
    sealed record Picked(int Flags, int Rows, int Ids, int Places, int Link, int Steps);

    /// <summary>Picks rows, and lets each climb to the next.</summary>
    /// <param name="entries">How many entries of what it gathers a row has.</param>
    /// <param name="begin">What a row gathers of itself. With the second argument, also of another one further up.</param>
    (Picked Rows, int Gathered) Pick(int rows, int link, int entries, Action<KernelWriter, Leaf> begin, Action<KernelWriter, Leaf> extend, Func<KernelWriter, int, Leaf> gathered)
    {
        var plain = new Frame(rows, NoVariables);
        var flags = Column();
        Apply(plain, [flags], w => w.Store(flags, w.Op(BinaryKind.Or, w.Op(BinaryKind.Less, w.Column(link), w.Int(0)), w.IsSampled(w.Here))));
        var (count, ids) = Keep(flags, rows);
        var places = Column();
        Command(CommandKind.Scatter, ids, RowNumber, count, rows, places, -1);
        var (next, steps, all) = (Column(), Column(), entries > 0 ? Column() : RowNumber);
        Apply(new(count, NoVariables), entries > 0 ? [next, steps, all] : [next, steps], w =>
        {
            var row = w.Column(ids);
            var to = w.Declare(w.ColumnAt(link, row));
            var taken = w.Declare(w.Int(0));
            begin(w, row);
            w.Repeat(() => w.Op(BinaryKind.And, IsRow(w, to), w.Op(BinaryKind.And, w.Op(BinaryKind.Less, taken, w.Int(Furthest)), w.Op(BinaryKind.Equal, w.ColumnAtOrNothing(flags, to), w.Int(0)))), () =>
            {
                extend(w, w.Keep(to));
                w.Assign(taken, w.Op(BinaryKind.Add, taken, w.Int(1)));
                w.Assign(to, w.ColumnAt(link, w.Keep(to)));
            });
            w.StoreAt([next], [w.If(IsRow(w, to), w.If(w.Op(BinaryKind.Less, taken, w.Int(Furthest)), w.ColumnAtOrNothing(places, to), w.Current), w.Int(-1))], w.Current);
            w.StoreAt([steps], [taken], w.Current);
            for (var i = 0; i < entries; i++) w.Store(all, gathered(w, i), entries, i);
        }, Math.Max(entries, 1));
        return (new(flags, count, ids, places, next, steps), all);
    }

    /// <summary>
    /// Goes along a way of so many links that begins at a row, from its upper end down, and stops above that row.
    /// </summary>
    /// <param name="visit">Gets a row, and how many steps it is below the upper end.</param>
    static void Along(KernelWriter w, int link, Leaf row, Leaf length, Action<Leaf, Leaf> visit)
    {
        var path = w.NewArray(Remembered);
        var left = w.Declare(length);
        w.Repeat(() => w.Op(BinaryKind.Greater, left, w.Int(0)), () =>
        {
            // The rows are counted from the lower end. This turn has those from after the first up to the last.
            var last = w.Keep(left);
            var first = w.Op(BinaryKind.Max, w.Op(BinaryKind.Subtract, last, w.Int(Remembered)), w.Int(0));
            var (at, number) = (w.Declare(row), w.Declare(w.Int(0)));
            w.Repeat(() => w.Op(BinaryKind.Less, number, last), () =>
            {
                w.Assign(at, w.ColumnAt(link, w.Keep(at)));
                var place = w.Op(BinaryKind.Subtract, number, first);
                w.When(IsRow(w, place), () => w.StoreArray(path, place, at));
                w.Assign(number, w.Op(BinaryKind.Add, number, w.Int(1)));
            });
            var below = w.Declare(w.Op(BinaryKind.Subtract, w.Op(BinaryKind.Subtract, last, first), w.Int(1)));
            w.Repeat(() => IsRow(w, below), () =>
            {
                visit(w.LoadArray(path, w.Keep(below)), w.Op(BinaryKind.Subtract, length, w.Op(BinaryKind.Add, w.Op(BinaryKind.Add, first, below), w.Int(1))));
                w.Assign(below, w.Op(BinaryKind.Subtract, below, w.Int(1)));
            });
            w.Assign(left, first);
        });
    }

    /// <summary>How many rows there are if some number is not zero, and otherwise none.</summary>
    int RowsIf(int rows, int condition)
    {
        var result = Count();
        Command(CommandKind.Either, rows, condition, result);
        return result;
    }

    Frame DivideInParts(SolveDown down, HashSet<int> needed)
    {
        var rows = Table(down.Table, down.ParentRow, down.Step.Row, down.Row);
        var link = Links(rows, down.Parent);
        var states = new States(layouts, down.Start.Type);
        var known = SolveInParts(down, rows, link, states);
        Give(rows, needed, states, down.Before, down.After, w => Around(w, down, link, known, states));
        return rows;
    }

    static (Leaf Before, Leaf After) Around(KernelWriter w, SolveDown down, int link, int known, States states)
    {
        var above = w.Column(link);
        return (w.If(IsRow(w, above), w.ColumnAtOrNothing(known, above), states.NumberOf(w, w.Evaluate(down.Start))), w.Column(known));
    }

    /// <summary>The number of the state after each row.</summary>
    int SolveInParts(SolveDown down, Frame rows, int link, States states)
    {
        Leaf Next(KernelWriter w, Leaf row, Leaf state) => states.NumberOf(
            w, w.Assume([(down.Step.Row.Id, new(down.Step.Row.Type, [row])), (down.Step.State.Id, states.ValueOf(w, state))], down.Step.Result));

        // What a row makes of each state that the row it climbed to could have.
        Leaf map = default;
        var (picked, maps) = Pick(rows.Rows, link, states.Count, (w, row) =>
        {
            w.Bind(rows.Variables);
            map = w.NewArray(states.Count);
            for (var s = 0; s < states.Count; s++) w.StoreArray(map, w.Int(s), Next(w, row, w.Int(s)));
        }, (w, row) =>
        {
            var changed = Enumerable.Range(0, states.Count).Select(s => w.LoadArray(map, Next(w, row, w.Int(s)))).ToList();
            for (var s = 0; s < changed.Count; s++) w.StoreArray(map, w.Int(s), changed[s]);
        }, (w, s) => w.LoadArray(map, w.Int(s)));
        var open = Follow(down.Table, picked.Rows, picked.Link, [maps], states.Count, (w, to, isLinked, together) =>
        {
            for (var s = 0; s < states.Count; s++)
            {
                var before = w.If(isLinked, w.ColumnAtOrNothing(maps, Entry(w, to, states.Count, w.Int(s))), w.Int(s));
                w.Store(together[0], w.ColumnAt(maps, Entry(w, w.Here, states.Count, before)), states.Count, s);
            }
        });
        var (some, known) = (Column(), Column());
        Apply(new(picked.Rows, NoVariables), [some], w =>
            w.Store(some, w.If(IsRow(w, w.Column(open)), w.Int(-1), w.ColumnAt(maps, Entry(w, w.Here, states.Count, states.NumberOf(w, w.Evaluate(down.Start)))))));
        Command(CommandKind.Scatter, picked.Ids, some, picked.Rows, rows.Rows, known, -1);
        Fill(rows, link, picked, known, (w, row, length, above) =>
        {
            var state = w.Declare(w.ColumnAt(known, above));
            Along(w, link, row, length, (at, _) =>
            {
                w.Assign(state, Next(w, at, w.Keep(state)));
                w.StoreAt([known], [state], at);
            });
            return () => w.StoreAt([known], [Next(w, row, w.Keep(state))], row);
        }, [known]);

        // Whatever is left lies above a loop, or was not found by a chance that never comes.
        var rest = RowsIf(rows.Rows, CountOf(rows.Rows, w => w.Op(BinaryKind.Less, w.Column(known), w.Int(0))));
        var (all, left) = MapsAlong(down.Table, new(rest, rows.Variables), link, down.Step, states);
        RequireNoLoop(down.Table, rest, w => IsRow(w, w.Column(left)));
        Command(CommandKind.Update, AddUpdate(new(rest, NoVariables), [known], w => w.StoreAt([known], [w.ColumnAt(all, Entry(w, w.Here, states.Count, states.NumberOf(w, w.Evaluate(down.Start))))], w.Current)));
        return known;
    }

    /// <summary>
    /// Lets each picked row solve those between it and the next one above, and then each row that is still open those from it
    /// up to the first that is solved.
    /// </summary>
    /// <param name="solve">
    /// Solves the rows of a way of so many links that begins at a row, but not the row itself. Gets the row above the way too.
    /// Returns what solves the row itself after that.
    /// </param>
    void Fill(Frame rows, int link, Picked picked, int known, Func<KernelWriter, Leaf, Leaf, Leaf, Action> solve, IReadOnlyList<int> changes)
    {
        FillWays(rows, picked, known, (w, row, length, above) => solve(w, row, length, above), changes);
        Command(CommandKind.Update, AddUpdate(rows, changes, w =>
        {
            w.Require(w.Op(BinaryKind.Less, w.Column(known), w.Int(0)));
            var above = w.Declare(w.Column(link));
            var length = w.Declare(w.Int(0));
            w.Repeat(() => w.Op(BinaryKind.And, IsRow(w, above), w.Op(BinaryKind.And, w.Op(BinaryKind.Less, length, w.Int(Furthest)), w.Op(BinaryKind.Less, w.ColumnAtOrNothing(known, above), w.Int(0)))), () =>
            {
                w.Assign(above, w.ColumnAt(link, w.Keep(above)));
                w.Assign(length, w.Op(BinaryKind.Add, length, w.Int(1)));
            });
            w.Require(w.Op(BinaryKind.And, IsRow(w, above), w.Op(BinaryKind.Less, length, w.Int(Furthest))));
            solve(w, w.Here, length, above)();
        }));
    }

    /// <summary>Lets each picked row solve those between it and the next one above.</summary>
    void FillWays(Frame rows, Picked picked, int known, Action<KernelWriter, Leaf, Leaf, Leaf> solve, IReadOnlyList<int> changes) =>
        Command(CommandKind.Update, AddUpdate(new(picked.Rows, NoVariables), changes, w =>
        {
            w.Bind(rows.Variables);
            var (row, next) = (w.Column(picked.Ids), w.Column(picked.Link));
            w.Require(w.Op(BinaryKind.And, IsRow(w, next), w.Op(BinaryKind.NotEqual, next, w.Here)));
            var above = w.ColumnAtOrNothing(picked.Ids, next);
            w.Require(IsRow(w, w.ColumnAtOrNothing(known, above)));
            solve(w, row, w.Column(picked.Steps), above);
        }));

    /// <summary>Adds a kernel that changes columns in place, and gives the parts of its command.</summary>
    object[] AddUpdate(Frame rows, IReadOnlyList<int> changes, Action<KernelWriter> body, bool isShared = false)
    {
        void Bound(KernelWriter w)
        {
            w.Bind(rows.Variables);
            body(w);
        }

        var (reads, looked) = isGpu ? card.AddStage(Bound, [], rows.Rows, changes, isShared) : cpu.Add(Bound, changes, isUpdate: true);
        return [kernels++, rows.Rows, reads, looked, changes];
    }

    /// <summary>Where each row's chain ends, or -1 if in a loop, and after how many steps.</summary>
    (int End, int Steps, Picked Picked) Ends(string table, int rows, int link)
    {
        var (picked, _) = Pick(rows, link, 0, (_, _) => { }, (_, _) => { }, (w, _) => w.Int(0));
        var (last, far) = (Column(), Column());
        Apply(new(picked.Rows, NoVariables), [last, far], w =>
        {
            var next = w.Column(picked.Link);
            w.Store(last, w.If(IsRow(w, next), next, w.Here));
            w.Store(far, w.If(IsRow(w, next), w.Op(BinaryKind.Add, w.Column(picked.Steps), w.Int(1)), w.Int(0)));
        });
        var open = Follow(table, picked.Rows, picked.Link, [last, far], 1, JoinEnds(last, far));
        var (found, end, steps) = (Column(), Column(), Column());
        Apply(new(picked.Rows, NoVariables), [found], w => w.Store(found, w.If(IsRow(w, w.Column(open)), w.Int(-1), w.ColumnAt(picked.Ids, w.Column(last)))));
        Command(CommandKind.Scatter, picked.Ids, found, picked.Rows, rows, end, -1);
        Command(CommandKind.Scatter, picked.Ids, far, picked.Rows, rows, steps, 0);
        FillWays(new(rows, NoVariables), picked, end, (w, row, length, above) =>
        {
            // The distance from above is enough, so the rows can be gone over in any order.
            var (last, before) = (w.ColumnAt(end, above), w.ColumnAt(steps, above));
            var (at, number) = (w.Declare(row), w.Declare(w.Int(0)));
            w.Repeat(() => w.Op(BinaryKind.Less, number, length), () =>
            {
                w.Assign(at, w.ColumnAt(link, w.Keep(at)));
                w.StoreAt([end, steps], [last, w.Op(BinaryKind.Add, before, w.Op(BinaryKind.Subtract, length, number))], at);
                w.Assign(number, w.Op(BinaryKind.Add, number, w.Int(1)));
            });
        }, [end, steps]);

        // What rows find here goes elsewhere, because one that is solved meanwhile could show its end before its steps.
        var (firstEnd, firstSteps) = (end, steps);
        (end, steps) = (Column(), Column());
        Apply(new(rows, NoVariables), [end, steps], w =>
        {
            var (at, length) = (w.Declare(w.Here), w.Declare(w.Int(0)));
            w.Repeat(() => w.Op(BinaryKind.And, w.Op(BinaryKind.Less, w.ColumnAt(firstEnd, w.Keep(at)), w.Int(0)), w.Op(BinaryKind.And, IsRow(w, w.ColumnAt(link, w.Keep(at))), w.Op(BinaryKind.Less, length, w.Int(Furthest)))), () =>
            {
                w.Assign(at, w.ColumnAt(link, w.Keep(at)));
                w.Assign(length, w.Op(BinaryKind.Add, length, w.Int(1)));
            });
            w.Store(end, w.ColumnAt(firstEnd, w.Keep(at)));
            w.Store(steps, w.Op(BinaryKind.Add, w.ColumnAt(firstSteps, w.Keep(at)), length));
        });

        var rest = RowsIf(rows, CountOf(rows, w => w.Op(BinaryKind.Less, w.Column(end), w.Int(0))));
        var (slowEnd, slowSteps) = (Column(), Column());
        Apply(new(rest, NoVariables), [slowEnd, slowSteps], w =>
        {
            var next = w.Column(link);
            w.Store(slowEnd, w.If(IsRow(w, next), next, w.Here));
            w.Store(slowSteps, w.If(IsRow(w, next), w.Int(1), w.Int(0)));
        });
        var left = Follow(table, rest, link, [slowEnd, slowSteps], 1, JoinEnds(slowEnd, slowSteps));
        Command(CommandKind.Update, AddUpdate(new(rest, NoVariables), [end, steps], w =>
            w.StoreAt([end, steps], [w.If(IsRow(w, w.Column(left)), w.Int(-1), w.Column(slowEnd)), w.Column(slowSteps)], w.Current)));
        return (end, steps, picked);
    }

    static Action<KernelWriter, Leaf, Leaf, IReadOnlyList<int>> JoinEnds(int end, int steps) => (w, to, isLinked, together) =>
    {
        w.Store(together[0], w.If(isLinked, w.ColumnAtOrNothing(end, to), w.Column(end)));
        w.Store(together[1], w.If(isLinked, w.Op(BinaryKind.Add, w.Column(steps), w.ColumnAtOrNothing(steps, to)), w.Column(steps)));
    };

    Frame DivideInParts(Follow follow, HashSet<int> needed)
    {
        var rows = Table(follow.Table, follow.From, follow.Row);
        var (end, steps, _) = Ends(follow.Table, rows.Rows, Links(rows, follow.Next));
        RequireNoLoop(follow.Table, rows.Rows, w => w.Op(BinaryKind.Less, w.Column(end), w.Int(0)));
        rows.Variables[follow.End.Id] = new(follow.End.Type, [end]);
        rows.Variables[follow.Steps.Id] = new(follow.Steps.Type, [steps]);
        return rows;
    }

    /// <summary>
    /// Every start climbs and marks rows until it meets a picked one, or one that is marked. Doubling marks the picked rows
    /// above those, and each of these marks the rows on its way.
    /// </summary>
    int MarksInParts(Visit visit, Frame rows)
    {
        var link = Links(rows, visit.Next);
        var starts = Column();
        Apply(rows, [starts], w => w.Store(starts, w.Evaluate(visit.Starts).Only));

        // A loop that no chain enters does no harm.
        var (end, _, picked) = Ends(visit.Table, rows.Rows, link);
        RequireNoLoop(visit.Table, rows.Rows, w => w.Op(BinaryKind.And, w.Column(starts, Primitive.Bool), w.Op(BinaryKind.Less, w.Column(end), w.Int(0))));
        var marks = Column();
        Apply(rows, [marks], w => w.Store(marks, w.Column(starts)));

        var (plain, few) = (new Frame(rows.Rows, NoVariables), new Frame(picked.Rows, NoVariables));
        void Climb(Frame from, Func<KernelWriter, Leaf> isMarked, Func<KernelWriter, Leaf> row, bool stopsAtMarks) => Command(CommandKind.Update, AddUpdate(from, [marks], w =>
        {
            w.Require(isMarked(w));
            var (at, number) = (w.Declare(w.ColumnAt(link, row(w))), w.Declare(w.Int(0)));
            w.Repeat(() => w.Op(BinaryKind.And, IsRow(w, at), w.Op(BinaryKind.And, w.Op(BinaryKind.Less, number, w.Int(Furthest)), w.Op(BinaryKind.Equal, w.ColumnAtOrNothing(stopsAtMarks ? marks : picked.Flags, at), w.Int(0)))), () =>
            {
                w.StoreAt([marks], [w.Int(1)], w.Keep(at));
                if (stopsAtMarks) w.When(w.ColumnAt(picked.Flags, w.Keep(at), Primitive.Bool), () => w.Assign(number, w.Int(Furthest)));
                w.Assign(at, w.ColumnAt(link, w.Keep(at)));
                w.Assign(number, w.Op(BinaryKind.Add, number, w.Int(1)));
            });
        }));
        Climb(plain, w => w.Column(starts, Primitive.Bool), w => w.Here, stopsAtMarks: true);
        var (mark, jump) = (Column(), Column());
        Apply(few, [mark, jump], w =>
        {
            w.Store(mark, w.ColumnAt(marks, w.Column(picked.Ids)));
            w.Store(jump, w.Column(picked.Link));
        });
        Loop(Doublings, DoublingsIn(visit.Table), () =>
        {
            Command(CommandKind.Break, new List<int> { CountOf(picked.Rows, w => w.Op(BinaryKind.And, IsRow(w, w.Column(jump)), w.Column(mark, Primitive.Bool))) });
            Command(CommandKind.Update, AddUpdate(few, [mark], w =>
            {
                w.Require(w.Op(BinaryKind.And, w.Column(mark, Primitive.Bool), IsRow(w, w.Column(jump))));
                w.StoreAt([mark], [w.Int(1)], w.Column(jump));
            }));
            var next = Column();
            Apply(few, [next], w => w.Store(next, w.If(IsRow(w, w.Column(jump)), w.ColumnAtOrNothing(jump, w.Column(jump)), w.Int(-1))));
            Command(CommandKind.Carry, new List<int> { next }, new List<int> { jump }, new List<int>(), new List<int>());
        });
        Command(CommandKind.Update, AddUpdate(few, [marks], w =>
        {
            w.Require(w.Column(mark, Primitive.Bool));
            w.StoreAt([marks], [w.Int(1)], w.Column(picked.Ids));
        }));
        Climb(few, w => w.Column(mark, Primitive.Bool), w => w.Column(picked.Ids), stopsAtMarks: false);

        // Only a climb that gave up leaves something open.
        Loop(0, Rounds.Doublings, () =>
        {
            Leaf IsOpen(KernelWriter w) => w.Op(BinaryKind.And, w.Column(marks, Primitive.Bool), w.Op(BinaryKind.And, IsRow(w, w.Column(link)), w.Op(BinaryKind.Equal, w.ColumnAtOrNothing(marks, w.Column(link)), w.Int(0))));
            Command(CommandKind.Break, new List<int> { CountOf(rows.Rows, IsOpen) });
            Climb(plain, IsOpen, w => w.Here, stopsAtMarks: true);
        });
        return marks;
    }

    // Trees from the bottom. The state of a row needs two others: that of the sibling before it, which has all siblings
    // before it in it, and that of its last child. And each row is needed by one: its next sibling, or its parent after the
    // last. So all together are one tree where a row has at most two below it.

    Frame DivideInParts(SolveUp up, HashSet<int> needed)
    {
        var rows = Table(up.Table, up.ParentRow, up.Step.Row, up.Row);
        var link = Links(rows, up.Parent);
        var states = new States(layouts, up.Start.Type);
        var numbers = SolveInParts(up, rows, link, states);
        Give(rows, needed, states, up.Before, up.After, numbers);
        return rows;
    }

    /// <summary>What gives the numbers of the states before and after each row.</summary>
    Func<KernelWriter, (Leaf Before, Leaf After)> SolveInParts(SolveUp up, Frame rows, int link, States states)
    {
        var (end, _, _) = Ends(up.Table, rows.Rows, link);
        RequireNoLoop(up.Table, rows.Rows, w => w.Op(BinaryKind.Less, w.Column(end), w.Int(0)));
        Leaf Start(KernelWriter w) => states.NumberOf(w, w.Evaluate(up.Start));
        Value After(KernelWriter w, Leaf row, Leaf below) =>
            w.Assume([(up.Step.Row.Id, new(up.Step.Row.Type, [row])), (up.Step.State.Id, states.ValueOf(w, below))], up.Step.Result);
        var family = FamilyOf(rows.Rows, link);
        var known = Upwards(rows, family, states.Count, Start, (w, row, before, below) =>
        {
            var after = After(w, row, below);
            return states.NumberOf(w, w.Assume([(up.SoFar.Id, states.ValueOf(w, before)), (up.Child.Id, after)], up.Combined));
        });
        return w =>
        {
            // The state of the last child has all children in it.
            var last = w.Column(family.Child);
            var below = w.If(IsRow(w, last), w.ColumnAtOrNothing(known, last), Start(w));
            return (below, states.NumberOf(w, After(w, w.Here, below)));
        };
    }

    /// <summary>What the state of each row is made of.</summary>
    /// <param name="Sibling">The sibling before it, or -1.</param>
    /// <param name="Child">Its last child, or -1.</param>
    /// <param name="Next">The one row that needs it, or -1.</param>
    sealed record Family(int Sibling, int Child, int Next);

    Family FamilyOf(int rows, int link)
    {
        var plain = new Frame(rows, NoVariables);
        var hasParent = Column();
        Apply(plain, [hasParent], w => w.Store(hasParent, IsRow(w, w.Column(link))));
        var (kept, index) = Keep(hasParent, rows);
        var parents = Take(index, kept, [link]);
        var sorted = Take(Sort(parents, kept), kept, [index, parents[0]]);
        var (before, after, isLast) = (Column(), Column(), Column());
        Leaf Other(KernelWriter w, int by, Leaf otherwise)
        {
            var place = w.Op(BinaryKind.Add, w.Here, w.Int(by));
            var isSame = w.Op(BinaryKind.And, w.Op(BinaryKind.And, IsRow(w, place), w.Op(BinaryKind.Less, place, w.RowCount(kept))), w.Op(BinaryKind.Equal, w.ColumnAtOrNothing(sorted[1], place), w.Column(sorted[1])));
            return w.If(isSame, w.ColumnAtOrNothing(sorted[0], place), otherwise);
        }

        Apply(new(kept, NoVariables), [before, after, isLast], w =>
        {
            w.Store(before, Other(w, -1, w.Int(-1)));
            w.Store(after, Other(w, 1, w.Column(sorted[1])));
            w.Store(isLast, w.Op(BinaryKind.Less, Other(w, 1, w.Int(-1)), w.Int(0)));
        });
        var (sibling, child, next) = (Column(), Column(), Column());
        Command(CommandKind.Scatter, sorted[0], before, kept, rows, sibling, -1);
        Command(CommandKind.Scatter, sorted[0], after, kept, rows, next, -1);
        var (families, last) = Keep(isLast, kept);
        var pairs = Take(last, families, [sorted[1], sorted[0]]);
        Command(CommandKind.Scatter, pairs[0], pairs[1], families, rows, child, -1);
        return new(sibling, child, next);
    }

    /// <summary>
    /// Finds the state of each row up to and with itself. Rows that need nothing climb, and take along each row that they are
    /// the last to be needed by. So every row that is not above a long way is solved once. What is left has few forks: one
    /// for each climb that gave up. Between them, picked rows each make one step of the way up to the next, and only those
    /// steps and the forks are solved in rounds that look at all of them.
    /// </summary>
    /// <param name="node">The state of a row from the one of the siblings before and the one of the children.</param>
    int Upwards(Frame rows, Family family, int states, Func<KernelWriter, Leaf> start, Func<KernelWriter, Leaf, Leaf, Leaf, Leaf> node)
    {
        const int Turn = 64;
        var plain = new Frame(rows.Rows, NoVariables);
        var (known, waits, ready) = (Column(), Column(), Column());
        Apply(plain, [known, waits, ready], w =>
        {
            Leaf One(int column) => w.If(IsRow(w, w.Column(column)), w.Int(1), w.Int(0));
            var count = w.Op(BinaryKind.Add, One(family.Sibling), One(family.Child));
            w.Store(known, w.Int(-1));
            w.Store(waits, count);
            w.Store(ready, w.Op(BinaryKind.Equal, count, w.Int(0)));
        });
        Command(CommandKind.Update, AddUpdate(rows, [known, waits], w =>
        {
            w.Require(w.Column(ready, Primitive.Bool));
            var (at, number) = (w.Declare(w.Here), w.Declare(w.Int(0)));
            w.Repeat(() => w.Op(BinaryKind.And, IsRow(w, at), w.Op(BinaryKind.Less, number, w.Int(Turn))), () =>
            {
                var row = w.Keep(at);
                var begin = start(w);

                // What another thread solved may be seen a little later than that it did. If that takes too long, the row is
                // left for later.
                Leaf Of(int column)
                {
                    var from = w.ColumnAt(column, row);
                    var state = w.Await(known, from);
                    w.When(w.Op(BinaryKind.And, IsRow(w, from), w.Op(BinaryKind.Less, state, w.Int(0))), w.StopRow);
                    return w.If(IsRow(w, from), state, begin);
                }

                w.StoreAt([known], [node(w, row, Of(family.Sibling), Of(family.Child))], row);
                w.Assign(at, w.ColumnAt(family.Next, row));
                w.When(IsRow(w, at), () => w.When(w.Op(BinaryKind.NotEqual, w.TakeOne(waits, w.Keep(at)), w.Int(1)), () => w.Assign(at, w.Int(-1))));
                w.Assign(number, w.Op(BinaryKind.Add, number, w.Int(1)));
            });
        }, isShared: true));

        // A row on a way needs one row that is still open. Everything it does is a map from the state of that one.
        Leaf IsOpen(KernelWriter w, Leaf row) => w.Op(BinaryKind.And, IsRow(w, row), w.Op(BinaryKind.Less, w.ColumnAtOrNothing(known, row), w.Int(0)));
        Leaf Through(KernelWriter w, Leaf row, Leaf state)
        {
            var begin = start(w);
            Leaf Of(int column)
            {
                var from = w.ColumnAt(column, row);
                var held = w.ColumnAtOrNothing(known, from);
                return w.If(IsRow(w, from), w.If(IsRow(w, held), held, state), begin);
            }

            return node(w, row, Of(family.Sibling), Of(family.Child));
        }

        var open = RowsIf(rows.Rows, CountOf(rows.Rows, w => w.Op(BinaryKind.Less, w.Column(known), w.Int(0))));
        var (onWay, active) = (Column(), Column());
        Apply(new(open, NoVariables), [onWay, active], w =>
        {
            var isOpen = IsOpen(w, w.Here);
            var isMap = w.Op(BinaryKind.NotEqual, IsOpen(w, w.Column(family.Sibling)), IsOpen(w, w.Column(family.Child)));
            var isWay = w.Op(BinaryKind.And, isOpen, w.Op(BinaryKind.And, isMap, w.Not(w.IsSampled(w.Here))));
            w.Store(onWay, isWay);
            w.Store(active, w.Op(BinaryKind.And, isOpen, w.Not(isWay)));
        });
        var (few, picked) = Keep(active, open);

        void Way(KernelWriter w, Leaf from, Action<Leaf> visit, Action? begin = null)
        {
            var (at, number) = (w.Declare(w.ColumnAt(family.Next, from)), w.Declare(w.Int(0)));
            begin?.Invoke();
            w.Repeat(() => w.Op(BinaryKind.And, IsRow(w, at), w.Op(BinaryKind.And, w.Op(BinaryKind.Less, number, w.Int(Furthest)), w.Op(BinaryKind.NotEqual, w.ColumnAtOrNothing(onWay, at), w.Int(0)))), () =>
            {
                visit(w.Keep(at));
                w.Assign(at, w.ColumnAt(family.Next, w.Keep(at)));
                w.Assign(number, w.Op(BinaryKind.Add, number, w.Int(1)));
            });
        }

        // The last row of each way stands for all of it.
        var (end, maps) = (Column(), Column());
        Apply(new(few, rows.Variables), [end, maps], w =>
        {
            var map = w.NewArray(states);
            for (var s = 0; s < states; s++) w.StoreArray(map, w.Int(s), w.Int(s));
            var last = w.Declare(w.Int(-1));
            Way(w, w.Column(picked), row =>
            {
                for (var s = 0; s < states; s++) w.StoreArray(map, w.Int(s), Through(w, row, w.LoadArray(map, w.Int(s))));
                w.Assign(last, row);
            });
            w.StoreAt([end], [last], w.Current);
            for (var s = 0; s < states; s++) w.Store(maps, w.LoadArray(map, w.Int(s)), states, s);
        }, states);
        var hasWay = Column();
        Apply(new(few, NoVariables), [hasWay], w => w.Store(hasWay, IsRow(w, w.Column(end))));
        var (ways, wayIndex) = Keep(hasWay, few);
        var ends = Take(wayIndex, ways, [end])[0];

        // Both together, numbered anew: the picked rows first.
        var (all, ids) = (Count(), Column());
        Command(CommandKind.Concat, new List<int> { few, ways }, new List<IReadOnlyList<int>> { new[] { picked }, new[] { ends } }, all, new List<int> { ids });
        var places = Column();
        Command(CommandKind.Scatter, ids, RowNumber, all, open, places, -1);
        var frame = new Frame(all, rows.Variables.ToDictionary(v => v.Key, v => v.Value with { Columns = [ids] }));
        var (first, fromSibling, fromChild, sibling, child) = (Column(), Column(), Column(), Column(), Column());
        Apply(frame, [first, fromSibling, fromChild, sibling, child], w =>
        {
            // A row for a way is a map from the picked row it begins at.
            var way = w.Op(BinaryKind.Subtract, w.Current, w.RowCount(few));
            w.Store(first, w.If(IsRow(w, way), w.ColumnAtOrNothing(wayIndex, way), w.Int(-1)));
            var begin = start(w);
            void Of(int column, int place, int state)
            {
                var from = w.ColumnAt(column, w.Column(ids));
                var isOpen = IsOpen(w, from);
                w.Store(place, w.If(isOpen, w.ColumnAtOrNothing(places, from), w.Int(-1)));
                w.Store(state, w.If(w.Op(BinaryKind.And, IsRow(w, from), w.Not(isOpen)), w.ColumnAtOrNothing(known, from), begin));
            }

            Of(family.Sibling, sibling, fromSibling);
            Of(family.Child, child, fromChild);
        });
        var solved = InRounds(frame, new(sibling, child, -1), states, first, maps, w => (w.Column(fromSibling), w.Column(fromChild)), (w, before, below) => node(w, w.Column(ids), before, below));
        Command(CommandKind.Update, AddUpdate(new(all, NoVariables), [known], w => w.StoreAt([known], [w.Column(solved)], w.Column(ids))));
        Command(CommandKind.Update, AddUpdate(new(few, rows.Variables), [known], w =>
        {
            var state = w.Declare(w.ColumnAt(known, w.Column(picked)));
            Way(w, w.Column(picked), row =>
            {
                // A row that stands for its way is solved already, and to the same state.
                w.Assign(state, Through(w, row, w.Keep(state)));
                w.StoreAt([known], [state], row);
            });
        }));

        // Only a way that is too long leaves something open.
        var rest = RowsIf(rows.Rows, CountOf(rows.Rows, w => w.Op(BinaryKind.Less, w.Column(known), w.Int(0))));
        var slow = InRounds(new(rest, rows.Variables), family, states, RowNumber, RowNumber, w => (start(w), start(w)), (w, before, below) => node(w, w.Here, before, below));
        Command(CommandKind.Update, AddUpdate(new(rest, NoVariables), [known], w => w.StoreAt([known], [w.Column(slow)], w.Current)));
        return known;
    }

    /// <summary>
    /// The same in rounds. A row that knows both others is finished, a row that knows one becomes a map from the other, and a
    /// map from a map becomes one map. So both wide and deep trees shrink fast.
    /// </summary>
    /// <param name="first">For rows that are maps from the start: the row that they are from, or -1. If there are none, no column.</param>
    /// <param name="maps">The maps of the rows they are from, with an entry for each state.</param>
    /// <param name="given">The states in place of a sibling and of a child that a row does not have.</param>
    int InRounds(Frame rows, Family family, int states, int first, int maps, Func<KernelWriter, (Leaf Sibling, Leaf Child)> given, Func<KernelWriter, Leaf, Leaf, Leaf> node)
    {
        var plain = new Frame(rows.Rows, NoVariables);

        // The state if it is known, the row that a map is from if there is one, and the map.
        var (known, from, map) = (Column(), Column(), Column());
        Apply(plain, [known, from], w =>
        {
            w.Store(known, w.Int(-1));
            w.Store(from, first < 0 ? w.Int(-1) : w.Column(first));
        });
        Apply(plain, [map], w =>
        {
            var row = first < 0 ? w.Int(-1) : w.Column(first);
            for (var s = 0; s < states; s++) w.Store(map, first < 0 ? w.Int(0) : w.If(IsRow(w, row), w.ColumnAtOrNothing(maps, Entry(w, row, states, w.Int(s))), w.Int(0)), states, s);
        }, states);
        Loop(0, Rounds.Doublings, () =>
        {
            Command(CommandKind.Break, new List<int> { CountOf(rows.Rows, w => w.Op(BinaryKind.Less, w.Column(known), w.Int(0))) });
            var (nextKnown, nextFrom, nextMap) = (Column(), Column(), Column());
            Apply(rows, [nextMap], w =>
            {
                var (isMap, isFromMap) = (IsRow(w, w.Column(from)), IsRow(w, FromOf(w)));
                var (a, b) = Inputs(w);
                for (var s = 0; s < states; s++)
                {
                    var number = w.Int(s);
                    var made = node(w, w.If(IsRow(w, a), a, number), w.If(IsRow(w, b), b, number));
                    var through = w.If(isFromMap, w.ColumnAtOrNothing(map, Entry(w, w.Column(from), states, number)), number);
                    w.Store(nextMap, w.If(isMap, w.ColumnAtOrNothing(map, Entry(w, w.Here, states, through)), made), states, s);
                }
            }, states);
            Apply(rows, [nextKnown, nextFrom], w =>
            {
                var (isKnown, isMap) = (IsRow(w, w.Column(known)), IsRow(w, w.Column(from)));
                var (a, b) = Inputs(w);
                var (hasA, hasB) = (IsRow(w, a), IsRow(w, b));

                // With both, every state the map is asked for gives the same.
                var made = w.If(w.Op(BinaryKind.And, hasA, hasB), w.ColumnAt(nextMap, Entry(w, w.Here, states, w.Int(0))), w.Int(-1));
                var given = w.ColumnAtOrNothing(known, w.Column(from));
                var mapped = w.If(IsRow(w, given), w.ColumnAtOrNothing(map, Entry(w, w.Here, states, given)), w.Int(-1));
                w.Store(nextKnown, w.If(isKnown, w.Column(known), w.If(isMap, mapped, made)));
                var one = w.If(hasA, w.If(hasB, w.Int(-1), w.Column(family.Child)), w.If(hasB, w.Column(family.Sibling), w.Int(-1)));
                w.Store(nextFrom, w.If(isMap, w.If(IsRow(w, FromOf(w)), FromOf(w), w.Column(from)), one));
            });
            Command(CommandKind.Carry, new List<int> { nextKnown, nextFrom, nextMap }, new List<int> { known, from, map }, new List<int>(), new List<int>());
        });
        return known;

        // The row that the map of the row this one is a map from is from. A finished row is from none.
        Leaf FromOf(KernelWriter w)
        {
            var to = w.Column(from);
            var isOpen = w.Op(BinaryKind.And, IsRow(w, to), w.Op(BinaryKind.Less, w.ColumnAtOrNothing(known, to), w.Int(0)));
            return w.If(isOpen, w.ColumnAtOrNothing(from, to), w.Int(-1));
        }

        (Leaf Sibling, Leaf Child) Inputs(KernelWriter w)
        {
            var (begin, none) = given(w);
            var (left, below) = (w.Column(family.Sibling), w.Column(family.Child));
            return (w.If(IsRow(w, left), w.ColumnAtOrNothing(known, left), begin), w.If(IsRow(w, below), w.ColumnAtOrNothing(known, below), none));
        }
    }
}
