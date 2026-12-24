using Canopy.Compiler.Plan;
using CommandKind = Canopy.Compiler.Rules.CommandKind;

namespace Canopy.Compiler.Division;

/// <summary>
/// Merged kernels. Steps that look at one row after another become one loop, with a loop inside it wherever a row meets
/// several others. Nothing that passes between them is stored. A kernel ends only at a sort, a total or a tree, which need
/// all of their input. On a graphics card it also ends where rows meet different numbers of others, because threads that
/// run together must have the same amount of work.
/// </summary>
sealed partial class Divider
{
    /// <summary>Whether steps are merged. Without that, each step is a kernel of its own, for debugging and comparison.</summary>
    bool isMerged;

    /// <summary>One step inside a merged kernel.</summary>
    /// <param name="Run">Writes the step, which may go on to the next row.</param>
    /// <param name="Define">Only gives its variables their meaning, without dropping rows.</param>
    /// <param name="Goes">In place of both: how it goes over other rows.</param>
    sealed record Step(Action<KernelWriter>? Run, Action<KernelWriter>? Define, Goes? Goes = null)
    {
        public Step(Goes goes) : this(null, null, goes)
        {
        }
    }

    /// <summary>How a step goes over other rows for each row.</summary>
    /// <param name="Range">The first of them and how many there are, if they are next to each other.</param>
    /// <param name="Walk">Otherwise begins a loop that finds one after another.</param>
    /// <param name="Enter">What happens to each of them. It may go on to the next row.</param>
    /// <param name="Define">Only gives variables their meaning.</param>
    /// <param name="First">For what is found one after another: the first one, or a negative number, without a loop.</param>
    /// <param name="Next">The column that says which one is after each.</param>
    sealed record Goes(
        Func<KernelWriter, (Leaf Start, Leaf Count)>? Range, Func<KernelWriter, Leaf>? Walk, Action<KernelWriter, Leaf> Enter, Action<KernelWriter, Leaf> Define,
        Func<KernelWriter, Leaf>? First = null, int Next = -1);

    /// <summary>The rows a merged kernel goes over, and what it does with each.</summary>
    /// <param name="Variables">Those that the steps define.</param>
    sealed record Route(Frame From, List<Step> Steps, List<Local> Variables);

    /// <summary>Rows that others look up by a key.</summary>
    /// <param name="Steps">What happens to a row that was found. None of it goes over other rows.</param>
    /// <param name="Words">What their keys are, or none if a bucket itself has them.</param>
    /// <param name="Start">If the rows of each bucket are next to each other: where they begin in <paramref name="Members"/>.</param>
    sealed record Side(Route Route, IReadOnlyList<int> Words, int Heads, int Next, int Start = -1, int Members = -1);

    /// <summary>One way to begin a rule in a round: with something new, and the rows it concerns.</summary>
    /// <param name="Leaf">The part of the rule's rows that gives only those, or null to go over everything.</param>
    /// <param name="Fact">The fact that is new, or null with everything.</param>
    /// <param name="Member">The step that goes over a growing set, if only its new members count.</param>
    sealed record Drive(Relation? Leaf, Func<Route> Begin, string? Fact, Members? Member = null, Action<KernelWriter, Local>? DefineMember = null);

    /// <summary>The facts of the repeat being divided.</summary>
    Dictionary<string, Growing> repeating = [];

    /// <summary>The commands before the loop being divided.</summary>
    List<MadeCommand>? outside;

    Drive? drive;
    readonly List<(Relation Relation, Seq<Expr> Keys, Side Side)> sides = [];
    readonly Dictionary<(Relation, Expr), (int Start, int Members)> concerned = [];
    readonly Dictionary<(Relation, Expr), (int Word, int Heads, int Next)> concernedGrowing = [];

    /// <summary>Whether a relation is steps that can be merged, and not only names for values.</summary>
    static bool IsRoute(Relation relation) => relation switch
    {
        Let let => IsRoute(let.Input),
        Filter or Present or Plan.Expand or Members or Join or Exists or Fewer => true,
        _ => false,
    };

    /// <summary>Adds commands before the loop being divided, if there is one. They must not depend on its rounds.</summary>
    T Before<T>(Func<T> add)
    {
        if (outside is null) return add();
        var (inside, before) = (commands, outside);
        (commands, outside) = (before, null);
        var result = add();
        (commands, outside) = (inside, before);
        return result;
    }

    bool Contains(Relation relation, Relation part) => Nodes.All(relation).Any(n => ReferenceEquals(n, part));

