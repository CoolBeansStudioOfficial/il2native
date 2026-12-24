using Canopy.Compiler.Division;
using Canopy.Compiler.Plan;

namespace Canopy.Compiler.Rules;

// The bodies of the kernels of a repeat whose facts spread. See Spreading.cs.

/// <summary>A part of a body of such a repeat that goes over rows of its own.</summary>
/// <param name="Earlier">If it is there once for each part that earlier rules have made of a table, that table, and the rows are those of the part.</param>
[Fact(Combine.Any)] public readonly partial record struct SpreadPart(Ref<Partition> In, Label Body, int Part, Label Rows, Ref<Declared>? Earlier);

/// <summary>That a part of a body finds out whether a rule's row gives something.</summary>
/// <param name="Known">What it takes as known, a read of a fact or the scan of the facts.</param>
/// <param name="OnlyFinished">Whether it leaves out all that depends on growing facts.</param>
[Fact(Combine.Any)] public readonly partial record struct SpreadWalk(Ref<Partition> In, Label Body, int Part, Ref<Owner> Rule, Ref<Node>? Known, bool OnlyFinished);

/// <summary>Says what the kernels of such a repeat do.</summary>
[Stage(
    Reads = [
        typeof(SpreadRepeat), typeof(SpreadCommand), typeof(Awaiting), typeof(WaitsOn), typeof(LinksFacts), typeof(SpreadsFrom), typeof(GoesBack), typeof(MustWait), typeof(PlaceInRepeat), typeof(StaysOpen),
        typeof(LaidColumn), typeof(HasOwnReads), typeof(Keeps), typeof(GrownFact), typeof(GrownOf), typeof(StillGrows), typeof(Partition), typeof(Node), typeof(Inside), typeof(Owner), typeof(Together), typeof(Typed),
        typeof(Field), typeof(Declared), typeof(Name), typeof(byte), typeof(Slot)])]
public static class SpreadTelling
{
    // What a body computes of a node, by its role.
    const int Holds = 200, Initially = 201, Walked = 202, AtHand = 203, Key = 204, Value = 205, Looked = 206, IsOne = 207, Laid = 208;

    static Label Nowhere() => new(Parameter.RowNumber, 0, 0);

    static Mark Of(Ref<Node> node, int role) => new(node.Number, role);

    /// <summary>The value of a node, if it has one leaf.</summary>
    static Mark Test(Ref<Node> node) => new(node.Number, Marks.Test);

    static Mark Literal(int number) => new(Marks.Literal, number);

    static Mark Walks(Ref<Owner> rule) => new(rule.Root.Number, Walked);

    // Which parts find out whether a rule's row gives something.

    [Rule]
    static Facts<SpreadWalk> ForKeys(Table<SpreadCommand> all) =>
        from one in all.Rows
        where one.What == Spread.Keys
        from wait in one.Wait
        select new SpreadWalk(one.In.In, SpreadDividing.BodyOf(one), 0, wait.Wait.Rule, wait.IsLast ? wait.Wait.Read : null, !wait.IsLast);

    // The rows of the rule, and what its steps that do something to each row by itself mean.

    static bool IsTaken(Ref<SpreadWalk> walk, Ref<Node> asked) => !walk.OnlyFinished || !asked.StaysOpen;

    [Rule]
    static Facts<Binding> RowsScanned(Table<SpreadWalk> all) =>
        from one in all.Rows
        from source in one.Rule.SpreadsFrom
        where source.Kind == NodeKind.Scan
        from row in source.First
        select new Binding(one.In, one.Body, new Moment(one.Part, 0, 0), row, BoundAs.Row, null, Marks.Kernel(), Nowhere());

    [Rule]
    static Facts<Binding> RowsStored(Table<SpreadWalk> all, Table<SpreadsFrom> sources, Table<Keeps> kept) =>
        from one in all.Rows
        join source in sources.Rows on one.Rule equals source.Rule
        where source.From.Kind != NodeKind.Scan
        join variable in kept.Rows on source.From equals variable.Relation
        select new Binding(one.In, one.Body, new Moment(one.Part, 0, 0), variable.Variable, BoundAs.Kept, source.From, Marks.Kernel(), Nowhere());

    [Rule]
    static Facts<Binding> Lets(Table<SpreadWalk> all, Table<GoesBack> back) =>
        from one in all.Rows
        join step in back.Rows on one.Rule equals step.Rule
        where WaitFinding.IsStep(step.Relation) && step.Relation.Kind == NodeKind.Let
        from value in step.Relation.Third
        where IsTaken(one, value)
        from variable in step.Relation.Second
        select new Binding(one.In, one.Body, new Moment(one.Part, 0, 0), variable, BoundAs.Value, value, Marks.Kernel(), Nowhere());

