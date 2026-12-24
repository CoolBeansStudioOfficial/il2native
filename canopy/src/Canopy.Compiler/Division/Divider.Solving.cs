using Canopy.Compiler.Plan;
using Canopy.Compiler.Rules;
using CommandKind = Canopy.Compiler.Rules.CommandKind;
using Tree = Canopy.Compiler.Rules.Tree;

namespace Canopy.Compiler.Division;

/// <summary>What the kernels of trees do, by the numbers that <see cref="Climbing"/> gives them. The columns that they use have the names that it gave them.</summary>
sealed partial class Divider
{
    /// <summary>
    /// How far a row climbs before it gives up. For a climb to be longer by chance is less likely than a fault of the
    /// machine. If one is, or if links form a loop, every row is solved by doubling instead.
    /// </summary>
    const int Furthest = 4096;

    /// <summary>How many rows of its way a thread remembers. A longer way is done in parts.</summary>
    const int Remembered = 64;

    /// <summary>Adds the kernel of a command of a tree.</summary>
    /// <param name="n">The number of the tree among all nodes.</param>
    /// <param name="number">That of the command.</param>
    KernelReads Solve(Relation tree, int n, int number, CommandKind command, int rows, IReadOnlyList<int> writes, IReadOnlyList<int> changes, int numbers)
    {
        var kernel = new TreeKernel(this, tree, n, number);
        return command switch
        {
            CommandKind.Apply => isGpu ? card.Add(kernel.Do, writes, rows) : cpu.Add(kernel.Do, writes),
            CommandKind.Update => isGpu ? card.AddStage(kernel.Do, [], rows, changes, isShared: number == Tree.UpClimb) : cpu.Add(kernel.Do, changes, isUpdate: true),
            CommandKind.Count when isGpu => card.AddCount([(rows, w => w.CountRow(kernel.Finds(w), numbers, 0))], numbers, rows),
            CommandKind.Count => cpu.AddSweep([(rows, w => w.CountRow(kernel.Finds(w), numbers, 0))], [numbers], isCount: true),
            CommandKind.Climb => kernel.AddClimb(writes),
            CommandKind.Ascend => kernel.AddAscend(writes),
            CommandKind.Rise => kernel.AddRise(writes),
            _ => throw new NotSupportedException(command.ToString()),
        };
    }

    /// <summary>The trees that were solved for steps which rules do not divide yet.</summary>
    readonly Dictionary<int, Frame> solvedTrees = [];

    /// <summary>The rows of a tree in such a step. It is solved where it is first asked for.</summary>
    Frame TreeRows(Relation relation)
    {
        var (made, tree) = divided![plan, target, relation];
        if (!solvedTrees.ContainsKey(tree))
        {
            if (relation is SolveSequence { Input: not (Scan or Unit) } sequence) foreign.TryAdd(divided.InputOf(tree), Rows(sequence.Input, VariablesOf([sequence.Input, sequence.Range, sequence.Start])));
            Add(made);
            solvedTrees.Add(tree, FrameOf(made.Partition, tree));
        }

        return solvedTrees[tree] with { Variables = new(solvedTrees[tree].Variables) };
    }

    /// <summary>What the kernel of one command does.</summary>
    sealed class TreeKernel(Divider divider, Relation tree, int n, int number)
    {
        readonly int rounds = Tree.RoundsOf(number);
        readonly States states = tree switch { SolveDown down => new(divider.layouts, down.Start.Type), SolveUp up => new(divider.layouts, up.Start.Type), SolveSequence one => new(divider.layouts, one.Start.Type), _ => new(divider.layouts, new PrimitiveType(Primitive.Bool)) };
        readonly Dictionary<int, Source> variables = (tree switch
        {
            SolveDown down => new[] { down.ParentRow, down.Step.Row, down.Row },
            SolveUp up => [up.ParentRow, up.Step.Row, up.Row],
            Plan.Follow follow => [follow.From, follow.Row],
            Visit visit => [visit.From, visit.Row],
            SolveSequence sequence => [sequence.Row, sequence.Step.Row],
            _ => [((Plan.Collapse)tree).Link],
        }).DistinctBy(v => v.Id).ToDictionary(v => v.Id, v => new Source(v.Type, tree is SolveSequence && number != Tree.Ranges ? [divider.named[Tree.MemberOf(n)]] : []));

        int Of(Label name) => divider.named[name];

        /// <summary>One of the columns that a command computes, from 1 on.</summary>
        int Made(int by, int part = 1) => Of(Tree.Column(n, by, part));

        int Link => Of(Tree.Links(n));

        // What picked rows are.
        int Flags => Made(Tree.PickFlags);

        int Ids => Of(Tree.Index(n, Tree.Pick));

        int Places => Of(Tree.Put(n, Tree.PickPlaces));

        int WayLink => Made(Tree.Climb, 1);

        int WaySteps => Made(Tree.Climb, 2);

        /// <summary>The columns of a value that the tree gives, or none if nobody needs it.</summary>
        IReadOnlyList<int> Value(int value)
        {
            var isFree = divider.named.ContainsKey(new(Parameter.RiseLoops, Times.Of(n, Tree.Once), 0));
            var type = tree switch { SolveDown down => down.Start.Type, SolveUp up => up.Start.Type, _ => ((SolveSequence)tree).Start.Type };
            var kind = tree switch { SolveDown => NodeKind.SolveDown, SolveUp => NodeKind.SolveUp, _ => NodeKind.SolveSequence };
            return divider.named.ContainsKey(Tree.Value(kind, n, !divider.isGpu, isFree, value, 0)) ? [.. layoutsOf(type).Select((_, leaf) => Of(Tree.Value(kind, n, !divider.isGpu, isFree, value, leaf)))] : [];

            string layoutsOf(PlanType of) => divider.layouts.Storage(of);
        }