    /// <summary>What a relation does with each row of its input.</summary>
    static Step StepOf(Relation relation)
    {
        switch (relation)
        {
            case Filter filter: return new(w => w.Require(w.Evaluate(filter.Condition).Only), _ => { });

            case Let let:
                void Name(KernelWriter w) => w.DefineLater(let.Variable.Id, let.Value);
                return new(Name, Name);

            case Present present:
                Value Define(KernelWriter w)
                {
                    var optional = w.Evaluate(present.Optional);
                    w.Define(present.Value.Id, optional.Part(1, present.Value.Type, optional.Leaves.Count - 1));
                    return optional;
                }

                return new(w => w.Require(Define(w).Leaves[0]), w => Define(w));

            case Expand expand:
                void Row(KernelWriter w, Leaf row) => w.Define(expand.Row.Id, new(expand.Row.Type, [row]));
                return new(new Goes(w => w.Evaluate(expand.Range).Leaves is var range ? (range[0], range[1]) : default, null, Row, Row));

            default: throw new NotSupportedException(relation.GetType().Name);
        }
    }

    Route RouteOf(Relation relation, HashSet<int> needed)
    {
        if (drive?.Leaf is { } leaf && ReferenceEquals(leaf, relation)) return drive.Begin();
        if (ready.TryGetValue(relation, out var known)) return new(known, [], []);
        switch (relation)
        {
            case Filter filter:
            {
                var route = RouteOf(filter.Input, With(needed, filter.Condition));
                route.Steps.Add(StepOf(filter));
                return route;
            }

            case Let let:
            {
                var route = RouteOf(let.Input, With(needed, let.Value));
                route.Steps.Add(StepOf(let));
                route.Variables.Add(let.Variable);
                return route;
            }

            case Present present:
            {
                var route = RouteOf(present.Input, With(needed, present.Optional));
                route.Steps.Add(StepOf(present));
                route.Variables.Add(present.Value);
                return route;
            }

            case Expand expand:
            {
                var route = RouteOf(expand.Input, With(needed, expand.Range));
                route.Steps.Add(StepOf(expand));
                route.Variables.Add(expand.Row);
                return route;
            }

            case Members members:
            {
                var route = RouteOf(members.Input, With(needed, members.Set));
                if (drive is { DefineMember: { } define } && ReferenceEquals(drive.Member, members)) route.Steps.Add(new(w => define(w, members.Member), w => define(w, members.Member)));
                else route.Steps.Add(new(GoOver(members)));
                route.Variables.Add(members.Member);
                return route;
            }

            case Join join:
            {
                // What is new drives, and looks the other side up.
                var isSwapped = drive?.Leaf is { } begin && Contains(join.Right, begin);
                var (driver, other) = isSwapped ? (join.Right, join.Left) : (join.Left, join.Right);
                var (driverKeys, otherKeys) = isSwapped ? (join.RightKeys, join.LeftKeys) : (join.LeftKeys, join.RightKeys);
                var route = RouteOf(driver, With(needed, [.. driverKeys]));
                if (InOrder(other, otherKeys, driverKeys, With(needed, [.. otherKeys])) is var (found, goes))
                {
                    route.Steps.Add(new(goes));
                    route.Variables.AddRange(found.Variables);
                    route.Variables.AddRange(found.From.Variables.Select(v => new Local(v.Value.Type, v.Key)));
                    return route;
                }

                var side = SideOf(other, otherKeys, With(needed, [.. otherKeys]));
                route.Steps.Add(new(Meets(side, driverKeys)));
                route.Variables.AddRange(side.Route.Variables);
                route.Variables.AddRange(side.Route.From.Variables.Select(v => new Local(v.Value.Type, v.Key)));
                return route;
            }

            case Exists exists:
            {
                var route = RouteOf(exists.Input, With(needed, [.. exists.Keys]));
                if (InOrder(exists.Other, exists.OtherKeys, exists.Keys, VariablesOf([exists.Other])) is { Route.Steps.Count: 0 } found)
                {
                    route.Steps.Add(HasSome(found.Goes));
                    return route;
                }

                route.Steps.Add(HasSome(SideOf(exists.Other, exists.OtherKeys, VariablesOf([exists.Other])), exists.Keys));
                return route;
            }

            case Fewer fewer:
            {
                var route = RouteOf(fewer.Input, With(needed, [.. fewer.OneKeys, .. fewer.TwoKeys]));
                var (one, two) = (CountOf(fewer.One, fewer.OneKeys, fewer.KeysOfOne), CountOf(fewer.Two, fewer.TwoKeys, fewer.KeysOfTwo));
                route.Steps.Add(HasFewer(fewer, one, two));
                return route;

                Func<KernelWriter, Leaf> CountOf(Relation other, Seq<Expr> keys, Seq<Expr> otherKeys)
                {
                    var used = With(needed, [.. otherKeys]);
                    if (InOrder(other, otherKeys, keys, used) is { } found) return w => found.Goes.Range!(w).Count;
                    return CountIn(SideOf(other, otherKeys, used), keys);
                }
            }

            default: return new(Rows(relation, needed), [], []);
        }
    }