    [Rule]
    static Facts<Binding> Presents(Table<SpreadWalk> all, Table<GoesBack> back) =>
        from one in all.Rows
        join step in back.Rows on one.Rule equals step.Rule
        where WaitFinding.IsStep(step.Relation) && step.Relation.Kind == NodeKind.Present
        from optional in step.Relation.Second
        where IsTaken(one, optional)
        from variable in step.Relation.Third
        select new Binding(one.In, one.Body, new Moment(one.Part, 0, 0), variable, BoundAs.Taken, optional, Marks.Kernel(), Nowhere());

    // What is known is taken as true. A scan of the facts needs no such thing.

    [Rule]
    static Facts<Happens> Assumed(Table<SpreadWalk> all) =>
        from one in all.Rows
        from known in one.Known
        where known.Kind == NodeKind.FactOf
        select new Happens(one.In, one.Body, new Moment(one.Part, 1, 0), Happening.Assume, 0, Nowhere(), Marks.Kernel(), Marks.Kernel(), Marks.Kernel(), known, null, Nowhere());

    // Whether the row gives something: it may have to be known to have the fact that it goes over, and then every condition on its way has to hold.

    static bool AsksForRow(Ref<SpreadWalk> walk, Ref<Node> source) =>
        source.Kind == NodeKind.Scan && source.GrownOf is not null && !(walk.Known is { } known && known == source) && !walk.OnlyFinished;

    [Rule]
    static Facts<Reckoning> Had(Table<SpreadWalk> all) =>
        from one in all.Rows
        from source in one.Rule.SpreadsFrom
        where AsksForRow(one, source)
        from fact in source.GrownOf
        select new Reckoning(one.In, one.Body, Of(one.Rule.Root, Initially), Reckoned.Bit, 0, Spread.BitsOf(fact.Number), Nowhere(), null, Of(one.Rule.Root, AtHand), Marks.Kernel(), Marks.Kernel());

    [Rule]
    static Facts<Reckoning> Where(Table<SpreadWalk> all) =>
        from one in all.Rows
        select new Reckoning(one.In, one.Body, Of(one.Rule.Root, AtHand), Reckoned.Here, 0, Nowhere(), Nowhere(), null, Marks.Kernel(), Marks.Kernel(), Marks.Kernel());

    [Rule]
    static Facts<Reckoning> Anyway(Table<SpreadWalk> all) =>
        from one in all.Rows
        from source in one.Rule.SpreadsFrom
        where !AsksForRow(one, source)
        select new Reckoning(one.In, one.Body, Of(one.Rule.Root, Initially), Reckoned.True, 0, Nowhere(), Nowhere(), null, Marks.Kernel(), Marks.Kernel(), Marks.Kernel());

    static Mark Before(Ref<Owner> rule, Ref<Node> input) => WaitFinding.IsStep(input) ? Of(input, Holds) : Of(rule.Root, Initially);

    static bool Tests(Ref<SpreadWalk> walk, Ref<Node> step) => step.Kind is NodeKind.Filter or NodeKind.Present && step.Second is { } asked && IsTaken(walk, asked);

    [Rule]
    static Facts<Reckoning> Asked(Table<SpreadWalk> all, Table<GoesBack> back) =>
        from one in all.Rows
        join step in back.Rows on one.Rule equals step.Rule
        where WaitFinding.IsStep(step.Relation) && Tests(one, step.Relation)
        from input in step.Relation.First
        from asked in step.Relation.Second
        select new Reckoning(
            one.In, one.Body, Of(step.Relation, Holds), Reckoned.Operation, (int)BinaryKind.And, Nowhere(), Nowhere(), null, Before(one.Rule, input), Test(asked), Marks.Kernel());

    [Rule]
    static Facts<Reckoning> Conditions(Table<SpreadWalk> all, Table<GoesBack> back) =>
        from one in all.Rows
        join step in back.Rows on one.Rule equals step.Rule
        where WaitFinding.IsStep(step.Relation) && Tests(one, step.Relation)
        from asked in step.Relation.Second
        select new Reckoning(one.In, one.Body, Test(asked), Reckoned.Leaf, 0, Nowhere(), Nowhere(), asked, Marks.Kernel(), Marks.Kernel(), Marks.Kernel());