        // The CPU's commands that go along each chain once.

        public KernelReads AddClimb(IReadOnlyList<int> writes)
        {
            var done = Of(new(Parameter.ClimbDone, Times.Of(n, Tree.Once), 0));
            if (tree is Plan.Follow)
            {
                var (end, steps) = (writes[0], writes[1]);
                return divider.cpu.AddClimb(
                    Link, done, writes, writes, [Primitive.I32, Primitive.I32], w => [w.Int(-1), w.Int(-1)],
                    (w, known) =>
                    {
                        var isLast = w.Op(BinaryKind.Less, known[0], w.Int(0));
                        var (last, count) = (w.If(isLast, w.Here, known[0]), w.Op(BinaryKind.Add, known[1], w.Int(1)));
                        w.Store(end, last);
                        w.Store(steps, count);
                        return [last, count];
                    });
            }

            var down = (SolveDown)tree;
            var (before, after) = (Value(0), Value(1));
            return divider.cpu.AddClimb(
                Link, done, after, writes, divider.layouts.Leaves(down.Start.Type), w => [.. w.Evaluate(down.Start).Leaves.Select(w.Keep)],
                (w, state) =>
                {
                    w.Bind(variables);
                    w.Store(before, new Value(down.Before.Type, state));
                    var next = w.Assume([(down.Step.State.Id, new(down.Before.Type, state))], down.Step.Result);
                    w.Store(after, next);
                    return next.Leaves;
                });
        }

        public KernelReads AddRise(IReadOnlyList<int> writes)
        {
            var up = (SolveUp)tree;
            var known = Together(divider.layouts, up)!.Value;
            var (before, after) = (Value(0), Value(1));
            return divider.cpu.AddRise(Link, Of(new(Parameter.RiseWords, Times.Of(n, Tree.Once), 0)), writes, known.States, known.All, known.Start, (w, state) =>
            {
                w.Bind(variables);
                var below = states.ValueOf(w, state);
                w.Store(before, below);
                var next = w.Assume([(up.Step.State.Id, below)], up.Step.Result);
                w.Store(after, next);
                return states.NumberOf(w, next);
            });
        }

        public KernelReads AddAscend(IReadOnlyList<int> writes)
        {
            var up = (SolveUp)tree;
            var (before, after) = (Value(0), Value(1));
            Value Is(IReadOnlyList<Leaf> leaves) => new(up.Start.Type, leaves);
            return divider.cpu.AddAscend(
                Link, Of(new(Parameter.AscendWaits, Times.Of(n, Tree.Once), 0)), Of(new(Parameter.GatherStart, Times.Of(n, Tree.Second), 0)), Of(new(Parameter.GatherMembers, Times.Of(n, Tree.Second), 0)),
                after, writes, divider.layouts.Leaves(up.Start.Type), w => [.. w.Evaluate(up.Start).Leaves.Select(w.Keep)],
                (w, soFar, child) => w.Assume([(up.SoFar.Id, Is(soFar)), (up.Child.Id, Is(child))], up.Combined).Leaves,
                (w, state) =>
                {
                    w.Bind(variables);
                    w.Store(before, Is(state));
                    w.Store(after, w.Assume([(up.Step.State.Id, Is(state))], up.Step.Result));
                });
        }

        // What is counted.

        public Leaf Finds(KernelWriter w)
        {
            Leaf IsMissing(int column) => w.Op(BinaryKind.Less, w.Column(column), w.Int(0));
            switch (Tree.Role(number))
            {
                case Tree.EndsOpen: return IsMissing(Made(Tree.Ends));

                // A loop that no chain enters does no harm.
                case Tree.InLoop when tree is Visit: return w.Op(BinaryKind.And, w.Column(Made(Tree.Second), Primitive.Bool), IsMissing(Made(Tree.Ends)));
                case Tree.InLoop: return IsMissing(Made(Tree.Ends));
                case Tree.DownOpen: return IsMissing(Of(Tree.Down(n)));
                case Tree.DownLoop: return IsRow(w, w.Column(Made(Tree.DownSlow)));
                case Tree.UpOpen or Tree.UpLeft: return IsMissing(Of(Tree.Up(n)));
                case Tree.MarkOpen: return w.Op(BinaryKind.And, IsRow(w, w.Column(Made(Tree.MarkFew, 2))), w.Column(Made(Tree.MarkFew, 1), Primitive.Bool));
                case Tree.MarkSlowOpen: return IsUnmarked(w);
                case Tree.FollowOpen: return IsRow(w, w.Column(Made(rounds)));
                case Tree.WaitOpen: return IsMissing(Of(Tree.Known(n, rounds)));
                default: throw new NotSupportedException(number.ToString());
            }
        }

        /// <summary>Whether a row is marked and the one that it links to is not.</summary>
        Leaf IsUnmarked(KernelWriter w)
        {
            var marks = Of(Tree.Marked(n, false));
            return w.Op(BinaryKind.And, w.Column(marks, Primitive.Bool), w.Op(BinaryKind.And, IsRow(w, w.Column(Link)), w.Op(BinaryKind.Equal, w.ColumnAtOrNothing(marks, w.Column(Link)), w.Int(0))));
        }

        // What is computed and changed.