    /// <summary>Goes over the rows of a side that have the same keys.</summary>
    static Goes Meets(Side side, Seq<Expr> keys)
    {
        void Attach(KernelWriter w, Leaf row, bool isRun)
        {
            if (isRun && side.Words.Count == 0) w.Require(w.HasKey(side.Start, side.Members, row, WordsOf(w, keys)));
            if (side.Start >= 0) row = w.RowOf(side.Start, side.Members, row);

            // A bucket has only rows that meet their conditions.
            if (isRun && side.Words.Count > 0)
            {
                var words = WordsOf(w, keys);
                for (var i = 0; i < words.Count; i++) w.Require(w.Op(BinaryKind.Equal, w.ColumnAt(side.Words[i], row), w.As(Primitive.I32, words[i])));
            }

            w.Attach(side.Route.From.Variables, row);
            foreach (var step in side.Route.Steps) (isRun && side.Start < 0 ? step.Run! : step.Define!)(w);
        }

        return new(
            side.Start < 0 ? null : w => BucketOf(w, side.Start, w.BucketIn(side.Start, WordsOf(w, keys), w.RowCount(side.Route.From.Rows))),
            side.Start >= 0 ? null : w => w.Along(side.Heads, side.Next, WordsOf(w, keys)),
            (w, row) => Attach(w, row, true), (w, row) => Attach(w, row, false), side.Start >= 0 ? null : w => w.FirstOf(side.Heads, WordsOf(w, keys)), side.Next);
    }

    static Step HasSome(Goes rows) => new(w => w.Require(w.Op(BinaryKind.Greater, rows.Range!(w).Count, w.Int(0))), _ => { });

    static Step HasSome(Side side, Seq<Expr> keys) => new(w =>
    {
        var words = WordsOf(w, keys);
        var (start, count) = BucketOf(w, side.Start, w.BucketIn(side.Start, words, w.RowCount(side.Route.From.Rows)));
        var (at, end, isThere) = (w.Declare(start), w.Keep(w.Op(BinaryKind.Add, start, count)), w.Declare(w.Bool(false)));
        w.Repeat(() => w.Op(BinaryKind.And, w.Op(BinaryKind.Less, at, end), w.Not(isThere)), () =>
        {
            if (side.Words.Count == 0) w.Assign(isThere, w.HasKey(side.Start, side.Members, at, words));
            else if (w.ColumnAt(side.Members, w.Keep(at)) is var row) w.Assign(isThere, words.Select((word, i) => w.Op(BinaryKind.Equal, w.ColumnAt(side.Words[i], row), w.As(Primitive.I32, word))).Aggregate((a, b) => w.Op(BinaryKind.And, a, b)));
            w.Assign(at, w.Op(BinaryKind.Add, at, w.Int(1)));
        });
        w.Require(isThere);
    }, _ => { });

    static Func<KernelWriter, Leaf> CountIn(Side side, Seq<Expr> keys) => w => BucketOf(w, side.Start, w.BucketIn(side.Start, WordsOf(w, keys), w.RowCount(side.Route.From.Rows))).Count;

    static Step HasFewer(Fewer fewer, Func<KernelWriter, Leaf> one, Func<KernelWriter, Leaf> two) =>
        new(w => w.Require(w.Op(fewer.IsFirst ? BinaryKind.LessOrEqual : BinaryKind.Greater, one(w), two(w))), _ => { });

    /// <summary>
    /// How to find rows of a fact by its first columns, in any order. Facts are kept in the order of their columns. So those
    /// about one row are next to each other, and among them the others are found by halves. Nothing is made for that but where
    /// the facts of each row begin. Null if the keys are not such columns.
    /// </summary>
    (Route Route, Goes Goes)? InOrder(Relation relation, Seq<Expr> keys, Seq<Expr> values, HashSet<int> needed)
    {
        var scan = relation;
        var isKnown = false;
        while (scan is Filter or Let or Present or Exists or Fewer)
        {
            // Where some of the rows are known already, their places are not those in the table.
            if ((isKnown |= ready.ContainsKey(scan)) && scan is not Let) return null;
            scan = scan switch { Filter filter => filter.Input, Let let => let.Input, Present present => present.Input, Exists exists => exists.Input, _ => ((Fewer)scan).Input };
        }

        if (scan is not Scan { Table: var name, Row: var row } || !layouts.Tables.TryGetValue(name, out var layout) || repeating.ContainsKey(name)) return null;
        if (layout.Table is not FactTable { Nesting: 0, Limit: 0 } fact || fact.Columns[0].Type is not RefType about || keys.Distinct().Count() != keys.Count) return null;
        if (keys.Count > KeysOf(fact)) return null;
        var order = OrderOf(fact, row, keys);
        if (order.Contains(-1)) return null;

        var begun = drive;
        drive = null;
        var route = RouteOf(relation, needed);
        drive = begun;
        if (layout.First < 0) Before(() => Begin(layout, layouts.Tables[about.Table].Rows));
        return (route, InOrder(layout, route, order, values));
    }

