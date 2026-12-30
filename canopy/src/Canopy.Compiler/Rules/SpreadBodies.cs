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
/// <param name="Counts">Whether it goes over all rows of a rule that waits, not only over those whose facts are new, so that it has to ask for these.</param>
[Fact(Combine.Any)] public readonly partial record struct SpreadWalk(Ref<Partition> In, Label Body, int Part, Ref<Owner> Rule, Ref<Node>? Known, bool OnlyFinished, bool Counts);

/// <summary>That a part of a body marks what a rule's row gives, if it gives something.</summary>
[Fact(Combine.Any)] public readonly partial record struct SpreadEmit(Ref<Partition> In, Label Body, int Part, Ref<Owner> Rule, bool IsStart);

/// <summary>Rows that wait for a fact while it spreads, for whoever records the kernels.</summary>
/// <param name="Step">The number of the repeat among the steps of the plan.</param>
/// <param name="Rule">The place of their rule among those of the repeat.</param>
/// <param name="Start">Where those that wait for each row begin, their numbers, and the bits that they mark at once. <see cref="Parameter.Never"/> where there is none.</param>
[Fact(Combine.Any)] public readonly partial record struct SpreadUse(
    Ref<Partition> In, int Step, Ref<GrownFact> Fact, int Rule, Ref<Node> Read, Label Start, Label Members, Label Target, bool IsOnlyWait);

/// <summary>A fact of a repeat whose facts spread.</summary>
[Fact(Combine.Any)] public readonly partial record struct SpreadOf(Ref<SpreadRepeat> In, Ref<GrownFact> Fact);

[Fact(Combine.Any)] public readonly partial record struct HasWaiters(Ref<SpreadOf> Of);

[Fact(Combine.Sum)] public readonly partial record struct SpreadFactsUpTo(Ref<SpreadOf> Of, long Number);

/// <summary>
/// The number that the kernels of the step have for a fact. Those that something waits for come first, so their numbers are those of parts.
/// </summary>
/// <param name="Fact">The number of the fact among all that grow.</param>
/// <param name="IsLeast">Whether the smallest value is the best.</param>
[Fact(Combine.Any)] public readonly partial record struct SpreadNumbered(Ref<Partition> In, int Step, int Fact, int Number, bool IsAwaited, bool IsLeast);

/// <summary>A value of a rule that says what it does to the one that is waited for on its way: that one, and all that is made of it.</summary>
[Fact(Combine.Any)] public readonly partial record struct SpreadChange(Ref<Node> Value);

/// <summary>That a value is the one that is waited for, as it is.</summary>
[Fact(Combine.Any)] public readonly partial record struct IsKeptAsItIs(Ref<Node> Value);

/// <summary>Finds the values through which what is waited for comes to what a link gives.</summary>
[Repeat(BoundedBy = "how deep expressions are nested and variables follow each other")]
static class FollowingChanges
{
    [Rule]
    static Facts<SpreadChange> Given(Table<LinksFacts> links, Table<Inside> parts) =>
        from link in links.Rows
        where link.IsPassing && WaitFinding.HasValue(link.Wait.Wait.Gives)
        from output in link.Wait.Wait.Rule.Root.Second
        join part in parts.Rows on output equals part.Of
        where part.Place == 1
        select new SpreadChange(part.Part);

    [Rule]
    static Facts<SpreadChange> Inside(Table<SpreadChange> all) =>
        from one in all.Rows where one.Value.StaysOpen && one.Value.Kind is NodeKind.ValueOf or NodeKind.Some from value in one.Value.First select new SpreadChange(value);

    [Rule]
    static Facts<SpreadChange> Left(Table<SpreadChange> all) =>
        from one in all.Rows where one.Value.StaysOpen && one.Value.Kind == NodeKind.Binary from left in one.Value.First where left.StaysOpen select new SpreadChange(left);

    [Rule]
    static Facts<SpreadChange> Right(Table<SpreadChange> all) =>
        from one in all.Rows
        where one.Value.StaysOpen && one.Value.Kind == NodeKind.Binary
        from left in one.Value.First
        where !left.StaysOpen
        from right in one.Value.Second
        select new SpreadChange(right);

    [Rule]
    static Facts<SpreadChange> Named(Table<SpreadChange> all, Table<Node> nodes) =>
        from one in all.Rows join node in nodes.Rows on one.Value equals node.Second where node.Kind == NodeKind.Let from value in node.Third select new SpreadChange(value);

    [Rule]
    static Facts<SpreadChange> Taken(Table<SpreadChange> all, Table<Node> nodes) =>
        from one in all.Rows join node in nodes.Rows on one.Value equals node.Third where node.Kind == NodeKind.Present from optional in node.Second select new SpreadChange(optional);
}

[Repeat(BoundedBy = "how deep expressions are nested and variables follow each other")]
static class KeepingAsItIs
{
    [Rule]
    static Facts<IsKeptAsItIs> Itself(Table<SpreadChange> all) =>
        from one in all.Rows where one.Value.StaysOpen && one.Value.Kind is NodeKind.FactOf or NodeKind.ColumnOf select new IsKeptAsItIs(one.Value);

    [Rule] static Facts<IsKeptAsItIs> ByName(Table<Node> nodes) => from node in nodes.Rows where node.Kind == NodeKind.Let && node.Third is { } value && value.IsKeptAsItIs from variable in node.Second select new IsKeptAsItIs(variable);

    [Rule] static Facts<IsKeptAsItIs> Inside(Table<Node> nodes) => from node in nodes.Rows where node.Kind == NodeKind.Present && node.Second is { } optional && optional.IsKeptAsItIs from variable in node.Third select new IsKeptAsItIs(variable);

    [Rule] static Facts<IsKeptAsItIs> Wrapped(Table<Node> nodes) => from node in nodes.Rows where node.Kind is NodeKind.ValueOf or NodeKind.Some && node.First is { } value && value.IsKeptAsItIs select new IsKeptAsItIs(node);
}