        public void Do(KernelWriter w)
        {
            w.Bind(variables);
            if (tree is SolveSequence sequence)
            {
                DoSequence(w, sequence);
                return;
            }

            switch (Tree.Role(number))
            {
                case Tree.Link:
                    w.Store([Link], w.Evaluate(tree switch { SolveDown down => down.Parent, SolveUp up => up.Parent, Plan.Follow follow => follow.Next, Visit visit => visit.Next, _ => ((Plan.Collapse)tree).From }));
                    break;
                case Tree.Second when tree is Visit visit: w.Store(Made(Tree.Second), w.Evaluate(visit.Starts).Only); break;
                case Tree.Second: w.Store([Made(Tree.Second)], w.Evaluate(((Plan.Collapse)tree).To)); break;
                case Tree.PickFlags: w.Store(Flags, w.Op(BinaryKind.Or, w.Op(BinaryKind.Less, w.Column(Link), w.Int(0)), w.IsSampled(w.Here))); break;
                case Tree.Climb: Climb(w); break;
                case Tree.Far or Tree.EndsSlow:
                    // Where the first link of a row leads to, and how far that is.
                    var next = w.Column(number == Tree.Far ? WayLink : Link);
                    w.Store(Made(number, 1), w.If(IsRow(w, next), next, w.Here));
                    w.Store(Made(number, 2), w.If(IsRow(w, next), number == Tree.Far ? w.Op(BinaryKind.Add, w.Column(WaySteps), w.Int(1)) : w.Int(1), w.Int(0)));
                    break;
                case Tree.FarFound: w.Store(Made(number), w.If(IsRow(w, w.Column(Made(Tree.FarRounds))), w.Int(-1), w.ColumnAt(Ids, w.Column(Made(Tree.Far))))); break;
                case Tree.FarWays: Way(w, Of(Tree.Put(n, Tree.FarEnds)), FillEnds); break;
                case Tree.Ends: FindEnds(w); break;
                case Tree.EndsUpdate:
                    w.StoreAt([Made(Tree.Ends, 1), Made(Tree.Ends, 2)], [w.If(IsRow(w, w.Column(Made(Tree.EndsRounds))), w.Int(-1), w.Column(Made(Tree.EndsSlow, 1))), w.Column(Made(Tree.EndsSlow, 2))], w.Current);
                    break;
                case Tree.Follow or Tree.FollowNext or Tree.FollowJoin: FollowLinks(w); break;
                case >= Tree.DownRounds and < Tree.HasParent: DoDown(w, (SolveDown)tree); break;
                case >= Tree.HasParent and < Tree.UpBegin: DoFamily(w); break;
                case Tree.Give: GiveStates(w); break;
                case >= Tree.Marks and < Tree.Give: DoMarks(w); break;
                default: DoUp(w, (SolveUp)tree); break;
            }
        }

        /// <summary>Along ranges, where each row follows the one before it.</summary>
        void DoSequence(KernelWriter w, SolveSequence sequence)
        {
            var input = divider.FrameOf(divider.divided!.PartitionOf(divider.plan, divider.target), divider.divided.InputOf(n));
            if (number == Tree.Ranges)
            {
                w.Bind(input.Variables);
                IReadOnlyList<Leaf> range = sequence.Range is null ? [w.Int(0), w.RowCount(divider.layouts.Tables[((RefType)sequence.Row.Type).Table].Rows)] : w.Evaluate(sequence.Range).Leaves;
                w.StoreAt([Made(number, 1), Made(number, 2)], range, w.Current);
                return;
            }

            // What is known of the row that a range is of is looked up there.
            var owner = Of(Tree.OwnerOf(n));
            w.Attach(input.Variables, w.Column(owner));
            switch (Tree.Role(number))
            {
                case Tree.HandedOn:
                    foreach (var (variable, _) in divider.divided.Kept[n].Where(k => input.Variables.ContainsKey(k.Variable.Id) && divider.named.ContainsKey(Tree.Column(n, number, Labels.PartOf(k.Variable.Id, 0)))))
                    {
                        var value = w.Evaluate(variable);
                        divider.setsOf[variable.Id] = value.Set;
                        w.Store([.. divider.layouts.Storage(variable.Type).Select((_, leaf) => Made(number, Labels.PartOf(variable.Id, leaf)))], value);
                    }

                    break;
                case Tree.Link:
                    var before = w.Op(BinaryKind.Subtract, w.Here, w.Int(1));
                    var isSame = w.Op(BinaryKind.And, IsRow(w, before), w.Op(BinaryKind.Equal, w.ColumnAtOrNothing(owner, before), w.Column(owner)));
                    w.Store(Link, w.If(isSame, before, w.Int(-1)));
                    break;
                case Tree.DownMaps: StoreMaps(w, sequence.Step); break;
                case Tree.Follow or Tree.FollowNext or Tree.FollowJoin: FollowLinks(w); break;
                case Tree.Give:
                    var (map, above) = (Made(Tree.DownMaps), w.Column(Link));
                    var first = states.NumberOf(w, w.Evaluate(sequence.Start));
                    var state = w.If(IsRow(w, above), w.ColumnAtOrNothing(map, Entry(w, above, states.Count, first)), first);
                    if (Value(0) is { Count: > 0 } ahead) w.StoreAt(ahead, w.Parts(states.ValueOf(w, state)), w.Current);
                    if (Value(1) is { Count: > 0 } after) w.StoreAt(after, w.Parts(states.ValueOf(w, w.ColumnAt(map, Entry(w, w.Here, states.Count, first)))), w.Current);
                    break;
                default: throw new NotSupportedException(number.ToString());
            }
        }

        /// <summary>What each row makes of each state.</summary>
        void StoreMaps(KernelWriter w, Transition step)
        {
            for (var s = 0; s < states.Count; s++) w.Store(Made(number), states.NumberOf(w, w.Assume([(step.State.Id, states.ValueOf(w, w.Int(s)))], step.Result)), states.Count, s);
        }