    /// <summary>The most columns by which rows of a fact can be found. All together there is one row for them.</summary>
    static int KeysOf(FactTable fact) => fact.Combine == Combining.Union ? fact.Columns.Count : fact.Keys;

    /// <summary>For each of the first columns of a fact, which of some keys it is, or -1.</summary>
    static List<int> OrderOf(FactTable fact, Local row, Seq<Expr> keys) =>
        [.. fact.Columns.Take(keys.Count).Select(c => keys.ToList().IndexOf(new ColumnOf(c.Type, row, fact.Name, c.Name)))];

    /// <summary>Goes over the rows of a fact that have some values in its first columns.</summary>
    static Goes InOrder(TableLayout layout, Route route, List<int> order, Seq<Expr> values)
    {
        var fact = (FactTable)layout.Table;
        void Attach(KernelWriter w, Leaf at, bool isRun)
        {
            w.Attach(route.From.Variables, at);
            foreach (var step in route.Steps) (isRun ? step.Run! : step.Define!)(w);
        }

        return new(w =>
        {
            var given = order.ConvertAll(i => w.Evaluate(values[i]));
            var (start, count) = (w.ColumnAtOrNothing(layout.First, given[0].Only), w.ColumnAtOrNothing(layout.Count, given[0].Only));
            return order.Count == 1 ? (start, count) : w.Among(start, count, [.. order.Skip(1).Select((_, i) => new Source(fact.Columns[i + 1].Type, layout.Columns[i + 1]))], [.. given.Skip(1)], isOne: order.Count == KeysOf(fact));
        }, null, (w, at) => Attach(w, at, true), (w, at) => Attach(w, at, false));
    }

    /// <summary>Finds where the facts about each row begin, and how many there are.</summary>
    int Begin(TableLayout layout, int places)
    {
        var key = layout.Columns[0][0];
        var (groups, start) = Groups([key], RowNumber, layout.Rows);
        var (row, count) = (Column(), Column());
        Apply(new(groups, NoVariables), [row, count], w =>
        {
            var begin = w.Column(start);
            w.Store(row, w.ColumnAt(key, begin));
            w.Store(count, w.Op(BinaryKind.Subtract, w.Column(start, after: 1), begin));
        });
        (layout.First, layout.Count) = (Column(), Column());
        Command(CommandKind.Scatter, row, start, groups, places, layout.First, 0);
        Command(CommandKind.Scatter, row, count, groups, places, layout.Count, 0);
        return groups;
    }

    static IReadOnlyList<Leaf> WordsOf(KernelWriter w, Seq<Expr> keys) => [.. keys.SelectMany(k => w.Words(w.Evaluate(k)))];

    static (Leaf Start, Leaf Count) BucketOf(KernelWriter w, int start, Leaf bucket)
    {
        var begin = w.ColumnAt(start, bucket);
        return (begin, w.Op(BinaryKind.Subtract, w.ColumnAt(start, w.Op(BinaryKind.Add, bucket, w.Int(1))), begin));
    }

    Goes GoOver(Members members)
    {
        var layout = layouts.Tables[SetOf(members.Set, members.Input)];
        var fact = (FactTable)layout.Table;
        var isList = layout.Next >= 0;
        var stored = layout.Columns[fact.Keys];

        // An unknown set has every row as a member.
        Leaf IsUnknown(KernelWriter w) => fact.Limit == 0 ? w.Bool(false) : w.Op(BinaryKind.Less, w.Evaluate(members.Set).Leaves[1], w.Int(0));
        var most = enough.TryGetValue(members.Member.Id, out var limit) ? limit : 0;
        Leaf Everything(KernelWriter w)
        {
            if (fact.Limit == 0 || members.Member.Type is not RefType row) return w.Int(0);
            var all = w.RowCount(layouts.Tables[row.Table].Rows);
            return most == 0 ? all : w.Op(BinaryKind.Min, all, w.Int(most));
        }

        void Define(KernelWriter w, Leaf row) => w.Define(members.Member.Id, fact.Limit == 0
            ? w.ReadAt(new(members.Member.Type, stored), row)
            : new(members.Member.Type, [w.If(IsUnknown(w), row, w.ColumnAtOrNothing(stored[0], row))]));
        return new(
            isList ? null : w =>
            {
                var (set, isUnknown) = (w.Evaluate(members.Set), IsUnknown(w));
                return (w.If(isUnknown, w.Int(0), set.Leaves[0]), w.If(isUnknown, Everything(w), set.Leaves[1]));
            },
            isList ? w => w.AlongSet(layout.Next, w.Evaluate(members.Set).Leaves[0], IsUnknown(w), Everything(w)) : null, Define, Define,
            isList && fact.Limit == 0 ? w => w.Evaluate(members.Set).Leaves[0] : null, layout.Next);
    }