    [Rule]
    static Facts<Reckoning> NotAsked(Table<SpreadWalk> all, Table<GoesBack> back) =>
        from one in all.Rows
        join step in back.Rows on one.Rule equals step.Rule
        where WaitFinding.IsStep(step.Relation) && !Tests(one, step.Relation)
        from input in step.Relation.First
        select new Reckoning(one.In, one.Body, Of(step.Relation, Holds), Reckoned.Same, 0, Nowhere(), Nowhere(), null, Before(one.Rule, input), Marks.Kernel(), Marks.Kernel());

    [Rule]
    static Facts<Reckoning> Gives(Table<SpreadWalk> all) =>
        from one in all.Rows
        from rows in one.Rule.Root.First
        select new Reckoning(one.In, one.Body, Walks(one.Rule), Reckoned.Same, 0, Nowhere(), Nowhere(), null, Before(one.Rule, rows), Marks.Kernel(), Marks.Kernel());

    // For each rule that waits: the row that it waits for, and what it marks at once if that is known. Without a row both are -1.

    [Rule]
    static Facts<Reckoning> Waited(Table<SpreadCommand> all) =>
        from one in all.Rows
        where one.What == Spread.Keys
        from wait in one.Wait
        where !wait.IsOwn
        from row in wait.Wait.Read.First
        select new Reckoning(one.In.In, SpreadDividing.BodyOf(one), Of(wait.Wait.Read, Key), Reckoned.Choice, 0, Nowhere(), Nowhere(), null, Walks(wait.Wait.Rule), Test(row), Literal(-1));

    [Rule]
    static Facts<Reckoning> WaitedRow(Table<SpreadCommand> all) =>
        from one in all.Rows
        where one.What == Spread.Keys
        from wait in one.Wait
        where !wait.IsOwn
        from row in wait.Wait.Read.First
        select new Reckoning(one.In.In, SpreadDividing.BodyOf(one), Test(row), Reckoned.Leaf, 0, Nowhere(), Nowhere(), row, Marks.Kernel(), Marks.Kernel(), Marks.Kernel());

    [Rule]
    static Facts<Happens> GivesWaited(Table<SpreadCommand> all) =>
        from one in all.Rows
        where one.What == Spread.Keys
        from wait in one.Wait
        where !wait.IsOwn
        select new Happens(
            one.In.In, SpreadDividing.BodyOf(one), new Moment(0, 2, 0), Happening.Give, 0, Nowhere(), Of(wait.Wait.Read, Key), Marks.Kernel(), Marks.Kernel(), null, null, Nowhere());

    [Rule]
    static Facts<Reckoning> MarkedRow(Table<SpreadCommand> all, Table<Inside> parts) =>
        from one in all.Rows
        where one.What == Spread.Keys
        from wait in one.Wait
        where wait.IsLast
        from output in wait.Wait.Rule.Root.Second
        join part in parts.Rows on output equals part.Of
        where part.Place == 0
        select new Reckoning(one.In.In, SpreadDividing.BodyOf(one), Test(part.Part), Reckoned.Leaf, 0, Nowhere(), Nowhere(), part.Part, Marks.Kernel(), Marks.Kernel(), Marks.Kernel());

    [Rule]
    static Facts<Reckoning> Marked(Table<SpreadCommand> all, Table<Inside> parts) =>
        from one in all.Rows
        where one.What == Spread.Keys
        from wait in one.Wait
        where wait.IsLast
        from output in wait.Wait.Rule.Root.Second
        join part in parts.Rows on output equals part.Of
        where part.Place == 0
        select new Reckoning(one.In.In, SpreadDividing.BodyOf(one), Of(wait.Wait.Read, Value), Reckoned.Choice, 0, Nowhere(), Nowhere(), null, Walks(wait.Wait.Rule), Test(part.Part), Literal(-1));

    [Rule]
    static Facts<Happens> GivesMarked(Table<SpreadCommand> all) =>
        from one in all.Rows
        where one.What == Spread.Keys
        from wait in one.Wait
        where wait.IsLast
        select new Happens(
            one.In.In, SpreadDividing.BodyOf(one), new Moment(0, 2, 1), Happening.Give, 0, Nowhere(), Of(wait.Wait.Read, Value), Marks.Kernel(), Marks.Kernel(), null, null, Nowhere());

    // How many rows wait at all.