        /// <summary>One round of following links to their ends. Each row takes over what the one it links to has gathered, and then links to where that one did.</summary>
        void FollowLinks(KernelWriter w)
        {
            switch (Tree.Role(number))
            {
                // The first links are needed later, so the rounds change a copy.
                case Tree.Follow: w.Store(Made(number), w.Column(Of(Tree.FirstLinks(n, rounds)))); break;
                case Tree.FollowNext:
                    var to = w.Column(Made(rounds));
                    w.Store(Made(number), w.If(IsRow(w, to), w.ColumnAtOrNothing(Made(rounds), to), w.Int(-1)));
                    break;
                default: Join(w); break;
            }
        }

        /// <summary>Lets a picked row climb to the next.</summary>
        void Climb(KernelWriter w)
        {
            var row = w.Column(Ids);
            var to = w.Declare(w.ColumnAt(Link, row));
            var taken = w.Declare(w.Int(0));

            // What a row makes of each state that the row it climbs to could have.
            var (down, map) = (tree as SolveDown, default(Leaf));
            if (down is not null)
            {
                map = w.NewArray(states.Count);
                for (var s = 0; s < states.Count; s++) w.StoreArray(map, w.Int(s), Next(w, down, row, w.Int(s)));
            }

            w.Repeat(() => w.Op(BinaryKind.And, IsRow(w, to), w.Op(BinaryKind.And, w.Op(BinaryKind.Less, taken, w.Int(Furthest)), w.Op(BinaryKind.Equal, w.ColumnAtOrNothing(Flags, to), w.Int(0)))), () =>
            {
                if (down is not null)
                {
                    var at = w.Keep(to);
                    var changed = Enumerable.Range(0, states.Count).Select(s => w.LoadArray(map, Next(w, down, at, w.Int(s)))).ToList();
                    for (var s = 0; s < changed.Count; s++) w.StoreArray(map, w.Int(s), changed[s]);
                }

                w.Assign(taken, w.Op(BinaryKind.Add, taken, w.Int(1)));
                w.Assign(to, w.ColumnAt(Link, w.Keep(to)));
            });

            // The place of the next one above, or the row's own if it gave up, and how many rows are in between.
            w.StoreAt([WayLink], [w.If(IsRow(w, to), w.If(w.Op(BinaryKind.Less, taken, w.Int(Furthest)), w.ColumnAtOrNothing(Places, to), w.Current), w.Int(-1))], w.Current);
            w.StoreAt([WaySteps], [taken], w.Current);
            for (var s = 0; down is not null && s < states.Count; s++) w.Store(Made(Tree.Climb, 3), w.LoadArray(map, w.Int(s)), states.Count, s);
        }

        /// <summary>Lets each picked row solve those between it and the next one above.</summary>
        void Way(KernelWriter w, int known, Action<KernelWriter, Leaf, Leaf, Leaf> solve)
        {
            var (row, next) = (w.Column(Ids), w.Column(WayLink));
            w.Require(w.Op(BinaryKind.And, IsRow(w, next), w.Op(BinaryKind.NotEqual, next, w.Here)));
            var above = w.ColumnAtOrNothing(Ids, next);
            w.Require(IsRow(w, w.ColumnAtOrNothing(known, above)));
            solve(w, row, w.Column(WaySteps), above);
        }

        void FillEnds(KernelWriter w, Leaf row, Leaf length, Leaf above)
        {
            // The distance from above is enough, so the rows can be gone over in any order.
            var (end, steps) = (Of(Tree.Put(n, Tree.FarEnds)), Of(Tree.Put(n, Tree.FarSteps)));
            var (last, before) = (w.ColumnAt(end, above), w.ColumnAt(steps, above));
            var (at, passed) = (w.Declare(row), w.Declare(w.Int(0)));
            w.Repeat(() => w.Op(BinaryKind.Less, passed, length), () =>
            {
                w.Assign(at, w.ColumnAt(Link, w.Keep(at)));
                w.StoreAt([end, steps], [last, w.Op(BinaryKind.Add, before, w.Op(BinaryKind.Subtract, length, passed))], at);
                w.Assign(passed, w.Op(BinaryKind.Add, passed, w.Int(1)));
            });
        }

        // What rows find here goes elsewhere, because one that is solved meanwhile could show its end before its steps.
        void FindEnds(KernelWriter w)
        {
            var (end, steps) = (Of(Tree.Put(n, Tree.FarEnds)), Of(Tree.Put(n, Tree.FarSteps)));
            var (at, length) = (w.Declare(w.Here), w.Declare(w.Int(0)));
            w.Repeat(() => w.Op(BinaryKind.And, w.Op(BinaryKind.Less, w.ColumnAt(end, w.Keep(at)), w.Int(0)), w.Op(BinaryKind.And, IsRow(w, w.ColumnAt(Link, w.Keep(at))), w.Op(BinaryKind.Less, length, w.Int(Furthest)))), () =>
            {
                w.Assign(at, w.ColumnAt(Link, w.Keep(at)));
                w.Assign(length, w.Op(BinaryKind.Add, length, w.Int(1)));
            });
            w.Store(Made(number, 1), w.ColumnAt(end, w.Keep(at)));
            w.Store(Made(number, 2), w.Op(BinaryKind.Add, w.ColumnAt(steps, w.Keep(at)), length));
        }

        /// <summary>Stores what a row and the one that it links to have together, or what it has if it links to none.</summary>
        void Join(KernelWriter w)
        {
            var to = w.Column(Made(rounds));
            var isLinked = IsRow(w, to);
            int Gathered(int part) => Of(Tree.Gathered(n, rounds, part));
            if (Tree.GathersIn(rounds) == 2)
            {
                w.Store(Made(number, 1), w.If(isLinked, w.ColumnAtOrNothing(Gathered(1), to), w.Column(Gathered(1))));
                w.Store(Made(number, 2), w.If(isLinked, w.Op(BinaryKind.Add, w.Column(Gathered(2)), w.ColumnAtOrNothing(Gathered(2), to)), w.Column(Gathered(2))));
                return;
            }

            for (var s = 0; s < states.Count; s++)
            {
                var before = w.If(isLinked, w.ColumnAtOrNothing(Gathered(1), Entry(w, to, states.Count, w.Int(s))), w.Int(s));
                w.Store(Made(number), w.ColumnAt(Gathered(1), Entry(w, w.Here, states.Count, before)), states.Count, s);
            }
        }