    /// <summary>
    /// For members that are only put into a set with a limit: one more than the limit. So many of an unknown set are enough
    /// to make that set unknown too.
    /// </summary>
    readonly Dictionary<int, int> enough = [];

    void FindEnough(Rule step, FactTable fact)
    {
        enough.Clear();
        if (fact.Limit == 0 || ((Emit)step.Output).Columns[fact.Keys] is not Local member) return;
        if (Nodes.All(step.Rows).Concat(((Emit)step.Output).Columns.Take(fact.Keys).SelectMany(Nodes.All)).Count(n => member.Equals(n)) == 1
            && Nodes.All(step.Rows).OfType<Members>().Any(m => m.Member.Equals(member))) enough[member.Id] = fact.Limit + 1;
    }

    /// <summary>The fact that an expression's set belongs to.</summary>
    static string SetOf(Expr set, Relation rows) => set switch
    {
        FactOf fact => fact.Fact,
        Choose choose => SetOf(choose.IfTrue, rows),
        Local local when DefinitionOf(local.Id, rows) is { } definition => SetOf(definition, rows),
        ValueOf { Optional: Some some } => SetOf(some.Value, rows),
        _ => throw new NotSupportedException($"A set that {set.GetType().Name} gives."),
    };

    /// <summary>Makes rows findable by a key. In a repeat that is done once, and then only for rows that were added.</summary>
    Side SideOf(Relation relation, Seq<Expr> keys, HashSet<int> needed)
    {
        foreach (var known in sides)
            if (ReferenceEquals(known.Relation, relation) && known.Keys.Equals(keys))
                return known.Side;
        var isFixed = !Reads(relation, repeating);
        var side = isFixed ? Before(Make) : Make();
        sides.Add((relation, keys, side));
        return side;

        Side Make()
        {
            // The other side of a join never begins with something new.
            var begun = drive;
            drive = null;
            var route = RouteOf(relation, needed);
            if (route.Steps.Any(s => s.Goes is not null)) route = new(Rows(relation, needed), [], []);
            drive = begun;
            if (isFixed)
            {
                // The rows of a bucket are next to each other, so threads can share them out evenly. On the CPU the buckets are chosen when it runs.
                var stored = Enumerable.Range(0, keys.Sum(k => WordCount(k.Type))).Select(_ => Column()).ToList();
                var isPartial = route.Steps.Any(s => s.Run != s.Define);
                var (bucket, start, members) = (isGpu || isPartial ? Column() : -1, Column(), Column());
                void Store(KernelWriter w)
                {
                    var values = WordsOf(w, keys);
                    for (var i = 0; i < values.Count; i++) w.Store(stored[i], values[i]);
                    if (bucket >= 0) w.Store(bucket, isGpu ? w.Bucket(values, w.RowCount(route.From.Rows)) : w.Int(0));
                }

                if (isPartial) ApplyToSome(route.From, [bucket, .. stored], w => w.Store(bucket, w.Int(-1)), w =>
                {
                    foreach (var step in route.Steps) step.Run!(w);
                    Store(w);
                });
                else Apply(route.From, isGpu ? [.. stored, bucket] : stored, w =>
                {
                    foreach (var step in route.Steps) step.Define!(w);
                    Store(w);
                });
                if (isGpu)
                {
                    Command(CommandKind.Gather, bucket, RowNumber, route.From.Rows, route.From.Rows, start, members);
                    return new(route, stored, -1, -1, start, members);
                }

                cpu.Indexes.Add(start);
                Command(CommandKind.Lookup, bucket, stored, route.From.Rows, start, members);
                return new(route, [], -1, -1, start, members);
            }

            var (words, heads, next) = Chain(route.From, w =>
            {
                foreach (var step in route.Steps) step.Define!(w);
                return [.. keys.SelectMany(k => w.Words(w.Evaluate(k)))];
            }, keys.Sum(k => WordCount(k.Type)));
            return new(route, words, heads, next);
        }
    }

    /// <summary>Fills columns for rows that meet some conditions. The others get only what is stored at first.</summary>
    void ApplyToSome(Frame rows, IReadOnlyList<int> writes, Action<KernelWriter> atFirst, Action<KernelWriter> body)
    {
        void Bound(KernelWriter w)
        {
            w.Bind(rows.Variables);
            atFirst(w);
            body(w);
        }

        var (reads, looked) = isGpu ? card.AddStage(Bound, writes, rows.Rows) : cpu.Add(Bound, writes, isUpdate: true);
        Command(CommandKind.Apply, kernels++, rows.Rows, 1, reads, looked, writes);
    }