/// <summary>Says what the kernels of such a repeat do.</summary>
[Stage(
    Reads = [
        typeof(SpreadRepeat), typeof(SpreadCommand), typeof(Awaiting), typeof(WaitsOn), typeof(LinksFacts), typeof(SpreadsFrom), typeof(GoesBack), typeof(MustWait), typeof(IsSwept), typeof(WaitsIn), typeof(PlaceInRepeat), typeof(StaysOpen),
        typeof(LaidColumn), typeof(HasLaid), typeof(Keeps), typeof(GrownFact), typeof(GrownOf), typeof(StillGrows), typeof(JoinWait), typeof(KeyAt), typeof(Partition), typeof(Node), typeof(Inside), typeof(Owner), typeof(Together), typeof(Typed),
        typeof(Field), typeof(Declared), typeof(Name), typeof(byte), typeof(Slot)],
    Rules = [typeof(FollowingChanges), typeof(KeepingAsItIs)])]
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
        select new SpreadWalk(one.In.In, SpreadDividing.BodyOf(one), 0, wait.Wait.Rule, wait.IsLast ? wait.Wait.Read : null, !wait.IsLast, false);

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

    // A join that waits has no rows of its own: the row of the fact that it goes over is the one that it looks for.

    [Rule]
    static Facts<Binding> JoinedRow(Table<SpreadWalk> all) =>
        from one in all.Rows
        where !one.OnlyFinished
        from scan in one.Rule.JoinWait
        from row in scan.First
        from key in scan.KeyAt
        select new Binding(one.In, one.Body, new Moment(one.Part, 0, 1), row, BoundAs.Row, null, Test(key), Nowhere());

    [Rule]
    static Facts<Reckoning> JoinedKey(Table<SpreadWalk> all) =>
        from one in all.Rows
        where !one.OnlyFinished
        from scan in one.Rule.JoinWait
        from key in scan.KeyAt
        select new Reckoning(one.In, one.Body, Test(key), Reckoned.Leaf, 0, Nowhere(), Nowhere(), key, Marks.Kernel(), Marks.Kernel(), Marks.Kernel());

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

    // To count what a rule that joins has made, and where it goes over its rows again, it is asked whether the row that is looked for has the fact.
    [Rule]
    static Facts<Reckoning> HadJoined(Table<SpreadWalk> all) =>
        from one in all.Rows
        where one.Counts
        from scan in one.Rule.JoinWait
        from key in scan.KeyAt
        from fact in scan.GrownOf
        select new Reckoning(one.In, one.Body, Of(one.Rule.Root, Initially), Reckoned.Bit, 0, Spread.BitsOf(fact.Number), Nowhere(), null, Test(key), Marks.Kernel(), Marks.Kernel());

    [Rule]
    static Facts<Reckoning> Where(Table<SpreadWalk> all) =>
        from one in all.Rows
        select new Reckoning(one.In, one.Body, Of(one.Rule.Root, AtHand), Reckoned.Here, 0, Nowhere(), Nowhere(), null, Marks.Kernel(), Marks.Kernel(), Marks.Kernel());

    [Rule]
    static Facts<Reckoning> Anyway(Table<SpreadWalk> all) =>
        from one in all.Rows
        from source in one.Rule.SpreadsFrom
        where !AsksForRow(one, source) && !(one.Counts && one.Rule.JoinWait is not null)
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
        from row in wait.Wait.Read.KeyAt
        select new Reckoning(one.In.In, SpreadDividing.BodyOf(one), Of(wait.Wait.Read, Key), Reckoned.Choice, 0, Nowhere(), Nowhere(), null, Walks(wait.Wait.Rule), Test(row), Literal(-1));

    [Rule]
    static Facts<Reckoning> WaitedRow(Table<SpreadCommand> all) =>
        from one in all.Rows
        where one.What == Spread.Keys
        from wait in one.Wait
        where !wait.IsOwn
        from row in wait.Wait.Read.KeyAt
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
        where !WaitFinding.IsListsNumber(wait.Wait, column.Column) && Spread.Lays(one, column.Place)
        from row in column.Column.First
        select new Binding(one.In.In, SpreadDividing.BodyOf(one), new Moment(0, 0, 0), row, BoundAs.Read, null, Marks.Kernel(), Spread.MembersOf(one.Of));

    [Rule]
    static Facts<Reckoning> Read(Table<SpreadCommand> all, Table<LaidColumn> laid) =>
        from one in all.Rows
        where one.What == Spread.Laid
        from wait in one.Wait
        join column in laid.Rows on wait.Wait.Rule equals column.Rule
        where !WaitFinding.IsListsNumber(wait.Wait, column.Column) && Spread.Lays(one, column.Place)
        select new Reckoning(one.In.In, SpreadDividing.BodyOf(one), Of(column.Column, Laid), Reckoned.Under, 0, Nowhere(), Nowhere(), column.Column, Marks.Kernel(), Marks.Kernel(), Marks.Kernel());

    [Rule]
    static Facts<Happens> Lays(Table<SpreadCommand> all, Table<LaidColumn> laid) =>
        from one in all.Rows
        where one.What == Spread.Laid
        from wait in one.Wait
        join column in laid.Rows on wait.Wait.Rule equals column.Rule
        where !WaitFinding.IsListsNumber(wait.Wait, column.Column) && Spread.Lays(one, column.Place)
        select new Happens(
            one.In.In, SpreadDividing.BodyOf(one), new Moment(0, 2, column.Place), Happening.PutAll, 0, Spread.LaidOut(one.Of, column.Place, 0, Spread.LaidIn(one.In, column.Place)), Of(column.Column, Laid), Marks.Kernel(), Marks.Kernel(), null, null, Nowhere());

    // The best values of a fact go from their words to the table that is left.

    static Mark Listed(Ref<GrownFact> fact) => new(Marks.OfSpread, fact.Number);

    [Rule]
    static Facts<Reckoning> Index(Table<SpreadCommand> all) =>
        from one in all.Rows
        where one.What == Spread.Given
        from fact in one.Fact
        where !WaitFinding.IsSearched(fact)
        select new Reckoning(one.In.In, SpreadDividing.BodyOf(one), Listed(fact), Reckoned.Column, 0, Spread.IndexOf(fact.Number), Nowhere(), null, Marks.Kernel(), Marks.Kernel(), Marks.Kernel());

    // What searches have found is in the order of the table that is left.
    [Rule]
    static Facts<Reckoning> Found(Table<SpreadCommand> all) =>
        from one in all.Rows
        where one.What == Spread.Given
        from fact in one.Fact
        where WaitFinding.IsSearched(fact)
        select new Reckoning(one.In.In, SpreadDividing.BodyOf(one), Listed(fact), Reckoned.Here, 0, Nowhere(), Nowhere(), null, Marks.Kernel(), Marks.Kernel(), Marks.Kernel());

    [Rule]
    static Facts<Happens> Best(Table<SpreadCommand> all) =>
        from one in all.Rows
        where one.What == Spread.Given
        from fact in one.Fact
        select new Happens(
            one.In.In, SpreadDividing.BodyOf(one), new Moment(0, 2, 0), Happening.GiveBest, 0, WaitFinding.IsSearched(fact) ? Spread.FoundWordsOf(fact.Number) : Spread.ValuesOf(fact.Number), Listed(fact), Marks.Kernel(), Marks.Kernel(), null, fact.Fact.Columns.At(fact.Fact.Keys), Nowhere());

    // What rules find without knowing anything, and what rows mark when what they wait for is known. A link does that for a fact with no value.

    static int NumberOf(Ref<Owner> rule) => rule.PlaceInRepeat ?? 0;

    // The parts of the first kernel: those for what earlier rules made of each fact come before those of the rules.
    // Those that wait come last, because a processor may leave them out.
    const int Starting = 1000, Again = 100_000;

    /// <summary>
    /// Whether the first kernel holds a rule. One that waits gives nothing the first time. But where the kernel goes over the rows again and again, it is what lets
    /// the fact spread.
    /// </summary>
    static bool IsInFirst(Ref<SpreadRepeat> repeat, Ref<Owner> rule) => !rule.MustWait || repeat.IsSwept;

    static int PartOf(Ref<Owner> rule) => (rule.MustWait ? Again : Starting) + NumberOf(rule);

    static int PartOf(Ref<SpreadRepeat> repeat, Ref<GrownFact> fact) => fact.Number - SpreadDividing.FirstOf(repeat);

    static Mark OfSpread(int role) => new(Marks.OfSpread, role);

    const int TheMember = -1, Sure = -2, Nothing = -3, Most = -4, Zero = -5, AtOwn = -6, TheParameter = -7, TheList = -8;

    [Rule]
    static Facts<SpreadWalk> ForStarts(Table<SpreadCommand> all, Table<SpreadsFrom> rules) =>
        from one in all.Rows
        where one.What == Spread.Mark
        join rule in rules.Rows on one.In.Rules equals rule.Rule.In
        where IsInFirst(one.In, rule.Rule)
        select new SpreadWalk(one.In.In, SpreadDividing.BodyOf(one), PartOf(rule.Rule), rule.Rule, null, false, rule.Rule.MustWait);

    [Rule]
    static Facts<SpreadEmit> Starts(Table<SpreadCommand> all, Table<SpreadsFrom> rules) =>
        from one in all.Rows
        where one.What == Spread.Mark
        join rule in rules.Rows on one.In.Rules equals rule.Rule.In
        where IsInFirst(one.In, rule.Rule)
        select new SpreadEmit(one.In.In, SpreadDividing.BodyOf(one), PartOf(rule.Rule), rule.Rule, true);

    [Rule]
    static Facts<SpreadPart> StartRows(Table<SpreadCommand> all, Table<SpreadsFrom> rules) =>
        from one in all.Rows
        where one.What == Spread.Mark
        join rule in rules.Rows on one.In.Rules equals rule.Rule.In
        where IsInFirst(one.In, rule.Rule)
        select new SpreadPart(one.In.In, SpreadDividing.BodyOf(one), PartOf(rule.Rule), SpreadDividing.RowsOf(rule.Rule), null);

    // What earlier rules made of a fact is so from the start.

    [Rule]
    static Facts<SpreadPart> EarlierRows(Table<SpreadCommand> all) =>
        from one in all.Rows
        where one.What == Spread.Mark
        from fact in one.In.Grows.Rows
        select new SpreadPart(one.In.In, SpreadDividing.BodyOf(one), PartOf(one.In, fact), Labels.Never(), fact.Fact);

    static Label Made(Ref<GrownFact> fact, int column) => new(Parameter.AtHandColumn, fact.Fact.Number, Labels.PartOf(column, 0));

    [Rule]
    static Facts<Reckoning> EarlierSure(Table<SpreadCommand> all) =>
        from one in all.Rows
        where one.What == Spread.Mark
        select new Reckoning(one.In.In, SpreadDividing.BodyOf(one), OfSpread(Sure), Reckoned.True, 0, Nowhere(), Nowhere(), null, Marks.Kernel(), Marks.Kernel(), Marks.Kernel());

    [Rule]
    static Facts<Reckoning> EarlierRow(Table<SpreadCommand> all) =>
        from one in all.Rows
        where one.What == Spread.Mark
        from fact in one.In.Grows.Rows
        select new Reckoning(
            one.In.In, SpreadDividing.BodyOf(one), new Mark(Marks.OfTableColumn, fact.Number), Reckoned.Column, 0, Made(fact, fact.Fact.Keys - 1), Nowhere(), null, Marks.Kernel(), Marks.Kernel(), Marks.Kernel());

    [Rule]
    static Facts<Reckoning> EarlierParameter(Table<SpreadCommand> all) =>
        from one in all.Rows
        where one.What == Spread.Mark
        from fact in one.In.Grows.Rows
        where WaitFinding.IsSearched(fact)
        select new Reckoning(one.In.In, SpreadDividing.BodyOf(one), OfSpread(TheParameter), Reckoned.Column, 0, Made(fact, 0), Nowhere(), null, Marks.Kernel(), Marks.Kernel(), Marks.Kernel());

    [Rule]
    static Facts<Happens> EarlierStarts(Table<SpreadCommand> all) =>
        from one in all.Rows
        where one.What == Spread.Mark
        from fact in one.In.Grows.Rows
        where WaitFinding.IsSearched(fact)
        select new Happens(
            one.In.In, SpreadDividing.BodyOf(one), new Moment(PartOf(one.In, fact), 2, 0), Happening.Start, 0, Nowhere(), OfSpread(Sure), new Mark(Marks.OfTableColumn, fact.Number),
            OfSpread(TheParameter), null, fact.Fact.Columns.At(fact.Fact.Keys), Made(fact, fact.Fact.Keys));

    [Rule]
    static Facts<Happens> EarlierBits(Table<SpreadCommand> all) =>
        from one in all.Rows
        where one.What == Spread.Mark
        from fact in one.In.Grows.Rows
        where !WaitFinding.HasValue(fact) && !WaitFinding.IsSearched(fact)
        select new Happens(
            one.In.In, SpreadDividing.BodyOf(one), new Moment(PartOf(one.In, fact), 2, 0), Happening.SetBit, 0, Spread.BitsOf(fact.Number), OfSpread(Sure), new Mark(Marks.OfTableColumn, fact.Number),
            Marks.Kernel(), null, null, Nowhere());

    [Rule]
    static Facts<Happens> EarlierWords(Table<SpreadCommand> all) =>
        from one in all.Rows
        where one.What == Spread.Mark
        from fact in one.In.Grows.Rows
        where WaitFinding.HasValue(fact) && !WaitFinding.IsSearched(fact)
        select new Happens(
            one.In.In, SpreadDividing.BodyOf(one), new Moment(PartOf(one.In, fact), 2, 0), Happening.SetWord, 0, Spread.BitsOf(fact.Number), OfSpread(Sure), new Mark(Marks.OfTableColumn, fact.Number),
            Marks.Kernel(), null, fact.Fact.Columns.At(fact.Fact.Keys), Made(fact, fact.Fact.Keys));

    // Kernels that count how much each rule has made.

    [Rule]
    static Facts<SpreadWalk> ForCounts(Table<SpreadCommand> all, Table<SpreadsFrom> rules) =>
        from one in all.Rows
        where one.What == Spread.Counts
        from first in one.Rule
        join rule in rules.Rows on one.In.Rules equals rule.Rule.In
        where NumberOf(rule.Rule) / Spread.MostCounted == NumberOf(first) / Spread.MostCounted
        select new SpreadWalk(one.In.In, SpreadDividing.BodyOf(one), NumberOf(rule.Rule) - NumberOf(first), rule.Rule, null, false, true);

    [Rule]
    static Facts<Happens> Counted(Table<SpreadCommand> all, Table<SpreadsFrom> rules) =>
        from one in all.Rows
        where one.What == Spread.Counts
        from first in one.Rule
        join rule in rules.Rows on one.In.Rules equals rule.Rule.In
        where NumberOf(rule.Rule) / Spread.MostCounted == NumberOf(first) / Spread.MostCounted
        let body = SpreadDividing.BodyOf(one)
        let part = NumberOf(rule.Rule) - NumberOf(first)
        select new Happens(
            one.In.In, body, new Moment(part, 2, 0), Happening.Count, part, new Label(Parameter.CountNumbers, body.Of, 0), Walks(rule.Rule), Marks.Kernel(), Marks.Kernel(), null, null, Nowhere());

    [Rule]
    static Facts<SpreadPart> CountedRows(Table<SpreadCommand> all, Table<SpreadsFrom> rules) =>
        from one in all.Rows
        where one.What == Spread.Counts
        from first in one.Rule
        join rule in rules.Rows on one.In.Rules equals rule.Rule.In
        where NumberOf(rule.Rule) / Spread.MostCounted == NumberOf(first) / Spread.MostCounted
        select new SpreadPart(one.In.In, SpreadDividing.BodyOf(one), NumberOf(rule.Rule) - NumberOf(first), SpreadDividing.RowsOf(rule.Rule), null);

    // What the rows that wait for a fact do with what is new, if that is not known beforehand. Each such wait is a part of its own, by the number
    // of what reads the fact. What was laid out for it is at the place of the row.

    [Rule]
    static Facts<SpreadWalk> ForWaits(Table<SpreadCommand> all, Table<Awaiting> waits) =>
        from one in all.Rows
        where one.What == Spread.Push
        join wait in waits.Rows on one.In equals wait.In
        where !wait.IsLast
        select new SpreadWalk(one.In.In, SpreadDividing.BodyOf(one), wait.Wait.Read.Number, wait.Wait.Rule, null, false, false);

    [Rule]
    static Facts<SpreadEmit> Waking(Table<SpreadCommand> all, Table<Awaiting> waits) =>
        from one in all.Rows
        where one.What == Spread.Push
        join wait in waits.Rows on one.In equals wait.In
        where !wait.IsLast
        select new SpreadEmit(one.In.In, SpreadDividing.BodyOf(one), wait.Wait.Read.Number, wait.Wait.Rule, false);

    [Rule]
    static Facts<Reckoning> Waiter(Table<SpreadCommand> all) =>
        from one in all.Rows
        where one.What == Spread.Push
        select new Reckoning(one.In.In, SpreadDividing.BodyOf(one), OfSpread(TheMember), Reckoned.Member, 0, Nowhere(), Nowhere(), null, Marks.Kernel(), Marks.Kernel(), Marks.Kernel());

    [Rule]
    static Facts<Happens> ReadsLaid(Table<SpreadCommand> all, Table<Awaiting> waits, Table<LaidColumn> laid) =>
        from one in all.Rows
        where one.What == Spread.Push
        join wait in waits.Rows on one.In equals wait.In
        where !wait.IsLast && !wait.IsOwn
        join column in laid.Rows on wait.Wait.Rule equals column.Rule
        where !WaitFinding.IsListsNumber(wait.Wait, column.Column)
        select new Happens(
            one.In.In, SpreadDividing.BodyOf(one), new Moment(wait.Wait.Read.Number, 1, column.Place), Happening.Assume, 1,
            Spread.LaidOut(wait.Wait.Read.Number, column.Place, 0, Spread.LaidIn(one.In, column.Place)),
            OfSpread(TheMember), Marks.Kernel(), Marks.Kernel(), column.Column, null, Nowhere());

    // A column that is the number of the list is the row whose list is gone through.

    [Rule]
    static Facts<Reckoning> Listing(Table<SpreadCommand> all) =>
        from one in all.Rows
        where one.What == Spread.Push
        select new Reckoning(one.In.In, SpreadDividing.BodyOf(one), OfSpread(TheList), Reckoned.Walked, 0, Nowhere(), Nowhere(), null, Marks.Kernel(), Marks.Kernel(), Marks.Kernel());

    [Rule]
    static Facts<Happens> ReadsNumber(Table<SpreadCommand> all, Table<Awaiting> waits, Table<LaidColumn> laid) =>
        from one in all.Rows
        where one.What == Spread.Push
        join wait in waits.Rows on one.In equals wait.In
        where !wait.IsLast && !wait.IsOwn
        join column in laid.Rows on wait.Wait.Rule equals column.Rule
        where WaitFinding.IsListsNumber(wait.Wait, column.Column)
        select new Happens(
            one.In.In, SpreadDividing.BodyOf(one), new Moment(wait.Wait.Read.Number, 1, column.Place), Happening.Assume, 2, Nowhere(), OfSpread(TheList), Marks.Kernel(), Marks.Kernel(), column.Column, null, Nowhere());

    // Marking what a rule gives: a bit for a fact that only says that something is so, and otherwise the word of its value.

    [Rule]
    static Facts<Reckoning> EmittedRows(Table<SpreadEmit> all, Table<Inside> parts) =>
        from one in all.Rows
        from output in one.Rule.Root.Second
        from fact in output.GrownOf
        join part in parts.Rows on output equals part.Of
        where part.Place == fact.Fact.Keys - 1
        select new Reckoning(one.In, one.Body, Test(part.Part), Reckoned.Leaf, 0, Nowhere(), Nowhere(), part.Part, Marks.Kernel(), Marks.Kernel(), Marks.Kernel());

    [Rule]
    static Facts<Happens> EmittedBits(Table<SpreadEmit> all, Table<Inside> parts) =>
        from one in all.Rows
        from output in one.Rule.Root.Second
        from fact in output.GrownOf
        where !WaitFinding.HasValue(fact)
        join part in parts.Rows on output equals part.Of
        where part.Place == 0
        select new Happens(
            one.In, one.Body, new Moment(one.Part, 2, 0), Happening.SetBit, 0, Spread.BitsOf(fact.Number), Walks(one.Rule), Test(part.Part), Marks.Kernel(), null, null, Nowhere());

    [Rule]
    static Facts<Happens> EmittedWords(Table<SpreadEmit> all, Table<Inside> parts, Table<Inside> values) =>
        from one in all.Rows
        from output in one.Rule.Root.Second
        from fact in output.GrownOf
        where WaitFinding.HasValue(fact) && !(one.IsStart && WaitFinding.IsSearched(fact))
        join part in parts.Rows on output equals part.Of
        where part.Place == fact.Fact.Keys - 1
        join value in values.Rows on output equals value.Of
        where value.Place == fact.Fact.Keys
        select new Happens(
            one.In, one.Body, new Moment(one.Part, 2, 0), Happening.SetWord, 0, Spread.BitsOf(fact.Number), Walks(one.Rule), Test(part.Part), Marks.Kernel(), value.Part, null, Nowhere());

    // A rule that searches begin with says for which parameter as well.

    [Rule]
    static Facts<Reckoning> EmittedParameters(Table<SpreadEmit> all, Table<Inside> parts) =>
        from one in all.Rows
        from output in one.Rule.Root.Second
        from fact in output.GrownOf
        where one.IsStart && WaitFinding.IsSearched(fact)
        join part in parts.Rows on output equals part.Of
        where part.Place == 0
        select new Reckoning(one.In, one.Body, Test(part.Part), Reckoned.Leaf, 0, Nowhere(), Nowhere(), part.Part, Marks.Kernel(), Marks.Kernel(), Marks.Kernel());

    [Rule]
    static Facts<Happens> EmittedStarts(Table<SpreadEmit> all, Table<Inside> parts, Table<Inside> rows, Table<Inside> values) =>
        from one in all.Rows
        from output in one.Rule.Root.Second
        from fact in output.GrownOf
        where one.IsStart && WaitFinding.IsSearched(fact)
        join part in parts.Rows on output equals part.Of
        where part.Place == 0
        join row in rows.Rows on output equals row.Of
        where row.Place == 1
        join value in values.Rows on output equals value.Of
        where value.Place == 2
        select new Happens(
            one.In, one.Body, new Moment(one.Part, 2, 0), Happening.Start, 0, Nowhere(), Walks(one.Rule), Test(row.Part), Test(part.Part), value.Part, null, Nowhere());

    // Those who wait, as whoever records the kernels of the facts lists them.

    static Label Never() => Labels.Never();

    [Rule]
    static Facts<SpreadOf> FactsOf(Table<SpreadRepeat> repeats) => from repeat in repeats.Rows from fact in repeat.Grows.Rows select new SpreadOf(repeat, fact);

    [Rule]
    static Facts<HasWaiters> WithWaiters(Table<SpreadOf> facts, Table<Awaiting> waits) =>
        from one in facts.Rows
        join wait in waits.Rows on one.In equals wait.In
        where wait.Wait.Fact == one.Fact
        select new HasWaiters(one);

    static bool IsNotAfter(Ref<SpreadOf> other, Ref<SpreadOf> one) =>
        other.HasWaiters == one.HasWaiters ? other.Fact.Number <= one.Fact.Number : other.HasWaiters;

    [Rule]
    static Facts<SpreadFactsUpTo> Order(Table<SpreadOf> facts, Table<SpreadOf> others) =>
        from one in facts.Rows join other in others.Rows on one.In equals other.In where IsNotAfter(other, one) select new SpreadFactsUpTo(one, 1);

    [Rule]
    static Facts<SpreadNumbered> Numbered(Table<SpreadOf> facts) =>
        from one in facts.Rows
        select new SpreadNumbered(one.In.In, one.In.Step, one.Fact.Number, (int)one.SpreadFactsUpTo - 1, one.HasWaiters, one.Fact.Fact.Combine == Combining.Min);

    [Rule]
    static Facts<SpreadUse> Uses(Table<Awaiting> waits) =>
        from wait in waits.Rows
        let read = wait.Wait.Read.Number
        select new SpreadUse(
            wait.In.In, wait.In.Step, wait.Wait.Fact, NumberOf(wait.Wait.Rule), wait.Wait.Read,
            wait.IsOwn ? Never() : Spread.StartOf(read),
            !wait.IsOwn ? Spread.MembersOf(read) : wait.IsLast ? Spread.MarkedBy(read) : Never(),
            wait.IsLast ? Spread.BitsOf(wait.Wait.Gives.Number) : Never(), wait.Wait.Rule.WaitsIn == 1);

    // A link says the row that it waits for, the row that it gives something or -1, and three words for what it does to a value on its way: it
    // gives the least for all words up to the first, from there on as much more as they are more, and at the most the third.

    static Label LinkBody(Ref<LinksFacts> link) => new(Parameter.PushLinks, Spread.PlaceOf(Spread.Keys, link.Wait.Wait.Read.Number, 0), 0);

    [Rule]
    static Facts<SpreadWalk> ForLinks(Table<LinksFacts> links) =>
        from link in links.Rows
        where link.IsPassing
        let isValued = WaitFinding.HasValue(link.Wait.Wait.Fact)
        select new SpreadWalk(link.Wait.In.In, LinkBody(link), 0, link.Wait.Wait.Rule, isValued ? null : link.Wait.Wait.Read, isValued, false);

    [Rule]
    static Facts<SpreadPart> LinkRows(Table<LinksFacts> links) =>
        from link in links.Rows where link.IsPassing select new SpreadPart(link.Wait.In.In, LinkBody(link), 0, SpreadDividing.RowsOf(link.Wait.Wait.Rule), null);

    [Rule]
    static Facts<Reckoning> ReadRow(Table<LinksFacts> links) =>
        from link in links.Rows
        where link.IsPassing && link.Wait.Wait.Read.Kind == NodeKind.FactOf
        from row in link.Wait.Wait.Read.First
        select new Reckoning(link.Wait.In.In, LinkBody(link), OfSpread(AtOwn), Reckoned.Leaf, 0, Nowhere(), Nowhere(), row, Marks.Kernel(), Marks.Kernel(), Marks.Kernel());

    [Rule]
    static Facts<Reckoning> OwnRow(Table<LinksFacts> links) =>
        from link in links.Rows
        where link.IsPassing && link.Wait.Wait.Read.Kind != NodeKind.FactOf
        select new Reckoning(link.Wait.In.In, LinkBody(link), OfSpread(AtOwn), Reckoned.Here, 0, Nowhere(), Nowhere(), null, Marks.Kernel(), Marks.Kernel(), Marks.Kernel());

    [Rule]
    static Facts<Reckoning> LinkTo(Table<LinksFacts> links, Table<Inside> parts) =>
        from link in links.Rows
        where link.IsPassing
        from output in link.Wait.Wait.Rule.Root.Second
        join part in parts.Rows on output equals part.Of
        where part.Place == 0
        select new Reckoning(link.Wait.In.In, LinkBody(link), Test(part.Part), Reckoned.Leaf, 0, Nowhere(), Nowhere(), part.Part, Marks.Kernel(), Marks.Kernel(), Marks.Kernel());

    [Rule]
    static Facts<Reckoning> LinkGiven(Table<LinksFacts> links, Table<Inside> parts) =>
        from link in links.Rows
        where link.IsPassing
        from output in link.Wait.Wait.Rule.Root.Second
        join part in parts.Rows on output equals part.Of
        where part.Place == 0
        select new Reckoning(
            link.Wait.In.In, LinkBody(link), Of(link.Wait.Wait.Read, Value), Reckoned.Choice, 0, Nowhere(), Nowhere(), null, Walks(link.Wait.Wait.Rule), Test(part.Part), Literal(-1));

    [Rule]
    static Facts<Happens> GivesEnds(Table<LinksFacts> links, Table<Slot> slots) =>
        from link in links.Rows
        where link.IsPassing
        from slot in link.Wait.In.In.Slots.Part(0, 5).Rows
        let at = slot.Number
        select new Happens(
            link.Wait.In.In, LinkBody(link), new Moment(0, 2, at), Happening.Give, 0, Nowhere(),
            at == 0 ? OfSpread(AtOwn) : at == 1 ? Of(link.Wait.Wait.Read, Value) : Of(link.Wait.Wait.Rule.Root, First + at - 2), Marks.Kernel(), Marks.Kernel(), null, null, Nowhere());

    // The words of each value on the way. Zero, the largest word, and what is made of them.

    const int Words = 210, By = 214, IsNegative = 217, Negated = 218, IsLess = 219, Size = 220, Amount = 221, Word = 222, Rest = 223, Skipped = 224, First = 230, Temporary = 240;

    [Rule]
    static Facts<Reckoning> Constants(Table<LinksFacts> links, Table<Slot> slots) =>
        from link in links.Rows
        where link.IsPassing
        from slot in link.Wait.In.In.Slots.Part(0, 3).Rows
        let which = slot.Number
        select new Reckoning(
            link.Wait.In.In, LinkBody(link), OfSpread(which == 0 ? Nothing : which == 1 ? Most : Zero), which == 2 ? Reckoned.Number : Reckoned.Word32, which == 1 ? -1 : 0,
            Nowhere(), Nowhere(), null, Marks.Kernel(), Marks.Kernel(), Marks.Kernel());

    static Mark ZeroOf() => OfSpread(Nothing);

    static Mark MostOf() => OfSpread(Most);

    static Mark Temp(Ref<Node> node, int place) => new(node.Number, Temporary + place);

    static Mark WordOf(Ref<Node> node, int place) => new(node.Number, Words + place);

    static Mark ByOf(Ref<Node> node, int place) => new(node.Number, By + place);

    static bool IsOfKept(Ref<SpreadChange> change) => change.Value.StaysOpen && change.Value.Kind is NodeKind.FactOf or NodeKind.ColumnOf;

    // What is known before is the same for all words.

    [Rule]
    static Facts<Reckoning> Ordered(Table<LinksFacts> links, Table<SpreadChange> changes) =>
        from link in links.Rows
        where link.IsPassing
        join change in changes.Rows on link.Wait.Wait.Rule equals change.Value.Owner
        where !change.Value.StaysOpen
        select new Reckoning(link.Wait.In.In, LinkBody(link), new Mark(change.Value.Number, Word), Reckoned.Order, 0, Nowhere(), Nowhere(), change.Value, Marks.Kernel(), Marks.Kernel(), Marks.Kernel());

    [Rule]
    static Facts<Reckoning> Kept(Table<LinksFacts> links, Table<SpreadChange> changes, Table<Slot> slots) =>
        from link in links.Rows
        where link.IsPassing
        join change in changes.Rows on link.Wait.Wait.Rule equals change.Value.Owner
        where !change.Value.StaysOpen
        from slot in link.Wait.In.In.Slots.Part(0, 3).Rows
        let at = slot.Number
        select new Reckoning(
            link.Wait.In.In, LinkBody(link), WordOf(change.Value, at), Reckoned.Same, 0, Nowhere(), Nowhere(), null, at == 0 ? ZeroOf() : new Mark(change.Value.Number, Word), Marks.Kernel(), Marks.Kernel());

    // What is waited for is what it is.

    [Rule]
    static Facts<Reckoning> Untouched(Table<LinksFacts> links, Table<SpreadChange> changes, Table<Slot> slots) =>
        from link in links.Rows
        where link.IsPassing
        join change in changes.Rows on link.Wait.Wait.Rule equals change.Value.Owner
        where IsOfKept(change)
        from slot in link.Wait.In.In.Slots.Part(0, 3).Rows
        let at = slot.Number
        select new Reckoning(link.Wait.In.In, LinkBody(link), WordOf(change.Value, at), Reckoned.Same, 0, Nowhere(), Nowhere(), null, at == 2 ? MostOf() : ZeroOf(), Marks.Kernel(), Marks.Kernel());

    // A name, and what takes or wraps a value, do nothing to it.

    static bool IsWrap(Ref<SpreadChange> change) => change.Value.StaysOpen && change.Value.Kind is NodeKind.ValueOf or NodeKind.Some;

    [Rule]
    static Facts<Reckoning> Wrapping(Table<LinksFacts> links, Table<SpreadChange> changes, Table<Slot> slots) =>
        from link in links.Rows
        where link.IsPassing
        join change in changes.Rows on link.Wait.Wait.Rule equals change.Value.Owner
        where IsWrap(change)
        from inner in change.Value.First
        from slot in link.Wait.In.In.Slots.Part(0, 3).Rows
        let at = slot.Number
        select new Reckoning(link.Wait.In.In, LinkBody(link), WordOf(change.Value, at), Reckoned.Same, 0, Nowhere(), Nowhere(), null, WordOf(inner, at), Marks.Kernel(), Marks.Kernel());

    [Rule]
    static Facts<Reckoning> Named(Table<LinksFacts> links, Table<SpreadChange> changes, Table<Node> nodes, Table<Slot> slots) =>
        from link in links.Rows
        where link.IsPassing
        join change in changes.Rows on link.Wait.Wait.Rule equals change.Value.Owner
        join node in nodes.Rows on change.Value equals node.Second
        where node.Kind == NodeKind.Let && change.Value.StaysOpen
        from value in node.Third
        from slot in link.Wait.In.In.Slots.Part(0, 3).Rows
        let at = slot.Number
        select new Reckoning(link.Wait.In.In, LinkBody(link), WordOf(change.Value, at), Reckoned.Same, 0, Nowhere(), Nowhere(), null, WordOf(value, at), Marks.Kernel(), Marks.Kernel());

    [Rule]
    static Facts<Reckoning> TakenOut(Table<LinksFacts> links, Table<SpreadChange> changes, Table<Node> nodes, Table<Slot> slots) =>
        from link in links.Rows
        where link.IsPassing
        join change in changes.Rows on link.Wait.Wait.Rule equals change.Value.Owner
        join node in nodes.Rows on change.Value equals node.Third
        where node.Kind == NodeKind.Present && change.Value.StaysOpen
        from optional in node.Second
        from slot in link.Wait.In.In.Slots.Part(0, 3).Rows
        let at = slot.Number
        select new Reckoning(link.Wait.In.In, LinkBody(link), WordOf(change.Value, at), Reckoned.Same, 0, Nowhere(), Nowhere(), null, WordOf(optional, at), Marks.Kernel(), Marks.Kernel());

    // The smaller or the larger of the value and another one, and what is more or less by another one. The other one is known before.

    static bool IsBoth(Ref<SpreadChange> change) => change.Value.StaysOpen && change.Value.Kind == NodeKind.Binary;

    static bool IsBound(Ref<Node> node) => (BinaryKind)node.Operator is BinaryKind.Min or BinaryKind.Max;

    static bool IsUnsigned(Ref<Node> node) => node.Type is { } type && type.Form == TypeForm.Primitive && type.Primitive == Primitive.U32;

    [Rule]
    static Facts<Reckoning> OfBound(Table<LinksFacts> links, Table<SpreadChange> changes, Table<Inside> parts) =>
        from link in links.Rows
        where link.IsPassing
        join change in changes.Rows on link.Wait.Wait.Rule equals change.Value.Owner
        where IsBoth(change) && IsBound(change.Value)
        join part in parts.Rows on change.Value equals part.Of
        where !part.Part.StaysOpen
        select new Reckoning(link.Wait.In.In, LinkBody(link), new Mark(change.Value.Number, Word), Reckoned.Order, 0, Nowhere(), Nowhere(), part.Part, Marks.Kernel(), Marks.Kernel(), Marks.Kernel());

    [Rule]
    static Facts<Reckoning> ByBound(Table<LinksFacts> links, Table<SpreadChange> changes, Table<Slot> slots) =>
        from link in links.Rows
        where link.IsPassing
        join change in changes.Rows on link.Wait.Wait.Rule equals change.Value.Owner
        where IsBoth(change) && IsBound(change.Value)
        from slot in link.Wait.In.In.Slots.Part(0, 3).Rows
        let at = slot.Number
        let word = new Mark(change.Value.Number, Word)
        let isMin = (BinaryKind)change.Value.Operator == BinaryKind.Min
        select new Reckoning(
            link.Wait.In.In, LinkBody(link), ByOf(change.Value, at), Reckoned.Same, 0, Nowhere(), Nowhere(), null,
            isMin ? (at == 2 ? word : ZeroOf()) : at == 2 ? MostOf() : word, Marks.Kernel(), Marks.Kernel());

    [Rule]
    static Facts<Reckoning> Amounts(Table<LinksFacts> links, Table<SpreadChange> changes, Table<Inside> parts) =>
        from link in links.Rows
        where link.IsPassing
        join change in changes.Rows on link.Wait.Wait.Rule equals change.Value.Owner
        where IsBoth(change) && !IsBound(change.Value)
        join part in parts.Rows on change.Value equals part.Of
        where !part.Part.StaysOpen
        select new Reckoning(link.Wait.In.In, LinkBody(link), Test(part.Part), Reckoned.Leaf, 0, Nowhere(), Nowhere(), part.Part, Marks.Kernel(), Marks.Kernel(), Marks.Kernel());

    // By how much a value gets more or less, if what says it has no sign: the amount, and the largest word less that.

    [Rule]
    static Facts<Reckoning> ByAmount(Table<LinksFacts> links, Table<SpreadChange> changes, Table<Inside> parts, Table<Slot> slots) =>
        from link in links.Rows
        where link.IsPassing
        join change in changes.Rows on link.Wait.Wait.Rule equals change.Value.Owner
        where IsBoth(change) && !IsBound(change.Value)
        join part in parts.Rows on change.Value equals part.Of
        where !part.Part.StaysOpen && IsUnsigned(part.Part)
        from slot in link.Wait.In.In.Slots.Part(0, 5).Rows
        let node = change.Value
        let isAdded = (BinaryKind)node.Operator == BinaryKind.AddSaturating
        let amount = new Mark(node.Number, Amount)
        let less = new Mark(node.Number, Rest)
        let at = slot.Number
        select new Reckoning(
            link.Wait.In.In, LinkBody(link), at == 3 ? amount : at == 4 ? less : ByOf(node, at),
            at == 3 ? Reckoned.Unsigned : at == 4 ? Reckoned.Operation : Reckoned.Same, at == 4 ? (int)BinaryKind.Xor : 0, Nowhere(), Nowhere(), null,
            at == 3 ? Test(part.Part) : at == 4 ? amount : isAdded ? (at == 0 ? ZeroOf() : at == 1 ? amount : MostOf()) : at == 0 ? amount : at == 1 ? ZeroOf() : less,
            at == 4 ? MostOf() : Marks.Kernel(), Marks.Kernel());

    // With a sign, the amount is how far from zero it is, and its sign says whether the value gets less.

    static Reckoned SignedForm(int at) => at switch
    {
        0 => Reckoned.Unsigned,
        1 or 2 or 6 => Reckoned.Operation,
        3 => Reckoned.Same,
        _ => Reckoned.Choice,
    };

    static int SignedNumber(int at) => at switch { 1 => (int)BinaryKind.Less, 2 => (int)BinaryKind.Subtract, 6 => (int)BinaryKind.Xor, _ => 0 };

    static Mark SignedMark(Ref<Node> node, int at) => at switch
    {
        0 => new(node.Number, Amount), 1 => new(node.Number, IsNegative), 2 => new(node.Number, Negated), 3 => new(node.Number, IsLess), 4 => new(node.Number, Size),
        6 => new(node.Number, Rest), _ => ByOf(node, at - 7),
    };

    static Mark SignedFirst(Ref<Node> node, Ref<Node> other, int at) => at switch
    {
        0 or 1 => Test(other),
        2 => ZeroOf(),
        3 => new(node.Number, IsNegative),
        4 => new(node.Number, IsNegative),
        6 => new(node.Number, Size),
        _ => new(node.Number, IsLess),
    };

    static Mark SignedSecond(Ref<Node> node, int at) => at switch
    {
        1 => Literal(0),
        2 => new(node.Number, Amount),
        4 => new(node.Number, Negated),
        6 => MostOf(),
        7 => new(node.Number, Size),
        8 => ZeroOf(),
        9 => new(node.Number, Rest),
        _ => Marks.Kernel(),
    };

    static Mark SignedThird(Ref<Node> node, int at) => at switch
    {
        4 => new(node.Number, Amount),
        7 => ZeroOf(),
        8 => new(node.Number, Size),
        9 => MostOf(),
        _ => Marks.Kernel(),
    };

    [Rule]
    static Facts<Reckoning> BySignedAmount(Table<LinksFacts> links, Table<SpreadChange> changes, Table<Inside> parts, Table<Slot> slots) =>
        from link in links.Rows
        where link.IsPassing
        join change in changes.Rows on link.Wait.Wait.Rule equals change.Value.Owner
        where IsBoth(change) && !IsBound(change.Value)
        join part in parts.Rows on change.Value equals part.Of
        where !part.Part.StaysOpen && !IsUnsigned(part.Part)
        from slot in link.Wait.In.In.Slots.Part(0, 10).Rows
        where slot.Number != 5
        let node = change.Value
        let at = slot.Number
        let isAdded = (BinaryKind)node.Operator == BinaryKind.AddSaturating
        select new Reckoning(
            link.Wait.In.In, LinkBody(link), SignedMark(node, at), at == 3 ? (isAdded ? Reckoned.Same : Reckoned.Not) : SignedForm(at), SignedNumber(at), Nowhere(), Nowhere(), null,
            SignedFirst(node, part.Part, at), SignedSecond(node, at), SignedThird(node, at));

    // What the other one does comes after what is done already. It begins to matter where that gives what the other one begins at.

    // In the order in which they are computed: whether anything is skipped and how much, then what the second makes of the two largest
    // results of the first, then where the result begins.
    const int Skips = 0, SkippedBy = 1, Passed = 2, Least = 3, Highest = 10, Same = 17, Added = 18;

    static Reckoned JoinedForm(int at) => at switch
    {
        2 or 5 or 9 or 12 or 16 => Reckoned.Choice,
        _ => Reckoned.Operation,
    };

    static int JoinedNumber(int at) => at switch
    {
        0 or 3 or 10 => (int)BinaryKind.Greater,
        1 or 4 or 6 or 11 or 13 => (int)BinaryKind.Subtract,
        7 or 14 => (int)BinaryKind.GreaterOrEqual,
        8 or 15 or 18 => (int)BinaryKind.Add,
        17 => (int)BinaryKind.Equal,
        _ => 0,
    };

    /// <summary>The first operand. The words of the value inside are a0 to a2, and those of the other one b0 to b2.</summary>
    static Mark JoinedFirst(Ref<Node> node, Ref<Node> inner, int at) => at switch
    {
        0 or 1 => ByOf(node, 0),
        2 => Temp(node, Skips),
        3 or 4 => WordOf(inner, 1),
        5 => Temp(node, 3),
        6 => ByOf(node, 2),
        7 => Temp(node, 5),
        8 => ByOf(node, 1),
        9 => Temp(node, 7),
        10 or 11 => WordOf(inner, 2),
        12 => Temp(node, 10),
        13 => ByOf(node, 2),
        14 => Temp(node, 12),
        15 => ByOf(node, 1),
        16 => Temp(node, 14),
        17 => Temp(node, 9),
        18 => WordOf(inner, 0),
        _ => Marks.Kernel(),
    };

    static Mark JoinedSecond(Ref<Node> node, Ref<Node> inner, int at) => at switch
    {
        0 or 1 => WordOf(inner, 1),
        2 => Temp(node, SkippedBy),
        3 or 4 => ByOf(node, 0),
        5 => Temp(node, 4),
        6 => ByOf(node, 1),
        7 => Temp(node, 6),
        8 => Temp(node, 5),
        9 => ByOf(node, 2),
        10 or 11 => ByOf(node, 0),
        12 => Temp(node, 11),
        13 => ByOf(node, 1),
        14 => Temp(node, 13),
        15 => Temp(node, 12),
        16 => ByOf(node, 2),
        17 => Temp(node, 16),
        18 => Temp(node, Passed),
        _ => Marks.Kernel(),
    };

    static Mark JoinedThird(Ref<Node> node, int at) => at switch
    {
        2 or 5 or 12 => ZeroOf(),
        9 => Temp(node, 8),
        16 => Temp(node, 15),
        _ => Marks.Kernel(),
    };

    [Rule]
    static Facts<Reckoning> Joined(Table<LinksFacts> links, Table<SpreadChange> changes, Table<Inside> parts, Table<Slot> slots) =>
        from link in links.Rows
        where link.IsPassing
        join change in changes.Rows on link.Wait.Wait.Rule equals change.Value.Owner
        where IsBoth(change)
        join part in parts.Rows on change.Value equals part.Of
        where part.Part.StaysOpen && !part.Part.IsKeptAsItIs
        from slot in link.Wait.In.In.Slots.Part(0, 19).Rows
        let node = change.Value
        let at = slot.Number
        select new Reckoning(
            link.Wait.In.In, LinkBody(link), Temp(node, at), JoinedForm(at), JoinedNumber(at), Nowhere(), Nowhere(), null, JoinedFirst(node, part.Part, at), JoinedSecond(node, part.Part, at),
            JoinedThird(node, at));

    /// <summary>The words of what both do together: none begins anywhere if all words give the same, and the least and the most are those of the second.</summary>
    [Rule]
    static Facts<Reckoning> Together(Table<LinksFacts> links, Table<SpreadChange> changes, Table<Inside> parts, Table<Slot> slots) =>
        from link in links.Rows
        where link.IsPassing
        join change in changes.Rows on link.Wait.Wait.Rule equals change.Value.Owner
        where IsBoth(change)
        join part in parts.Rows on change.Value equals part.Of
        where part.Part.StaysOpen && !part.Part.IsKeptAsItIs
        from slot in link.Wait.In.In.Slots.Part(0, 3).Rows
        let node = change.Value
        let at = slot.Number
        select new Reckoning(
            link.Wait.In.In, LinkBody(link), WordOf(node, at), at == 0 ? Reckoned.Choice : Reckoned.Same, 0, Nowhere(), Nowhere(), null,
            at == 0 ? Temp(node, Same) : at == 1 ? Temp(node, 9) : Temp(node, 16), at == 0 ? ZeroOf() : Marks.Kernel(), at == 0 ? Temp(node, Added) : Marks.Kernel());

    /// <summary>What is waited for as it is, is only changed by what the other one does.</summary>
    [Rule]
    static Facts<Reckoning> Alone(Table<LinksFacts> links, Table<SpreadChange> changes, Table<Inside> parts, Table<Slot> slots) =>
        from link in links.Rows
        where link.IsPassing
        join change in changes.Rows on link.Wait.Wait.Rule equals change.Value.Owner
        where IsBoth(change)
        join part in parts.Rows on change.Value equals part.Of
        where part.Part.StaysOpen && part.Part.IsKeptAsItIs
        from slot in link.Wait.In.In.Slots.Part(0, 3).Rows
        let at = slot.Number
        select new Reckoning(link.Wait.In.In, LinkBody(link), WordOf(change.Value, at), Reckoned.Same, 0, Nowhere(), Nowhere(), null, ByOf(change.Value, at), Marks.Kernel(), Marks.Kernel());

    // The words of the link. A fact with no value is given nothing to change. Of facts whose largest value is the best all words are turned
    // round, so that the smallest is.

    static bool IsValued(Ref<LinksFacts> link) => WaitFinding.HasValue(link.Wait.Wait.Fact);

    static bool GivesValue(Ref<LinksFacts> link) => WaitFinding.HasValue(link.Wait.Wait.Gives);

    static bool IsTurnedRound(Ref<LinksFacts> link) => IsValued(link) && GivesValue(link) && link.Wait.Wait.Fact.Fact.Combine == Combining.Max;

    static bool IsTurned(Ref<LinksFacts> link) => !IsValued(link) && GivesValue(link) && link.Wait.Wait.Gives.Fact.Combine == Combining.Max;

    static Mark Final(Ref<LinksFacts> link, int at) => Of(link.Wait.Wait.Rule.Root, First + at);

    [Rule]
    static Facts<Reckoning> Unchanged(Table<LinksFacts> links, Table<Slot> slots) =>
        from link in links.Rows
        where link.IsPassing && !GivesValue(link)
        from slot in link.Wait.In.In.Slots.Part(0, 3).Rows
        select new Reckoning(link.Wait.In.In, LinkBody(link), Final(link, slot.Number), Reckoned.Same, 0, Nowhere(), Nowhere(), null, ZeroOf(), Marks.Kernel(), Marks.Kernel());

    [Rule]
    static Facts<Reckoning> AsTheyAre(Table<LinksFacts> links, Table<Inside> parts, Table<Slot> slots) =>
        from link in links.Rows
        where link.IsPassing && GivesValue(link) && !IsTurnedRound(link) && !IsTurned(link)
        from output in link.Wait.Wait.Rule.Root.Second
        join part in parts.Rows on output equals part.Of
        where part.Place == 1
        from slot in link.Wait.In.In.Slots.Part(0, 3).Rows
        select new Reckoning(link.Wait.In.In, LinkBody(link), Final(link, slot.Number), Reckoned.Same, 0, Nowhere(), Nowhere(), null, WordOf(part.Part, slot.Number), Marks.Kernel(), Marks.Kernel());

    [Rule]
    static Facts<Reckoning> Turned(Table<LinksFacts> links, Table<Inside> parts, Table<Slot> slots) =>
        from link in links.Rows
        where link.IsPassing && IsTurned(link)
        from output in link.Wait.Wait.Rule.Root.Second
        join part in parts.Rows on output equals part.Of
        where part.Place == 1
        from slot in link.Wait.In.In.Slots.Part(0, 3).Rows
        let at = slot.Number
        select new Reckoning(
            link.Wait.In.In, LinkBody(link), Final(link, at), at == 0 ? Reckoned.Same : Reckoned.Operation, at == 0 ? 0 : (int)BinaryKind.Xor, Nowhere(), Nowhere(), null, WordOf(part.Part, at),
            at == 0 ? Marks.Kernel() : MostOf(), Marks.Kernel());

    // With both values turned round, the second and the third change places, and the first is what the last word that changes anything was.
    [Rule]
    static Facts<Reckoning> TurnedRound(Table<LinksFacts> links, Table<Inside> parts, Table<Slot> slots) =>
        from link in links.Rows
        where link.IsPassing && IsTurnedRound(link)
        from output in link.Wait.Wait.Rule.Root.Second
        join part in parts.Rows on output equals part.Of
        where part.Place == 1
        from slot in link.Wait.In.In.Slots.Part(0, 5).Rows
        let at = slot.Number
        let value = part.Part
        select new Reckoning(
            link.Wait.In.In, LinkBody(link), at < 3 ? Final(link, at) : Temp(link.Wait.Wait.Rule.Root, at - 3),
            Reckoned.Operation, at == 3 ? (int)BinaryKind.Subtract : at == 4 ? (int)BinaryKind.Add : (int)BinaryKind.Xor, Nowhere(), Nowhere(), null,
            at == 0 ? Temp(link.Wait.Wait.Rule.Root, 1) : at == 1 ? WordOf(value, 2) : at == 2 ? WordOf(value, 1) : at == 3 ? WordOf(value, 2) : WordOf(value, 0),
            at == 3 ? WordOf(value, 1) : at == 4 ? Temp(link.Wait.Wait.Rule.Root, 0) : MostOf(), Marks.Kernel());
}