        // From the roots down.

        /// <summary>The number of the state after a row, from that of the state before it.</summary>
        Leaf Next(KernelWriter w, SolveDown down, Leaf row, Leaf state) =>
            states.NumberOf(w, w.Assume([(down.Step.Row.Id, new(down.Step.Row.Type, [row])), (down.Step.State.Id, states.ValueOf(w, state))], down.Step.Result));

        void DoDown(KernelWriter w, SolveDown down)
        {
            var known = divider.named.GetValueOrDefault(Tree.Down(n), -1);
            Leaf Start() => states.NumberOf(w, w.Evaluate(down.Start));
            Action Fill(Leaf row, Leaf length, Leaf above)
            {
                var state = w.Declare(w.ColumnAt(known, above));
                Along(w, Link, row, length, at =>
                {
                    w.Assign(state, Next(w, down, at, w.Keep(state)));
                    w.StoreAt([known], [state], at);
                });
                return () => w.StoreAt([known], [Next(w, down, row, w.Keep(state))], row);
            }

            switch (number)
            {
                case Tree.DownSome: w.Store(Made(number), w.If(IsRow(w, w.Column(Made(Tree.DownRounds))), w.Int(-1), w.ColumnAt(Made(Tree.Climb, 3), Entry(w, w.Here, states.Count, Start())))); break;
                case Tree.DownWays: Way(w, known, (_, row, length, above) => Fill(row, length, above)); break;

                // Each row that is still open solves those from it up to the first that is solved.
                case Tree.DownRows:
                    w.Require(w.Op(BinaryKind.Less, w.Column(known), w.Int(0)));
                    var above = w.Declare(w.Column(Link));
                    var length = w.Declare(w.Int(0));
                    w.Repeat(() => w.Op(BinaryKind.And, IsRow(w, above), w.Op(BinaryKind.And, w.Op(BinaryKind.Less, length, w.Int(Furthest)), w.Op(BinaryKind.Less, w.ColumnAtOrNothing(known, above), w.Int(0)))), () =>
                    {
                        w.Assign(above, w.ColumnAt(Link, w.Keep(above)));
                        w.Assign(length, w.Op(BinaryKind.Add, length, w.Int(1)));
                    });
                    w.Require(w.Op(BinaryKind.And, IsRow(w, above), w.Op(BinaryKind.Less, length, w.Int(Furthest))));
                    Fill(w.Here, length, above)();
                    break;

                // Whatever is left lies above a loop, or was not found by a chance that never comes.
                case Tree.DownMaps: StoreMaps(w, down.Step); break;
                case Tree.DownUpdate: w.StoreAt([known], [w.ColumnAt(Made(Tree.DownMaps), Entry(w, w.Here, states.Count, Start()))], w.Current); break;
                default: throw new NotSupportedException(number.ToString());
            }
        }

        /// <summary>
        /// Goes along a way of so many links that begins at a row, from its upper end down, and stops above that row.
        /// </summary>
        static void Along(KernelWriter w, int link, Leaf row, Leaf length, Action<Leaf> visit)
        {
            var path = w.NewArray(Remembered);
            var left = w.Declare(length);
            w.Repeat(() => w.Op(BinaryKind.Greater, left, w.Int(0)), () =>
            {
                // The rows are counted from the lower end. This turn has those from after the first up to the last.
                var last = w.Keep(left);
                var first = w.Op(BinaryKind.Max, w.Op(BinaryKind.Subtract, last, w.Int(Remembered)), w.Int(0));
                var (at, passed) = (w.Declare(row), w.Declare(w.Int(0)));
                w.Repeat(() => w.Op(BinaryKind.Less, passed, last), () =>
                {
                    w.Assign(at, w.ColumnAt(link, w.Keep(at)));
                    var place = w.Op(BinaryKind.Subtract, passed, first);
                    w.When(IsRow(w, place), () => w.StoreArray(path, place, at));
                    w.Assign(passed, w.Op(BinaryKind.Add, passed, w.Int(1)));
                });
                var below = w.Declare(w.Op(BinaryKind.Subtract, w.Op(BinaryKind.Subtract, last, first), w.Int(1)));
                w.Repeat(() => IsRow(w, below), () =>
                {
                    visit(w.LoadArray(path, w.Keep(below)));
                    w.Assign(below, w.Op(BinaryKind.Subtract, below, w.Int(1)));
                });
                w.Assign(left, first);
            });
        }

        /// <summary>Gives the rows that several threads solved what was asked for.</summary>
        void GiveStates(KernelWriter w)
        {
            // On the CPU these are the few rows that one core left out.
            if (tree is Plan.Follow)
            {
                w.StoreAt([Of(Tree.Value(NodeKind.Follow, n, true, false, 0, 0)), Of(Tree.Value(NodeKind.Follow, n, true, false, 1, 0))], [w.Column(Made(Tree.Ends, 1)), w.Column(Made(Tree.Ends, 2))], w.Current);
                return;
            }

            Leaf before, after;
            if (tree is SolveDown down)
            {
                var (above, known) = (w.Column(Link), Of(Tree.Down(n)));
                (before, after) = (w.If(IsRow(w, above), w.ColumnAtOrNothing(known, above), states.NumberOf(w, w.Evaluate(down.Start))), w.Column(known));
            }
            else
            {
                // The state of the last child has all children in it.
                var up = (SolveUp)tree;
                var last = w.Column(Of(Tree.Put(n, Tree.Child)));
                before = w.If(IsRow(w, last), w.ColumnAtOrNothing(Of(Tree.Up(n)), last), Start(w, up));
                after = states.NumberOf(w, After(w, up, w.Here, before));
            }

            if (Value(0) is { Count: > 0 } first) w.StoreAt(first, w.Parts(states.ValueOf(w, before)), w.Current);
            if (Value(1) is { Count: > 0 } second) w.StoreAt(second, w.Parts(states.ValueOf(w, after)), w.Current);
        }