    (IReadOnlyList<int> Words, int Heads, int Next) Chain(Frame rows, Func<KernelWriter, IReadOnlyList<Leaf>> words, int count)
    {
        var columns = Enumerable.Range(0, count).Select(_ => Column()).ToList();
        var (heads, next) = (Column(), Column());
        IReadOnlyList<Leaf> Bound(KernelWriter w)
        {
            w.Bind(rows.Variables);
            return words(w);
        }

        if (flow is not null)
        {
            // Rows are put in as they come.
            flow.Values.First(f => f.Rows == rows.Rows).Indexes.Add(new(columns, heads, next, Bound));
            return (columns, heads, next);
        }

        var (reads, looked) = isGpu ? card.AddChain(Bound, columns, heads, next) : cpu.Add(w =>
        {
            var values = Bound(w);
            for (var i = 0; i < values.Count; i++) w.Store(columns[i], values[i]);
        }, columns);
        Command(CommandKind.Chain, kernels++, rows.Rows, reads, looked, columns, heads, next);
        return (columns, heads, next);
    }

    /// <summary>Runs a route as one kernel that makes some columns.</summary>
    /// <param name="changes">On the CPU, columns in which it changes something besides.</param>
    /// <param name="isSet">Whether a row that is made twice counts once.</param>
    int Make(Route route, IReadOnlyList<int> writes, Func<KernelWriter, IEnumerable<Leaf>> values, IReadOnlyList<int>? changes = null, bool isSet = false)
    {
        if (isGpu) return MakeInStages(route, writes, values);
        var made = Count();
        var (reads, looked) = cpu.AddStream(w =>
        {
            w.Bind(route.From.Variables);
            foreach (var step in route.Steps)
            {
                if (step.Goes is { } goes) goes.Enter(w, goes.Range is { } range ? range(w) is var (start, count) ? w.Over(start, count) : default : goes.Walk!(w));
                else step.Run!(w);
            }

            return [.. values(w)];
        }, writes, changes ?? []);
        Command(CommandKind.Produce, kernels++, route.From.Rows, reads, looked, made, writes, changes ?? [], isSet);
        return made;
    }