    [Rule]
    static Facts<Reckoning> WaitingFor(Table<SpreadCommand> all) =>
        from one in all.Rows
        where one.What == Spread.Waiting
        from wait in one.Wait
        select new Reckoning(
            one.In.In, SpreadDividing.BodyOf(one), Of(wait.Wait.Read, Looked), Reckoned.Column, 0, Spread.KeyOf(one.Of), Nowhere(), null, Marks.Kernel(), Marks.Kernel(), Marks.Kernel());

    [Rule]
    static Facts<Reckoning> Waits(Table<SpreadCommand> all) =>
        from one in all.Rows
        where one.What == Spread.Waiting
        from wait in one.Wait
        select new Reckoning(
            one.In.In, SpreadDividing.BodyOf(one), Of(wait.Wait.Read, IsOne), Reckoned.IsRow, 0, Nowhere(), Nowhere(), null, Of(wait.Wait.Read, Looked), Marks.Kernel(), Marks.Kernel());

    [Rule]
    static Facts<Happens> CountsWaiting(Table<SpreadCommand> all) =>
        from one in all.Rows
        where one.What == Spread.Waiting
        from wait in one.Wait
        let body = SpreadDividing.BodyOf(one)
        select new Happens(
            one.In.In, body, new Moment(0, 2, 0), Happening.Count, 0, new Label(Parameter.CountNumbers, body.Of, 0), Of(wait.Wait.Read, IsOne), Marks.Kernel(), Marks.Kernel(), null, null, Nowhere());

    [Rule]
    static Facts<SpreadPart> WaitingRows(Table<SpreadCommand> all) =>
        from one in all.Rows
        where one.What == Spread.Waiting
        from wait in one.Wait
        select new SpreadPart(one.In.In, SpreadDividing.BodyOf(one), 0, SpreadDividing.RowsOf(wait.Wait.Rule), null);

    // What a kernel reads of its rows is laid out in the order in which they are visited.

    [Rule]
    static Facts<Binding> Visited(Table<SpreadCommand> all, Table<LaidColumn> laid) =>
        from one in all.Rows
        where one.What == Spread.Laid
        from wait in one.Wait
        join column in laid.Rows on wait.Wait.Rule equals column.Rule
        from row in column.Column.First
        select new Binding(one.In.In, SpreadDividing.BodyOf(one), new Moment(0, 0, 0), row, BoundAs.Read, null, Marks.Kernel(), Spread.MembersOf(one.Of));

    [Rule]
    static Facts<Reckoning> Read(Table<SpreadCommand> all, Table<LaidColumn> laid) =>
        from one in all.Rows
        where one.What == Spread.Laid
        from wait in one.Wait
        join column in laid.Rows on wait.Wait.Rule equals column.Rule
        select new Reckoning(one.In.In, SpreadDividing.BodyOf(one), Of(column.Column, Laid), Reckoned.Under, 0, Nowhere(), Nowhere(), column.Column, Marks.Kernel(), Marks.Kernel(), Marks.Kernel());

    [Rule]
    static Facts<Happens> Lays(Table<SpreadCommand> all, Table<LaidColumn> laid) =>
        from one in all.Rows
        where one.What == Spread.Laid
        from wait in one.Wait
        join column in laid.Rows on wait.Wait.Rule equals column.Rule
        select new Happens(
            one.In.In, SpreadDividing.BodyOf(one), new Moment(0, 2, column.Place), Happening.PutAll, 0, Spread.LaidOut(one.Of, column.Place, 0), Of(column.Column, Laid), Marks.Kernel(), Marks.Kernel(), null, null, Nowhere());

    // The best values of a fact go from their words to the table that is left.

    static Mark Listed(Ref<GrownFact> fact) => new(Marks.OfSpread, fact.Number);

    [Rule]
    static Facts<Reckoning> Index(Table<SpreadCommand> all) =>
        from one in all.Rows
        where one.What == Spread.Given
        from fact in one.Fact
        select new Reckoning(one.In.In, SpreadDividing.BodyOf(one), Listed(fact), Reckoned.Column, 0, Spread.IndexOf(fact.Number), Nowhere(), null, Marks.Kernel(), Marks.Kernel(), Marks.Kernel());

    [Rule]
    static Facts<Happens> Best(Table<SpreadCommand> all) =>
        from one in all.Rows
        where one.What == Spread.Given
        from fact in one.Fact
        select new Happens(
            one.In.In, SpreadDividing.BodyOf(one), new Moment(0, 2, 0), Happening.GiveBest, 0, Spread.ValuesOf(fact.Number), Listed(fact), Marks.Kernel(), Marks.Kernel(), null, fact.Fact.Columns.At(fact.Fact.Keys), Nowhere());
}