        // From the leaves up.

        Leaf Start(KernelWriter w, SolveUp up) => states.NumberOf(w, w.Evaluate(up.Start));

        Value After(KernelWriter w, SolveUp up, Leaf row, Leaf below) =>
            w.Assume([(up.Step.Row.Id, new(up.Step.Row.Type, [row])), (up.Step.State.Id, states.ValueOf(w, below))], up.Step.Result);

        /// <summary>The state of a row with those of the siblings before it, from the one of these and the one of its children.</summary>
        Leaf Node(KernelWriter w, SolveUp up, Leaf row, Leaf before, Leaf below) =>
            After(w, up, row, below) is var after ? states.NumberOf(w, w.Assume([(up.SoFar.Id, states.ValueOf(w, before)), (up.Child.Id, after)], up.Combined)) : default;

        void DoFamily(KernelWriter w)
        {
            if (number == Tree.HasParent)
            {
                w.Store(Made(number), IsRow(w, w.Column(Link)));
                return;
            }

            // Rows are in the order of their parents.
            var (row, parent) = (Of(Tree.Taken(n, Tree.Sorted, 1)), Of(Tree.Taken(n, Tree.Sorted, 2)));
            Leaf Other(int by, Leaf otherwise)
            {
                var place = w.Op(BinaryKind.Add, w.Here, w.Int(by));
                var isSame = w.Op(BinaryKind.And, w.Op(BinaryKind.And, IsRow(w, place), w.Op(BinaryKind.Less, place, w.RowCount(Of(Tree.Kept(n, Tree.WithParent))))), w.Op(BinaryKind.Equal, w.ColumnAtOrNothing(parent, place), w.Column(parent)));
                return w.If(isSame, w.ColumnAtOrNothing(row, place), otherwise);
            }

            w.Store(Made(number, 1), Other(-1, w.Int(-1)));
            w.Store(Made(number, 2), Other(1, w.Column(parent)));
            w.Store(Made(number, 3), w.Op(BinaryKind.Less, Other(1, w.Int(-1)), w.Int(0)));
        }