    /// <summary>
    /// The same for a graphics card. Wherever a row meets a range of others, a stage ends: totals of how many there are give
    /// each thread of the next stage one of them. A row is known by the one it came from, and what was computed of that is
    /// computed again. Only rows that must be found one after another are gone over by one thread.
    /// </summary>
    /// <param name="change">In place of values: what the last stage changes in columns that exist already. Nothing is counted then.</param>
    int MakeInStages(Route route, IReadOnlyList<int> writes, Func<KernelWriter, IEnumerable<Leaf>>? values, Action<KernelWriter>? change = null)
    {
        var (rows, first) = (route.From.Rows, 0);
        var stages = new List<(int Step, int Owner, int Member)>();
        var isEntered = true;
        for (var i = 0; i < route.Steps.Count; i++)
        {
            if (route.Steps[i].Goes is not { } goes) continue;
            var isLast = !route.Steps.Skip(i + 1).Any(s => s.Goes is not null);
            if (goes.Range is null && isLast) continue;
            var at = i;
            int member, owner;
            if (goes.Range is { } range)
            {
                var (start, count) = (Column(), Column());
                Stage(w => { Begin(w, at); w.StoreAt([start, count], range(w) is var (s, c) ? [s, c] : [], w.Current); }, [start, count]);
                (rows, owner, member) = Expand(start, count, rows);
            }
            else
            {
                (owner, member) = (Column(), Column());
                rows = Emplace(w =>
                {
                    Begin(w, at);
                    var row = goes.Walk!(w);
                    goes.Enter(w, row);
                    return [w.Current, row];
                }, [owner, member]);
            }

            stages.Add((i, owner, member));
            (first, isEntered) = (i + 1, goes.Range is null);
        }

        IReadOnlyList<Leaf> Finish(KernelWriter w)
        {
            Begin(w, route.Steps.Count);
            return [.. values!(w)];
        }

        if (change is not null)
        {
            var (read, counted) = card.AddStage(w => { Begin(w, route.Steps.Count); change(w); }, [], rows, writes, isShared: true);
            Command(CommandKind.Update, kernels++, rows, read, counted, writes);
            return -1;
        }

        var (leavesOut, goesOver) = card.IsPartial(w => Begin(w, route.Steps.Count));
        if (cuda is not null && leavesOut && !goesOver)
        {
            var made = Count();
            var (columns, counts) = cuda.AddCompact(Finish, writes, rows);
            Command(CommandKind.Compact, kernels++, rows, columns, counts, made, writes);
            return made;
        }

        if (leavesOut || goesOver) return Emplace(Finish, writes);
        var (reads, looked) = card.Add(w => w.StoreAt(writes, Finish(w), w.Current), writes, rows);
        Command(CommandKind.Apply, kernels++, rows, 1, reads, looked, writes);
        return rows;

        void Stage(Action<KernelWriter> body, IReadOnlyList<int> stored)
        {
            var (columns, counts) = card.AddStage(body, stored, rows);
            Command(CommandKind.Apply, kernels++, rows, 1, columns, counts, stored);
        }

        int Emplace(Func<KernelWriter, IReadOnlyList<Leaf>> body, IReadOnlyList<int> stored)
        {
            var (sizes, made) = (Column(), Count());
            var (counting, storing) = card.AddEmplace(body, stored, sizes, rows);
            if (cuda is not null)
            {
                // Its first kernel finds where the rows of each begin, and not only how many there are.
                Command(CommandKind.Emplace, kernels, rows, storing.Columns.With(counting.Columns), storing.Counts.With(counting.Counts), sizes, made, stored, true);
                kernels += 2;
                return made;
            }

            Command(CommandKind.Apply, kernels++, rows, 1, counting.Columns, counting.Counts, new List<int> { sizes });
            Command(CommandKind.Emplace, kernels++, rows, storing.Columns, storing.Counts, sizes, made, stored, false);
            return made;
        }

        // Finds the row that this one came from, and does the steps up to one.
        void Begin(KernelWriter w, int end)
        {
            w.Bind(route.From.Variables);
            var members = new Leaf[stages.Count];
            var row = w.Current;
            for (var s = stages.Count - 1; s >= 0; s--)
            {
                members[s] = w.ColumnAt(stages[s].Member, row);
                row = w.ColumnAt(stages[s].Owner, row);
            }

            if (stages.Count > 0) w.Origin = row;
            var stage = 0;
            for (var i = 0; i < end; i++)
            {
                var step = route.Steps[i];
                if (step.Goes is not { } goes)
                {
                    (i < first ? step.Define! : step.Run!)(w);
                    continue;
                }

                if (stage == stages.Count) goes.Enter(w, goes.Walk!(w));
                else if (stage == stages.Count - 1 && !isEntered) goes.Enter(w, members[stage]);
                else goes.Define(w, members[stage]);
                stage++;
            }
        }
    }

    Frame Merged(Relation relation, HashSet<int> needed)
    {
        var route = RouteOf(relation, needed);
        var kept = route.Variables.Concat(route.From.Variables.Select(v => new Local(v.Value.Type, v.Key))).Where(v => needed.Contains(v.Id)).Distinct().ToList();
        var columns = kept.Select(v => ColumnsFor(v.Type)).ToList();
        var sets = new string?[kept.Count];
        var rows = Make(route, [.. columns.SelectMany(c => c)], w => [.. kept.SelectMany((v, i) =>
        {
            var value = w.Evaluate(v);
            sets[i] = value.Set;
            return w.Parts(value);
        })]);
        return new(rows, kept.Select((v, i) => (v.Id, Source: new Source(v.Type, columns[i], sets[i]))).ToDictionary(v => v.Id, v => v.Source));
    }

    // Repeats.

    /// <summary>One way to begin for each place where a rule reads a growing fact.</summary>
    IReadOnlyList<Drive> DrivesOf(Rule step, IReadOnlyList<Relation> leaves)
    {
        var nodes = Nodes.All(step).ToList();
        var scans = nodes.OfType<Scan>().Where(s => repeating.ContainsKey(s.Table)).ToList();
        var drives = scans.ConvertAll(s => new Drive(s, () =>
            new(new(repeating[s.Table].New.Rows, new() { [s.Row.Id] = new(s.Row.Type, flow is null ? [repeating[s.Table].New.Place] : []) }), [], []), s.Table));
        foreach (var read in nodes.OfType<FactOf>().Where(f => repeating.ContainsKey(f.Fact)).Distinct())
        {
            var fact = repeating[read.Fact];
            var leaf = LeafOf(read.Row, step.Rows, leaves, scans);
            if (leaf is null) return [new(null, null!, null)];

            // A set that is only gone through gives nothing new but its new members.
            var going = nodes.OfType<Members>().Where(m => m.Set.Equals(read)).ToList();
            var isGoneThrough = fact.Fact.Combine == Combining.Union && fact.Fact.Limit == 0 && going.Count == 1
                && nodes.Count(n => n.Equals(read)) == 1;
            var columns = layouts.Tables[read.Fact].Columns;
            var from = isGoneThrough
                ? new Frame(fact.New.Rows, [])
                : new Frame(fact.Changed.Rows, []);
            drives.Add(new(
                leaf,
                () => Concerned(leaf, read.Row, step.Rows, from, w => flow is not null ? w.Column(columns[0][0]) : isGoneThrough ? w.ColumnAt(columns[0][0], w.Column(fact.New.Place)) : w.Column(fact.Changed.Row)),
                read.Fact,
                isGoneThrough ? going[0] : null,
                isGoneThrough ? (w, member) => w.Define(member.Id, flow is null ? w.ReadAt(new(member.Type, columns[fact.Fact.Keys]), w.Column(fact.New.Place)) : w.Read(new(member.Type, columns[fact.Fact.Keys]))) : null));
        }

        return drives;
    }