// Which form a kernel has in which facts spread without rounds.

[Fact(Combine.Any)] public readonly partial record struct NeedsFences(Ref<SpreadRepeat> In);

[Fact(Combine.Any)] public readonly partial record struct HasSpreadLinks(Ref<SpreadRepeat> In);

[Fact(Combine.Any)] public readonly partial record struct HasPassingLinks(Ref<SpreadRepeat> In);

/// <summary>For whoever records that kernel: what it needs. See <see cref="SpreadForm"/>.</summary>
/// <param name="Step">The number of the repeat among the steps of the plan.</param>
[Fact(Combine.Any)] public readonly partial record struct SpreadVariant(Ref<Partition> In, int Step, int Form);

[Stage(Reads = [typeof(SpreadRepeat), typeof(Awaiting), typeof(LinksFacts), typeof(SpreadsValues), typeof(Together), typeof(Partition)])]
public static class SpreadForms
{
    static int If(bool holds, SpreadForm form) => holds ? (int)form : 0;

    [Rule] static Facts<NeedsFences> Unsure(Table<Awaiting> waits) => from wait in waits.Rows where !wait.IsLast select new NeedsFences(wait.In);

    [Rule] static Facts<HasSpreadLinks> Linked(Table<LinksFacts> links) => from link in links.Rows select new HasSpreadLinks(link.Wait.In);

    [Rule] static Facts<HasPassingLinks> Passing(Table<LinksFacts> links) => from link in links.Rows where link.IsPassing select new HasPassingLinks(link.Wait.In);

    // Where little comes of a whole while, it may stop, so that shortcuts help it. Values make rows be found again.
    [Rule]
    static Facts<SpreadVariant> Variants(Table<SpreadRepeat> repeats) =>
        from repeat in repeats.Rows
        select new SpreadVariant(
            repeat.In, repeat.Step,
            If(repeat.NeedsFences, SpreadForm.Fences) | If(repeat.Rules.SpreadsValues, SpreadForm.Ring) | If(repeat.HasSpreadLinks, SpreadForm.Stops) | If(repeat.HasPassingLinks, SpreadForm.Passing));
}