        void DoUp(KernelWriter w, SolveUp up)
        {
            const int Turn = 64;
            var (sibling, child, needer) = (Of(Tree.Put(n, Tree.Sibling)), Of(Tree.Put(n, Tree.Child)), Of(Tree.Put(n, Tree.Next)));
            var known = Of(Tree.Up(n));
            int Few(int part) => Made(Tree.UpFew, part);
            Leaf IsOpen(Leaf row) => w.Op(BinaryKind.And, IsRow(w, row), w.Op(BinaryKind.Less, w.ColumnAtOrNothing(known, row), w.Int(0)));

            // A row on a way needs one row that is still open. Everything it does is a map from the state of that one.
            Leaf Through(Leaf row, Leaf state)
            {
                var begin = Start(w, up);
                Leaf Known(int column)
                {
                    var from = w.ColumnAt(column, row);
                    var held = w.ColumnAtOrNothing(known, from);
                    return w.If(IsRow(w, from), w.If(IsRow(w, held), held, state), begin);
                }

                return Node(w, up, row, Known(sibling), Known(child));
            }

            void Way(Leaf from, Action<Leaf> visit)
            {
                var (at, passed) = (w.Declare(w.ColumnAt(needer, from)), w.Declare(w.Int(0)));
                w.Repeat(() => w.Op(BinaryKind.And, IsRow(w, at), w.Op(BinaryKind.And, w.Op(BinaryKind.Less, passed, w.Int(Furthest)), w.Op(BinaryKind.NotEqual, w.ColumnAtOrNothing(Made(Tree.UpWays, 1), at), w.Int(0)))), () =>
                {
                    visit(w.Keep(at));
                    w.Assign(at, w.ColumnAt(needer, w.Keep(at)));
                    w.Assign(passed, w.Op(BinaryKind.Add, passed, w.Int(1)));
                });
            }

            switch (Tree.Role(number))
            {
                case Tree.UpBegin:
                    Leaf One(int column) => w.If(IsRow(w, w.Column(column)), w.Int(1), w.Int(0));
                    var count = w.Op(BinaryKind.Add, One(sibling), One(child));
                    w.Store(known, w.Int(-1));
                    w.Store(Made(number, 2), count);
                    w.Store(Made(number, 3), w.Op(BinaryKind.Equal, count, w.Int(0)));
                    break;

                case Tree.UpClimb:
                    w.Require(w.Column(Made(Tree.UpBegin, 3), Primitive.Bool));
                    var (at, turns) = (w.Declare(w.Here), w.Declare(w.Int(0)));
                    w.Repeat(() => w.Op(BinaryKind.And, IsRow(w, at), w.Op(BinaryKind.Less, turns, w.Int(Turn))), () =>
                    {
                        var row = w.Keep(at);
                        var begin = Start(w, up);

                        // What another thread solved may be seen a little later than that it did. If that takes too long, the row is
                        // left for later.
                        Leaf Awaited(int column)
                        {
                            var from = w.ColumnAt(column, row);
                            var state = w.Await(known, from);
                            w.When(w.Op(BinaryKind.And, IsRow(w, from), w.Op(BinaryKind.Less, state, w.Int(0))), w.StopRow);
                            return w.If(IsRow(w, from), state, begin);
                        }

                        w.StoreAt([known], [Node(w, up, row, Awaited(sibling), Awaited(child))], row);
                        w.Assign(at, w.ColumnAt(needer, row));
                        w.When(IsRow(w, at), () => w.When(w.Op(BinaryKind.NotEqual, w.TakeOne(Made(Tree.UpBegin, 2), w.Keep(at)), w.Int(1)), () => w.Assign(at, w.Int(-1))));
                        w.Assign(turns, w.Op(BinaryKind.Add, turns, w.Int(1)));
                    });
                    break;

                case Tree.UpWays:
                    var isOpen = IsOpen(w.Here);
                    var isMap = w.Op(BinaryKind.NotEqual, IsOpen(w.Column(sibling)), IsOpen(w.Column(child)));
                    var isWay = w.Op(BinaryKind.And, isOpen, w.Op(BinaryKind.And, isMap, w.Not(w.IsSampled(w.Here))));
                    w.Store(Made(number, 1), isWay);
                    w.Store(Made(number, 2), w.Op(BinaryKind.And, isOpen, w.Not(isWay)));
                    break;

                // The last row of each way stands for all of it.
                case Tree.UpMaps:
                    var map = w.NewArray(states.Count);
                    for (var s = 0; s < states.Count; s++) w.StoreArray(map, w.Int(s), w.Int(s));
                    var last = w.Declare(w.Int(-1));
                    Way(w.Column(Of(Tree.Index(n, Tree.UpPick))), row =>
                    {
                        for (var s = 0; s < states.Count; s++) w.StoreArray(map, w.Int(s), Through(row, w.LoadArray(map, w.Int(s))));
                        w.Assign(last, row);
                    });
                    w.StoreAt([Made(number, 1)], [last], w.Current);
                    for (var s = 0; s < states.Count; s++) w.Store(Made(number, 2), w.LoadArray(map, w.Int(s)), states.Count, s);
                    break;
                case Tree.UpHasWay: w.Store(Made(number), IsRow(w, w.Column(Made(Tree.UpMaps, 1)))); break;

                // Both together, numbered anew: the picked rows first. A row for a way is a map from the picked row it begins at.
                case Tree.UpFew:
                    var way = w.Op(BinaryKind.Subtract, w.Current, w.RowCount(Of(Tree.Kept(n, Tree.UpPick))));
                    w.Store(Few(1), w.If(IsRow(w, way), w.ColumnAtOrNothing(Of(Tree.Index(n, Tree.UpWayPick)), way), w.Int(-1)));
                    var start = Start(w, up);
                    foreach (var (column, place, state) in new[] { (sibling, Few(4), Few(2)), (child, Few(5), Few(3)) })
                    {
                        var from = w.ColumnAt(column, w.Column(Of(Tree.AllIds(n))));
                        var isFromOpen = IsOpen(from);
                        w.Store(place, w.If(isFromOpen, w.ColumnAtOrNothing(Of(Tree.Put(n, Tree.UpPlaces)), from), w.Int(-1)));
                        w.Store(state, w.If(w.Op(BinaryKind.And, IsRow(w, from), w.Not(isFromOpen)), w.ColumnAtOrNothing(known, from), start));
                    }

                    break;

                case Tree.UpUpdate: w.StoreAt([known], [w.Column(Of(Tree.Known(n, Tree.UpRounds)))], w.Column(Of(Tree.AllIds(n)))); break;
                case Tree.UpSlowUpdate: w.StoreAt([known], [w.Column(Of(Tree.Known(n, Tree.UpSlow)))], w.Current); break;
                case Tree.UpFill:
                    var picked = w.Column(Of(Tree.Index(n, Tree.UpPick)));
                    var solved = w.Declare(w.ColumnAt(known, picked));
                    Way(picked, row =>
                    {
                        // A row that stands for its way is solved already, and to the same state.
                        w.Assign(solved, Through(row, w.Keep(solved)));
                        w.StoreAt([known], [solved], row);
                    });
                    break;
                default: DoRounds(w, up, rounds == Tree.UpRounds); break;
            }
        }