    /// <summary>Goes from rows of another table to the rows of a leaf that refer to them.</summary>
    Route Concerned(Relation leaf, Expr reference, Relation rows, Frame from, Func<KernelWriter, Leaf> target)
    {
        if (leaf is Scan scan && repeating.ContainsKey(scan.Table))
        {
            var row = new Dictionary<int, Source> { [scan.Row.Id] = new(scan.Row.Type, []) };
            if (reference is Local own && own.Equals(scan.Row))
                return new(from, [new(w => w.Attach(row, target(w)), w => w.Attach(row, target(w)))], [scan.Row]);

            if (!concernedGrowing.TryGetValue((leaf, reference), out var chain))
            {
                var (words, heads, next) = Chain(new(layouts.Tables[scan.Table].Rows, row), w =>
                {
                    DefineFor(w, reference, rows, row.Keys);
                    return [w.Evaluate(reference).Only];
                }, 1);
                concernedGrowing.Add((leaf, reference), chain = (words[0], heads, next));
            }

            return new(from, [new(new Goes(null, w => w.Along(chain.Heads, chain.Next, [target(w)]), (w, at) =>
            {
                w.Require(w.Op(BinaryKind.Equal, w.ColumnAt(chain.Word, at), target(w)));
                w.Attach(row, at);
            }, (w, at) => w.Attach(row, at), w => w.FirstOf(chain.Heads, [target(w)]), chain.Next))], [scan.Row]);
        }

        var all = ready[leaf];
        if (!concerned.TryGetValue((leaf, reference), out var lists))
            concerned.Add((leaf, reference), lists = Before(() =>
            {
                var key = Column();
                Apply(all, [key], w =>
                {
                    // A reference that is missing may be anything here. The rule itself will drop its row.
                    DefineFor(w, reference, rows, all.Variables.Keys);
                    w.Store(key, w.Evaluate(reference).Only);
                });
                var (start, members) = (Column(), Column());
                Command(CommandKind.Gather, key, RowNumber, all.Rows, layouts.Tables[((RefType)reference.Type).Table].Rows, start, members);
                return (start, members);
            }));
        void Attach(KernelWriter w, Leaf row) => w.Attach(all.Variables, w.ColumnAt(lists.Members, row));
        return new(from, [new(new Goes(w => BucketOf(w, lists.Start, target(w)), null, Attach, Attach))], [.. all.Variables.Select(v => new Local(v.Value.Type, v.Key))]);
    }

    /// <summary>Defines what an expression needs besides the variables that are there.</summary>
    static void DefineFor(KernelWriter w, Expr value, Relation rows, IEnumerable<int> there)
    {
        foreach (var variable in VariablesOf([value]))
        {
            if (there.Contains(variable) || DefinitionOf(variable, rows) is not { } definition) continue;
            DefineFor(w, definition, rows, there);
            w.DefineLater(variable, definition);
        }
    }

    /// <summary>The one leaf, finished or growing, that decides a value which never changes. Null if there is none.</summary>
    Relation? LeafOf(Expr value, Relation rows, IReadOnlyList<Relation> leaves, IReadOnlyList<Scan> scans)
    {
        foreach (var node in Nodes.All(value))
        {
            if (node is FactOf fact && repeating.ContainsKey(fact.Fact)) return null;
            if (node is ColumnOf column && repeating.TryGetValue(column.Table, out var growing)
                && growing.Fact.HasValue && growing.Fact.Combine != Combining.Only && column.Name == growing.Fact.Columns[growing.Fact.Keys].Name) return null;
        }

        Relation? found = null;
        foreach (var variable in VariablesOf([value]))
        {
            var leaf = leaves.FirstOrDefault(l => ready[l].Variables.ContainsKey(variable))
                ?? scans.FirstOrDefault(s => s.Row.Id == variable)
                ?? (DefinitionOf(variable, rows) is { } definition ? LeafOf(definition, rows, leaves, scans) : null);
            if (leaf is null || (found is not null && !ReferenceEquals(found, leaf))) return null;
            found = leaf;
        }

        return found;
    }
}