        /// <summary>
        /// The same in rounds. A row that knows both others is finished, a row that knows one becomes a map from the other, and a
        /// map from a map becomes one map. So both wide and deep trees shrink fast.
        /// </summary>
        /// <param name="isFew">Whether these are picked rows and those that stand for ways. The latter are maps from the start.</param>
        void DoRounds(KernelWriter w, SolveUp up, bool isFew)
        {
            // The state if it is known, the row that a map is from if there is one, and the map.
            var (known, from, map) = (Of(Tree.Known(n, rounds)), Of(Tree.From(n, rounds)), Of(Tree.Map(n, rounds)));
            var (sibling, child) = isFew ? (Made(Tree.UpFew, 4), Made(Tree.UpFew, 5)) : (Of(Tree.Put(n, Tree.Sibling)), Of(Tree.Put(n, Tree.Child)));
            Leaf First() => isFew ? w.Column(Made(Tree.UpFew, 1)) : w.Int(-1);
            var count = states.Count;
            switch (Tree.Role(number))
            {
                case Tree.Wait:
                    w.Store(known, w.Int(-1));
                    w.Store(from, First());
                    break;

                case Tree.WaitMaps:
                    var way = First();
                    for (var s = 0; s < count; s++) w.Store(map, isFew ? w.If(IsRow(w, way), w.ColumnAtOrNothing(Made(Tree.UpMaps, 2), Entry(w, way, count, w.Int(s))), w.Int(0)) : w.Int(0), count, s);
                    break;

                case Tree.WaitNextMaps:
                {
                    if (isFew) w.Bind(variables.ToDictionary(v => v.Key, v => v.Value with { Columns = [Of(Tree.AllIds(n))] }));
                    var (isMap, isFromMap) = (IsRow(w, w.Column(from)), IsRow(w, FromOf()));
                    var (a, b) = Inputs();
                    for (var s = 0; s < count; s++)
                    {
                        var state = w.Int(s);
                        var made = Node(w, up, isFew ? w.Column(Of(Tree.AllIds(n))) : w.Here, w.If(IsRow(w, a), a, state), w.If(IsRow(w, b), b, state));
                        var through = w.If(isFromMap, w.ColumnAtOrNothing(map, Entry(w, w.Column(from), count, state)), state);
                        w.Store(Made(number), w.If(isMap, w.ColumnAtOrNothing(map, Entry(w, w.Here, count, through)), made), count, s);
                    }

                    break;
                }

                default:
                {
                    var (isKnown, isMap) = (IsRow(w, w.Column(known)), IsRow(w, w.Column(from)));
                    var (a, b) = Inputs();
                    var (hasA, hasB) = (IsRow(w, a), IsRow(w, b));

                    // With both, every state the map is asked for gives the same.
                    var made = w.If(w.Op(BinaryKind.And, hasA, hasB), w.ColumnAt(Made(number - 1), Entry(w, w.Here, count, w.Int(0))), w.Int(-1));
                    var given = w.ColumnAtOrNothing(known, w.Column(from));
                    var mapped = w.If(IsRow(w, given), w.ColumnAtOrNothing(map, Entry(w, w.Here, count, given)), w.Int(-1));
                    w.Store(Made(number, 1), w.If(isKnown, w.Column(known), w.If(isMap, mapped, made)));
                    var one = w.If(hasA, w.If(hasB, w.Int(-1), w.Column(child)), w.If(hasB, w.Column(sibling), w.Int(-1)));
                    w.Store(Made(number, 2), w.If(isMap, w.If(IsRow(w, FromOf()), FromOf(), w.Column(from)), one));
                    break;
                }
            }

            // The row that the map of the row this one is a map from is from. A finished row is from none.
            Leaf FromOf()
            {
                var to = w.Column(from);
                var isOpen = w.Op(BinaryKind.And, IsRow(w, to), w.Op(BinaryKind.Less, w.ColumnAtOrNothing(known, to), w.Int(0)));
                return w.If(isOpen, w.ColumnAtOrNothing(from, to), w.Int(-1));
            }

            // The states of the sibling and of the child, or what stands for them if a row does not have one here.
            (Leaf Sibling, Leaf Child) Inputs()
            {
                var (begin, none) = isFew ? (w.Column(Made(Tree.UpFew, 2)), w.Column(Made(Tree.UpFew, 3))) : (Start(w, up), Start(w, up));
                var (left, below) = (w.Column(sibling), w.Column(child));
                return (w.If(IsRow(w, left), w.ColumnAtOrNothing(known, left), begin), w.If(IsRow(w, below), w.ColumnAtOrNothing(known, below), none));
            }
        }

        // Rows that chains go through.

        void DoMarks(KernelWriter w)
        {
            var (starts, marks) = (Made(Tree.Second), Of(Tree.Marked(n, false)));
            int Mark() => Made(Tree.MarkFew, 1);
            int Jump() => Made(Tree.MarkFew, 2);
            void ClimbFrom(Leaf isMarked, Func<Leaf> row, bool stopsAtMarks)
            {
                w.Require(isMarked);
                var (at, passed) = (w.Declare(w.ColumnAt(Link, row())), w.Declare(w.Int(0)));
                w.Repeat(() => w.Op(BinaryKind.And, IsRow(w, at), w.Op(BinaryKind.And, w.Op(BinaryKind.Less, passed, w.Int(Furthest)), w.Op(BinaryKind.Equal, w.ColumnAtOrNothing(stopsAtMarks ? marks : Flags, at), w.Int(0)))), () =>
                {
                    w.StoreAt([marks], [w.Int(1)], w.Keep(at));
                    if (stopsAtMarks) w.When(w.ColumnAt(Flags, w.Keep(at), Primitive.Bool), () => w.Assign(passed, w.Int(Furthest)));
                    w.Assign(at, w.ColumnAt(Link, w.Keep(at)));
                    w.Assign(passed, w.Op(BinaryKind.Add, passed, w.Int(1)));
                });
            }

            switch (number)
            {
                case Tree.Marks: w.Store(marks, w.Column(starts)); break;
                case Tree.MarkClimb: ClimbFrom(w.Column(starts, Primitive.Bool), () => w.Here, stopsAtMarks: true); break;
                case Tree.MarkFew:
                    w.Store(Mark(), w.ColumnAt(marks, w.Column(Ids)));
                    w.Store(Jump(), w.Column(WayLink));
                    break;
                case Tree.MarkJump:
                    w.Require(w.Op(BinaryKind.And, w.Column(Mark(), Primitive.Bool), IsRow(w, w.Column(Jump()))));
                    w.StoreAt([Mark()], [w.Int(1)], w.Column(Jump()));
                    break;
                case Tree.MarkNext: w.Store(Made(number), w.If(IsRow(w, w.Column(Jump())), w.ColumnAtOrNothing(Jump(), w.Column(Jump())), w.Int(-1))); break;
                case Tree.MarkPicked:
                    w.Require(w.Column(Mark(), Primitive.Bool));
                    w.StoreAt([marks], [w.Int(1)], w.Column(Ids));
                    break;
                case Tree.MarkWays: ClimbFrom(w.Column(Mark(), Primitive.Bool), () => w.Column(Ids), stopsAtMarks: false); break;
                case Tree.MarkSlowClimb: ClimbFrom(IsUnmarked(w), () => w.Here, stopsAtMarks: true); break;
                default: throw new NotSupportedException(number.ToString());
            }
        }
    }
}
