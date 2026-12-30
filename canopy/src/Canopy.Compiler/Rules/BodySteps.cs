using Canopy.Compiler.Division;
using Canopy.Compiler.Plan;

namespace Canopy.Compiler.Rules;

// What the bodies of kernels are made of. What a body has to do is said by tasks about the plan. From them comes what it computes, what the
// variables of the plan mean in it, and what happens in it in its order. All of that is said with nodes of the plan and with the names of
// columns, so nothing has a number here.

/// <summary>What a body computes that is no expression of the plan has the number of the node that it is for, and what it is for that.</summary>
/// <param name="Role">One of those in <see cref="Marks"/>.</param>
public readonly record struct Mark(int Of, int Role);

public static class Marks
{
    /// <summary>The row that another one came from, and the row that a step gives.</summary>
    public const int Owner = 1, Member = 2;

    /// <summary>What a step tests.</summary>
    public const int Test = 3;

    /// <summary>For a member that is a place among the rows of buckets, the row there.</summary>
    public const int Row = 4;

    /// <summary>The numbers 0 and 1.</summary>
    public const int Zero = 5, One = 6;

    /// <summary>
    /// For each of up to two sides: the first of the rows that a step gives, and how many there are. Then what these come from if they are in
    /// buckets: how many rows are, the bucket, the one after it, and where that begins.
    /// </summary>
    public const int Start = 8, Count = 9, All = 10, Bucket = 11, Next = 12, End = 13, OfSide = 8;

    /// <summary>What is not so if the value is, and a value with 64 bits.</summary>
    public const int Inverse = 14, Wide = 15;

    /// <summary>For each word of the keys: what a row has there, what is looked for, and whether they are the same.</summary>
    public const int Has = 32, Wanted = 33, IsSame = 34, OfWord = 3;

    /// <summary>Where the rows of a key begin and end in a list that is met. The next one is the second.</summary>
    public const int MetFirst = 500;

    /// <summary>
    /// What a mark is of that is not of a node: the kernel's row, the table that a body finishes, one of that table's columns, or nothing,
    /// as it is only a number, which is its role. All of them are here, so that no two are the same.
    /// </summary>
    public const int OfKernel = -1, OfTable = -2, OfTableColumn = -3, Literal = -4, OfUnited = -5, OfSpread = -6;

    /// <summary>The row that the kernel is at.</summary>
    public static Mark Kernel() => new(OfKernel, 0);
}

public enum Reckoned
{
    /// <summary>A leaf of the value of the node. The number says which.</summary>
    Leaf,

    /// <summary>The number that the column has at a row, which is the first operand.</summary>
    Column,

    /// <summary>The same where there may be no such row, and for columns that have 64 bits or say whether something is so.</summary>
    ColumnOrNothing, WideColumn, Flag,

    /// <summary>What the column has there, as it is stored.</summary>
    Stored,

    /// <summary>The second operand if the first holds, and otherwise the third.</summary>
    Choice,

    /// <summary>The number itself, the same with 64 bits, how many rows there are, and the row that the kernel is at.</summary>
    Number, WideNumber, Rows, Here,

    /// <summary>The row whose list a kernel goes through.</summary>
    Walked,

    /// <summary>A row that was met before the body: the number says which.</summary>
    Met,

    /// <summary>Whether the first operand is false, and that operand with 64 bits and with 32.</summary>
    Not, Wide, Narrow,

    /// <summary>What an operation makes of two operands. The number is the <see cref="BinaryKind"/>.</summary>
    Operation,

    /// <summary>
    /// One of the words that the node, a step, looks for. The number says which among all of its keys.
    /// </summary>
    Word,

    /// <summary>The bucket among as many as the first operand says for what the node looks for. The number is that of the side. The column is where the buckets begin.</summary>
    Bucket,

    /// <summary>The same for the keys of the rows that it looks for.</summary>
    OwnBucket,

    /// <summary>Whether the row at a place, which is the first operand, among those of all buckets has the keys that the node looks for. The other column has these rows.</summary>
    HasKey,

    /// <summary>The row at such a place.</summary>
    RowOf,

    // What only bodies with lines have. See Lines.cs.

    /// <summary>Whether the first operand refers to a row, and whether such a row is one of those that are picked as if at random.</summary>
    IsRow, IsSampled,

    /// <summary>The place of an entry, which is the second operand, among those of the row that the first is. The number says how many each row has.</summary>
    Entry,

    /// <summary>The value of the node. If the number is 1, some variables in it are what <see cref="Supposed"/> says.</summary>
    Under,

    /// <summary>The number of the state that the first operand is, and the state that has the first operand as its number. It is of the same type as the node.</summary>
    NumberOfState, State,

    /// <summary>The first operand itself.</summary>
    Same,

    /// <summary>Zero, of the type of the node.</summary>
    Nought,

    // What only kernels of repeats whose facts spread have. See SpreadBodies.cs.

    /// <summary>That something holds, and whether the column, one bit for each row, has that of the row that is the first operand.</summary>
    True, False, Bit,

    /// <summary>The first operand as a number that is not less than zero, such a number itself, and a word that orders the value of the node. The number says which.</summary>
    Unsigned, Word32, Order,

    /// <summary>The row that waits for what is new.</summary>
    Member,

    // Where lists are met.

    /// <summary>
    /// Where the rows of the key that the node looks for begin, or end, among those from the first operand to before the second. The column has
    /// where buckets begin and the other the rows in them.
    /// </summary>
    KeyFirst, KeyAfter,

    /// <summary>Which owner the row, the first operand, belongs to, among rows of which the column says where each owner's begin.</summary>
    SharedOwner,
}

/// <summary>Something that a body computes.</summary>
[Fact(Combine.Any)] public readonly partial record struct Reckoning(Ref<Partition> In, Label Body, Mark Is, Reckoned As, int Number, Label Column, Label Other, Ref<Node>? Node, Mark A, Mark B, Mark C);

public enum BoundAs
{
    /// <summary>What the columns have at a row. The first of them is named.</summary>
    Read,

    /// <summary>What is kept of it with the rows of the node, a relation, at a row.</summary>
    Kept,

    /// <summary>That row itself.</summary>
    Row,

    /// <summary>The value of the node.</summary>
    Value,

    /// <summary>What there is in the node, which has something.</summary>
    Inner,

    /// <summary>What is taken from the node, which has something, once it is used.</summary>
    Taken,

    /// <summary>What a row of the solution that the node is finds of it, which is said by <see cref="HeldFor"/>.</summary>
    Held,

    /// <summary>What the mark is.</summary>
    Marked,
}

/// <summary>When something is said in a body: the number of its step, then what the step goes on with, and then the order of what is said for one.</summary>
public readonly record struct Moment(int Place, int Part, int Order);

/// <summary>What a variable of the plan means in a body from some time on.</summary>
[Fact(Combine.Any)] public readonly partial record struct Binding(Ref<Partition> In, Label Body, Moment At, Ref<Node> Variable, BoundAs As, Ref<Node>? Node, Mark Row, Label Column);

public enum Happening
{
    /// <summary>The row is left out unless this holds.</summary>
    Require,

    /// <summary>All that follows is done for each of so many rows from the first on. The row is the third mark.</summary>
    Over,

    /// <summary>The rows that the node, a step, looks for are found by halves among those that are in their order. The marks are the first and how many. The number of the side is the part.</summary>
    Search,

    /// <summary>
    /// All that follows is done for each row of the list with the hash of what the node, a step, looks for. The column has where the lists begin and
    /// the kept one which row is after each. The row is the third mark.
    /// </summary>
    Chain,

    /// <summary>The next part of the rule is for so many rows from the first on, or for the list that begins with what the node looks for.</summary>
    Go, Follow,

    /// <summary>The fact that the node emits is put in.</summary>
    Insert,

    /// <summary>The row is left out unless some row in the bucket of what the node looks for has the same keys.</summary>
    RequireAny,

    /// <summary>This is given, or all parts of the value of the node, or the words that order it.</summary>
    Give, GiveValue, GiveWords,

    /// <summary>The same for words by which the largest value comes first.</summary>
    GiveInverted,

    /// <summary>What the column, a place for the value that the node is, has at the row that is the first mark, is given: a total, or a value that is there as its word.</summary>
    GiveTotal, GiveBest,

    /// <summary>It is noted in the column that there is something about the row that is the first mark.</summary>
    Note,

    /// <summary>The value of the node is added there, or takes the place of a smaller or a larger one.</summary>
    AddTo, Raise, Lower,

    /// <summary>The value of the fact that the node emits is the only one of that row. If there is another one, that is a problem of the program.</summary>
    Claim,

    // What only bodies with lines have. What gives something gives it as the third mark. See Lines.cs.

    /// <summary>All leaves of a value are given.</summary>
    GiveAll,

    /// <summary>The first mark is stored at the row that the second is, as a number or with all parts of its value.</summary>
    Put, PutAll,

    /// <summary>The value of the node, a variable, is stored for the row of the kernel, and what it is a set of is remembered.</summary>
    PutVariable,

    /// <summary>What a column that the kernel changes has now. If the number is 1 there may be no such row, and if it is 2 it says whether something is so.</summary>
    See,

    /// <summary>What a column has as soon as there is something, or after some time. And what it had before one was taken from it.</summary>
    Await, TakeOne,

    /// <summary>
    /// Bits are added to those that a column has, and a number is added to what it has, which is given as it was. If the number of the line is 1, that
    /// is in order with what was written, which only CUDA can say. Only cards do these.
    /// </summary>
    Unite, Gain,

    /// <summary>
    /// A list to be met: the number says which, the column has the values of its rows, the first two marks where it begins and ends, and the third
    /// is the row at a place in it from then on.
    /// </summary>
    MeetSide,

    /// <summary>All that follows is done for each value that all lists have, of as many as the number says, and each row with it of each.</summary>
    Meet,

    /// <summary>
    /// The rows of the lists are counted, of as many as the number says: the row is left out if there are none, and what the rule adds up from then
    /// on is added so many times over.
    /// </summary>
    CountMeet,

    /// <summary>
    /// A list that stays while the loop that follows goes on: the column and the first two marks are as in <see cref="MeetSide"/>, and the number
    /// is that of the list, plus 256 times how many lists the node, a near join, meets.
    /// </summary>
    KeepList,

    /// <summary>A variable that changes, what it is from now on, and what it is now.</summary>
    Vary, Set, Look,

    /// <summary>The same for each leaf of a value.</summary>
    VaryAll, SetAll, LookAll,

    /// <summary>Room for as many numbers as the number says, one of them, and what one is from now on.</summary>
    Room, From, Into,

    /// <summary>What follows is done again and again, up to its end. Where <see cref="While"/> comes in it, that is over if its mark does not hold.</summary>
    Loop, While,

    /// <summary>What follows up to its end is only done if the mark holds.</summary>
    When, End,

    /// <summary>
    /// What the node, an output, emits goes after what the rows before gave the result with that number, or is stored in any case and only counts if
    /// the first mark holds. And the bytes that it writes go there.
    /// </summary>
    Make, MakeIf, Write,

    /// <summary>The pieces that the node writes are stored for the row that is the first mark. If the number is 1 and the second mark does not hold, they have no length.</summary>
    PutPieces,

    /// <summary>The kernel is done with the row.</summary>
    Stop,

    // What only kernels of repeats whose facts spread have. See SpreadBodies.cs.

    /// <summary>The node is taken as true. If the number is 1, it is what the columns have at the row that is the first mark.</summary>
    Assume,

    /// <summary>
    /// If the first mark holds, the row that is the second one gets its bit in the column, or a value: that of the node or of the field, if it is better than what it has.
    /// </summary>
    SetBit, SetWord,

    /// <summary>For searches from many starts: the search of a parameter begins with a row and its word. The row is the second mark, the parameter the third.</summary>
    Start,

    /// <summary>The row is counted if the first mark holds, for the part with the number.</summary>
    Count,

    /// <summary>
    /// All that follows is done for each member of a set that is a list: the column has which row is after each, the first mark is its first, the
    /// second whether it is unknown and the third how many rows there are then. The row is the node's member mark.
    /// </summary>
    AlongSet,

    /// <summary>The next part of the rule is for the list that begins with the first mark.</summary>
    FollowFrom,

    /// <summary>The row is left out if the fact that the node emits is in its growing table.</summary>
    RequireUnknown,

    /// <summary>
    /// What the node, an output, emits is put together with that of all rows before it, if the first mark holds. The number is four times how, and 1,024 times which of the kernel's results
    /// gets the row in the end.
    /// </summary>
    PutTogether,
}

/// <summary>How many of the members of an unknown set are enough for a step, which is gone over in a rule that gives only so many.</summary>
[Fact(Combine.Only)] public readonly partial record struct CutSet(Ref<Node> Members, int Most);

/// <summary>A task that asks for the members of a set, what gives the set, its variable and the fact whose members they are.</summary>
[Fact(Combine.Any)] public readonly partial record struct SetAt(Ref<BodyTask> Of, Ref<Node> Set, Ref<Node> Member, Ref<Declared> Fact);

/// <summary>For a part of a rule that begins with rows of a step: which of them is after each, where they are no run.</summary>
[Fact(Combine.Only)] public readonly partial record struct Walks(Ref<Partition> In, Label Body, Label Next);

/// <summary>Something that happens in a body.</summary>
/// <param name="Number">For some, the number of the side.</param>
/// <param name="Field">What it is about in place of the node: what is kept for a column of a table.</param>
/// <param name="Kept">Where that is, at the row that the body begins with: the first of the columns that have something of it.</param>
[Fact(Combine.Any)] public readonly partial record struct Happens(Ref<Partition> In, Label Body, Moment At, Happening Do, int Number, Label Column, Mark A, Mark B, Mark C, Ref<Node>? Node, Ref<Field>? Field, Label Kept);

/// <summary>What a variable is in a value that a body computes, if that is not what it is in the rest of the body.</summary>
[Fact(Combine.Any)] public readonly partial record struct Supposed(Ref<Partition> In, Label Body, Mark Of, Ref<Node> Variable, Mark Is);

/// <summary>A task of a body, or what is still to be done with a row that one has found.</summary>
/// <param name="Part">0 for the task itself.</param>
[Fact(Combine.Any)] public readonly partial record struct BodyTask(Ref<Partition> In, Label Body, int Place, int Part, Task Do, Ref<Node> Node, int Number);

/// <summary>That a task comes from pairs that nobody stores. See <see cref="SharedPairs"/>.</summary>
[Fact(Combine.Any)] public readonly partial record struct ReadsSharedPairs(Ref<Doing> Of);

/// <summary>For the rows that a body begins with, or a step that has given the row at hand: the next step of which the latter is said.</summary>
[Fact(Combine.Min)] public readonly partial record struct NextCame(Ref<Doing> Of, int Place);

/// <summary>Where the commands are that have put the rows into buckets which a step looks for.</summary>
[Fact(Combine.Only)] public readonly partial record struct BucketsAt(Ref<Seek> Side, int Place);

/// <summary>That what a rule gives goes to the place of a row's group, because linked rows have the fact together. See <see cref="Uniting"/>.</summary>
/// <param name="Fact">Its number among the facts that repeats make.</param>
[Fact(Combine.Only)] public readonly partial record struct GoesToGroup(Ref<Node> Output, int Fact);

/// <summary>That the rows which a join or a read looks for still come in rounds, so that they are in lists that get longer with them.</summary>
[Fact(Combine.Any)] public readonly partial record struct IsChainJoin(Ref<Node> Join);

/// <summary>A side of a join whose rows still come in rounds.</summary>
[Fact(Combine.Union)] public readonly partial record struct IsChainSide(Ref<Node> Join, int Number);

/// <summary>Where the first task is that comes from a row that an earlier step gave.</summary>
[Fact(Combine.Min)] public readonly partial record struct FirstCame(Ref<Partition> In, Label Body, int Place);

/// <summary>For a task of a body that comes from the rows of earlier steps: the row that the body began with.</summary>
[Fact(Combine.Only)] public readonly partial record struct RootRow(Ref<BodyTask> Of, Mark Is);

/// <summary>That a task is in a body of a part of a rule that is at once.</summary>
[Fact(Combine.Any)] public readonly partial record struct IsInFlow(Ref<Doing> Of);

[Fact(Combine.Any)] public readonly partial record struct IsFlowTask(Ref<BodyTask> Of);

/// <summary>How many rows were met before the one that a task of such a body is about.</summary>
[Fact(Combine.Sum)] public readonly partial record struct MetBefore(Ref<Doing> Of, long Count);

[Stage(
    Reads = [
        typeof(AtOnceBody),
        typeof(Partition), typeof(Node), typeof(Inside), typeof(Owner), typeof(Together), typeof(Typed), typeof(Field), typeof(Declared), typeof(Name), typeof(Slot), typeof(Doing), typeof(Seek), typeof(SideStep),
        typeof(IsSearched), typeof(IsMetInOrder), typeof(IsSharedSide), typeof(IsInForeign), typeof(SameSide), typeof(UnitedRepeat), typeof(GrownFact), typeof(IsLookedFor), typeof(StillGrows), typeof(FactRead),
        typeof(GrownOf), typeof(CutAt), typeof(SetSource)])]
public static class Arrivals
{
    internal static bool HasCome(Task task) => task is Task.Enter or Task.At;

    /// <summary>Whether a task goes over other rows, one after another. What gives members does, and gives each with the row that it is for.</summary>
    internal static bool GoesOnRows(Task task) => task is Task.GoOver or Task.GiveMembers;

    [Rule]
    static Facts<CutSet> Cut(Table<Node> nodes, Table<CutAt> cuts) =>
        from members in nodes.Rows
        where members.Kind == NodeKind.Members
        from member in members.Third
        join cut in cuts.Rows on new { Rule = members.Owner.Root, Member = member } equals new { cut.Rule, cut.Member }
        select new CutSet(members, cut.Most);

    [Rule]
    static Facts<NextCame> Next(Table<Doing> all, Table<Doing> others) =>
        from one in all.Rows
        where one.Do is Task.Bind or Task.BindNew || HasCome(one.Do)
        join other in others.Rows on new { one.In, one.Body } equals new { other.In, other.Body }
        where HasCome(other.Do) && other.Place > one.Place
        select new NextCame(one, other.Place);

    [Rule] static Facts<FirstCame> CameFirst(Table<Doing> all) => from one in all.Rows where HasCome(one.Do) select new FirstCame(one.In, one.Body, one.Place);

    [Rule]
    static Facts<RootRow> Roots(Table<BodyTask> all, Table<FirstCame> first, Table<Doing> others) =>
        from one in all.Rows
        where !one.IsFlowTask
        join came in first on new { one.In, one.Body } equals new { came.In, came.Body }
        join other in others.Rows on new { came.In, came.Body, came.Place } equals new { other.In, other.Body, other.Place }
        where HasCome(other.Do)
        select new RootRow(one, new Mark(other.Node.Number, Marks.Owner));

    [Rule]
    static Facts<IsInFlow> InFlow(Table<Doing> all, Table<AtOnceBody> bodies) =>
        from one in all.Rows join body in bodies.Rows on new { one.In, one.Body } equals new { body.In, body.Body } select new IsInFlow(one);

    [Rule]
    static Facts<IsFlowTask> FlowTasks(Table<BodyTask> all, Table<AtOnceBody> bodies) =>
        from one in all.Rows join body in bodies.Rows on new { one.In, one.Body } equals new { body.In, body.Body } select new IsFlowTask(one);

    [Rule]
    static Facts<MetBefore> CameBefore(Table<Doing> all, Table<Doing> others) =>
        from one in all.Rows
        where one.IsInFlow && HasCome(one.Do)
        join other in others.Rows on new { one.In, one.Body } equals new { other.In, other.Body }
        where HasCome(other.Do)
        select new MetBefore(one, other.Place < one.Place ? 1L : 0L);

    [Rule] static Facts<BodyTask> Own(Table<Doing> all) => from one in all.Rows select new BodyTask(one.In, one.Body, one.Place, 0, one.Do, one.Node, one.Number);

    [Rule]
    static Facts<GoesToGroup> ToGroups(Table<UnitedRepeat> repeats, Table<Owner> owners) =>
        from one in repeats.Rows
        join rule in owners.Rows on one.Rules equals rule.In
        from output in rule.Root.Second
        select new GoesToGroup(output, one.Fact.Number);

    static bool IsBucketed(Ref<Seek> side) => !side.IsSearched;

    /// <summary>Which side of a join a task looks for rows of: a turned one, whose number is below zero, for rows of the first.</summary>
    internal static int TurnOf(int number) => number < 0 ? 1 : 0;

    /// <summary>The number of the rows that a task goes over, which for a turned join is written below zero.</summary>
    internal static int PlaceOf(int number) => number < 0 ? -1 - number : number;


    internal static bool IsChain(Ref<Seek> side) => side.IsLookedFor && side.Relation.StillGrows;

    // The same for the rows that refer to the row that a new fact is about.
    [Rule] static Facts<IsChainJoin> ChainReads(Table<FactRead> reads) => from one in reads.Rows where one.Leaf.StillGrows select new IsChainJoin(one.Read);

    [Rule] static Facts<IsChainSide> ChainJoins(Table<Seek> sides) => from side in sides.Rows where IsChain(side) && side.User.Kind == NodeKind.Join select new IsChainSide(side.User, side.Number);

    /// <summary>A bucket has only rows that meet their conditions.</summary>
    [Rule]
    static Facts<BodyTask> OfFound(Table<Doing> all, Table<Seek> sides, Table<SideStep> steps) =>
        from one in all.Rows
        where one.Node.Kind == NodeKind.Join && (GoesOnRows(one.Do) || HasCome(one.Do))
        join side in sides.Rows on new { User = one.Node, Number = TurnOf(one.Number) } equals new { side.User, side.Number }
        join step in steps.Rows on new { side.User, side.Number } equals new { step.User, step.Number }
        select new BodyTask(one.In, one.Body, one.Place, step.Step.Number + 1, (IsBucketed(side) && !IsChain(side)) || one.Do == Task.At ? Task.Define : Task.Run, step.Step, 0);

    [Rule] static Facts<BucketsAt> OwnBuckets(Table<Seek> sides) => from side in sides.Rows where side.IsMetInOrder || (!side.IsSearched && !side.IsSharedSide) select new BucketsAt(side, Times.Of(side.User.Number, 2 * side.Number));

    [Rule]
    static Facts<BucketsAt> OtherBuckets(Table<Seek> sides, Table<SameSide> same) =>
        from side in sides.Rows
        where !side.IsSearched && side.IsSharedSide
        join one in same.Rows on new { side.User, side.Number } equals new { one.User, one.Number }
        select new BucketsAt(side, Times.Of(one.First.Number, 2 * one.FirstNumber));
}

/// <summary>A variable that the rows of a relation keep.</summary>
[Fact(Combine.Union)] public readonly partial record struct IsThereAt(Ref<Node> Relation, Ref<Node> Variable);

/// <summary>A column of a fact that a body is about, whose rows are nested in rows of another one, and the column that the body is handed for it.</summary>
[Fact(Combine.Any)] public readonly partial record struct NestedHanded(Ref<BodyTask> Of, int Column, Ref<Declared> In, bool IsOptional, Label Is);

/// <summary>The last such column before one, and the last of all.</summary>
[Fact(Combine.Max)] public readonly partial record struct NestedHandedBefore(Ref<NestedHanded> Of, int Column);

[Fact(Combine.Max)] public readonly partial record struct LastNestedHanded(Ref<BodyTask> Of, int Column);

/// <summary>Finds what the nesting of rows that are about to be merged comes from.</summary>
[Stage(Reads = [typeof(Partition), typeof(BodyTask), typeof(Node), typeof(Declared), typeof(Typed), typeof(Field), typeof(HandedTo), typeof(Name), typeof(Slot)])]
public static class NestingOfBodies
{
    static Ref<Typed> Inner(Ref<Typed> type) => type.Form == TypeForm.Optional && type.Of is { } of ? of : type;

    [Rule]
    static Facts<NestedHanded> Columns(Table<BodyTask> all, Table<HandedTo> handed) =>
        from one in all.Rows
        where one.Do == Task.GiveDepth
        from fact in one.Node.Declared
        from field in fact.Columns.Rows
        let type = Inner(field.Type)
        where type.Form == TypeForm.Ref
        from table in type.Declared
        where table.Nesting > 0
        let column = fact.Columns.IndexOf(field) ?? 0
        join given in handed.Rows on new { one.In, one.Body } equals new { given.In, given.Body }
        where given.Place == Labels.PartOf(column, 0)
        select new NestedHanded(one, column, table, field.Type.Form == TypeForm.Optional, given.Is);

    [Rule]
    static Facts<NestedHandedBefore> Before(Table<NestedHanded> all) => from one in all.Rows join other in all.Rows on one.Of equals other.Of where other.Column < one.Column select new NestedHandedBefore(one, other.Column);

    [Rule] static Facts<LastNestedHanded> Last(Table<NestedHanded> all) => from one in all.Rows select new LastNestedHanded(one.Of, one.Column);
}

[Stage(
    Reads = [
        typeof(Partition), typeof(Node), typeof(Inside), typeof(Owner), typeof(Together), typeof(Typed), typeof(Field), typeof(Declared), typeof(Name), typeof(Slot), typeof(Doing), typeof(Keeps),
        typeof(NextCame), typeof(BodyTask), typeof(Seek), typeof(SideKey), typeof(SideRows), typeof(FactRead), typeof(IsSearched), typeof(IsMetInOrder), typeof(IsLookedFor), typeof(StillGrows), typeof(IsChainJoin), typeof(IsChainSide), typeof(WordsOfSide), typeof(BucketsAt), typeof(OrderKey), typeof(NeededTotal), typeof(GoesToGroup),
        typeof(MetWith), typeof(IsMeeting), typeof(MetPlace), typeof(MetSides), typeof(MetOrder), typeof(OnlyCounted), typeof(KeepsLists), typeof(LoopBelow), typeof(ListVaries),
        typeof(HandedTo), typeof(TableColumn), typeof(NestedHanded), typeof(NestedHandedBefore), typeof(LastNestedHanded), typeof(GrownOf), typeof(GrownFact), typeof(IsOnlyGoneThrough), typeof(ReferenceList), typeof(IsInFlow), typeof(IsFlowTask), typeof(MetBefore), typeof(RootRow), typeof(SetSource), typeof(IsListSet), typeof(CutSet), typeof(SharedPairs), typeof(ReadsSharedPairs)])]
public static class BodyTelling
{
    // The order of what is said for one step.

    const int Finds = 0, Opens = 2, Binds = 3, Tests = 4;

    static Label Nowhere() => new(Parameter.RowNumber, 0, 0);

    static Mark Of(Ref<Node> node, int role) => new(node.Number, role);

    /// <summary>The row at hand before a step has given another one. After the last such step that is the row of the kernel.</summary>
    static Mark HandOf(Ref<Doing> one) => one.IsInFlow ? Marks.Kernel() : one.NextCame is { } next ? new Mark(next, Marks.Owner) : Marks.Kernel();

    [Rule]
    static Facts<ReadsSharedPairs> OfSharedPairs(Table<Doing> all, Table<SharedPairs> shared) =>
        from one in all.Rows
        where Arrivals.HasCome(one.Do)
        join pairs in shared.Rows on new { one.In, Place = Arrivals.PlaceOf(one.Number) } equals new { pairs.In, pairs.Place }
        select new ReadsSharedPairs(one);

    // Where nobody stores the pairs, the row's owner is found by where each owner's rows begin, and its row from where the owner's members do.

    static Label PlacesAt(Ref<Doing> one) => new(Parameter.ExpandPlaces, Arrivals.PlaceOf(one.Number), 0);

    // The starts are the second column that the command before the Expand wrote.
    static Label StartsAt(Ref<Doing> one) => new(Parameter.ApplyWrites, Arrivals.PlaceOf(one.Number) - 1, 1);

    const int BeginsAt = 60, FirstAt = 61, Further = 62;

    [Rule]
    static Facts<Reckoning> CameShared(Table<Doing> all) =>
        from one in all.Rows
        where Arrivals.HasCome(one.Do) && !one.IsInFlow && one.ReadsSharedPairs
        select new Reckoning(one.In, one.Body, Of(one.Node, Marks.Owner), Reckoned.SharedOwner, 0, PlacesAt(one), Nowhere(), null, HandOf(one), Marks.Kernel(), Marks.Kernel());

    [Rule]
    static Facts<Reckoning> SharedBegins(Table<Doing> all) =>
        from one in all.Rows
        where Arrivals.HasCome(one.Do) && !one.IsInFlow && one.ReadsSharedPairs
        select new Reckoning(one.In, one.Body, Of(one.Node, BeginsAt), Reckoned.Column, 0, PlacesAt(one), Nowhere(), null, Of(one.Node, Marks.Owner), Marks.Kernel(), Marks.Kernel());

    [Rule]
    static Facts<Reckoning> SharedFirst(Table<Doing> all) =>
        from one in all.Rows
        where Arrivals.HasCome(one.Do) && !one.IsInFlow && one.ReadsSharedPairs
        select new Reckoning(one.In, one.Body, Of(one.Node, FirstAt), Reckoned.Column, 0, StartsAt(one), Nowhere(), null, Of(one.Node, Marks.Owner), Marks.Kernel(), Marks.Kernel());

    [Rule]
    static Facts<Reckoning> SharedFurther(Table<Doing> all) =>
        from one in all.Rows
        where Arrivals.HasCome(one.Do) && !one.IsInFlow && one.ReadsSharedPairs
        select new Reckoning(one.In, one.Body, Of(one.Node, Further), Reckoned.Operation, (int)BinaryKind.Subtract, Nowhere(), Nowhere(), null, HandOf(one), Of(one.Node, BeginsAt), Marks.Kernel());

    [Rule]
    static Facts<Reckoning> SharedRow(Table<Doing> all) =>
        from one in all.Rows
        where Arrivals.HasCome(one.Do) && !one.IsInFlow && one.ReadsSharedPairs
        select new Reckoning(one.In, one.Body, Of(one.Node, Marks.Member), Reckoned.Operation, (int)BinaryKind.Add, Nowhere(), Nowhere(), null, Of(one.Node, FirstAt), Of(one.Node, Further), Marks.Kernel());

    [Rule]
    static Facts<Reckoning> Came(Table<Doing> all) =>
        from one in all.Rows
        where Arrivals.HasCome(one.Do) && !one.IsInFlow && !one.ReadsSharedPairs
        from slot in one.In.Slots.Part(Marks.Owner, 2).Rows
        select new Reckoning(
            one.In, one.Body, Of(one.Node, slot.Number), Reckoned.Column, 0, new Label(slot.Number == Marks.Owner ? Parameter.ExpandOwner : Parameter.ExpandRow, Arrivals.PlaceOf(one.Number), 0), Nowhere(), null, HandOf(one),
            Marks.Kernel(), Marks.Kernel());

    // The rows that a body begins with.

    [Rule]
    static Facts<Binding> OfTable(Table<Doing> all) =>
        from one in all.Rows
        where one.Do == Task.Bind && one.Node.Kind == NodeKind.Scan
        from row in one.Node.First
        select new Binding(one.In, one.Body, new Moment(one.Place, 0, Binds), row, BoundAs.Row, null, HandOf(one), Nowhere());

    [Rule]
    static Facts<Binding> OfRows(Table<Doing> all, Table<Keeps> kept) =>
        from one in all.Rows
        where one.Do == Task.Bind && one.Node.Kind != NodeKind.Scan
        join variable in kept.Rows on one.Node equals variable.Relation
        select new Binding(one.In, one.Body, new Moment(one.Place, 0, Binds), variable.Variable, BoundAs.Kept, one.Node, HandOf(one), Nowhere());

    // Steps.

    static bool HasTest(Ref<BodyTask> one) => one.Do == Task.Run && one.Node.Kind is NodeKind.Filter or NodeKind.Present;

    [Rule]
    static Facts<Reckoning> OfTests(Table<BodyTask> all) =>
        from one in all.Rows
        where HasTest(one)
        from tested in one.Node.Second
        select new Reckoning(one.In, one.Body, Of(one.Node, Marks.Test), Reckoned.Leaf, 0, Nowhere(), Nowhere(), tested, Marks.Kernel(), Marks.Kernel(), Marks.Kernel());

    static bool IsTested(Ref<BodyTask> one) => HasTest(one) || (one.Do == Task.Run && one.Node.Kind == NodeKind.Fewer);

    [Rule]
    static Facts<Happens> Requires(Table<BodyTask> all) =>
        from one in all.Rows
        where IsTested(one)
        select new Happens(one.In, one.Body, new Moment(one.Place, one.Part, Tests), Happening.Require, 0, Nowhere(), Of(one.Node, Marks.Test), Marks.Kernel(), Marks.Kernel(), null, null, Nowhere());

    static bool IsRunOrDefined(Task task) => task is Task.Run or Task.Define;

    [Rule]
    static Facts<Binding> Names(Table<BodyTask> all) =>
        from one in all.Rows
        where IsRunOrDefined(one.Do) && one.Node.Kind == NodeKind.Let
        from variable in one.Node.Second
        select new Binding(one.In, one.Body, new Moment(one.Place, one.Part, Binds), variable, BoundAs.Value, one.Node.Third, Marks.Kernel(), Nowhere());

    [Rule]
    static Facts<Binding> Inner(Table<BodyTask> all) =>
        from one in all.Rows
        where IsRunOrDefined(one.Do) && one.Node.Kind == NodeKind.Present
        from variable in one.Node.Third
        select new Binding(one.In, one.Body, new Moment(one.Place, one.Part, Binds), variable, BoundAs.Inner, one.Node.Second, Marks.Kernel(), Nowhere());

    // Rows that a step gives.

    [Rule]
    static Facts<Reckoning> Ranges(Table<BodyTask> all) =>
        from one in all.Rows
        where (Arrivals.GoesOnRows(one.Do) || one.Do is Task.StoreRange or Task.HandOn) && one.Node.Kind == NodeKind.Expand
        from range in one.Node.Second
        from slot in one.In.Slots.Part(0, 2).Rows
        select new Reckoning(one.In, one.Body, Of(one.Node, Marks.Start + slot.Number), Reckoned.Leaf, slot.Number, Nowhere(), Nowhere(), range, Marks.Kernel(), Marks.Kernel(), Marks.Kernel());

    [Rule]
    static Facts<Happens> GoesOver(Table<BodyTask> all) =>
        from one in all.Rows
        where Arrivals.GoesOnRows(one.Do) && one.Node.Kind != NodeKind.Join && !one.Node.IsChainJoin && !one.Node.IsListSet
        select new Happens(one.In, one.Body, new Moment(one.Place, one.Part, Opens), Happening.Over, 0, Nowhere(), Of(one.Node, Marks.Start), Of(one.Node, Marks.Count), Of(one.Node, Marks.Member), null, null, Nowhere());

    [Rule]
    static Facts<Happens> GoesOverJoined(Table<BodyTask> all) =>
        from one in all.Rows
        where Arrivals.GoesOnRows(one.Do) && one.Node.Kind == NodeKind.Join && !one.Node.IsChainSide.Contains(Arrivals.TurnOf(one.Number)) && !MetJoins.IsOfMeet(one.Node)
        select new Happens(one.In, one.Body, new Moment(one.Place, one.Part, Opens), Happening.Over, 0, Nowhere(), Of(one.Node, StartRole(one)), Of(one.Node, CountRole(one)), Of(one.Node, Marks.Member), null, null, Nowhere());

    static bool HasMember(Ref<BodyTask> one) => Arrivals.GoesOnRows(one.Do) || Arrivals.HasCome(one.Do);

    [Rule]
    static Facts<Binding> Members(Table<BodyTask> all) =>
        from one in all.Rows
        where HasMember(one) && one.Node.Kind == NodeKind.Expand
        from row in one.Node.Third
        select new Binding(one.In, one.Body, new Moment(one.Place, one.Part, Binds), row, BoundAs.Row, null, Of(one.Node, Marks.Member), Nowhere());

    // Rows that a step looks for. They are found by halves, or in the bucket of their keys.

    static int StartRole(Ref<BodyTask> one) => Marks.Start + Marks.OfSide * Arrivals.TurnOf(one.Number);

    static int CountRole(Ref<BodyTask> one) => Marks.Count + Marks.OfSide * Arrivals.TurnOf(one.Number);

    static int RoleOf(Ref<Seek> side, int role) => role + Marks.OfSide * side.Number;

    /// <summary>Whether a task has to know which rows there are. Whether there are any in a bucket is found one by one.</summary>
    static bool FindsRows(Ref<BodyTask> one, Ref<Seek> side) =>
        Arrivals.GoesOnRows(one.Do) || one.Do is Task.StoreRange or Task.HandOn || (one.Do == Task.Run && (one.Node.Kind == NodeKind.Fewer || (one.Node.Kind == NodeKind.Exists && side.IsSearched)));

    /// <summary>Whether a side is the one that a task looks for. A step that is no join asks for all of its sides.</summary>
    static bool IsAsked(Ref<BodyTask> one, Ref<Seek> side) => one.Node.Kind != NodeKind.Join || side.Number == Arrivals.TurnOf(one.Number);

    static Label StartOf(Ref<Partition> target, int place) => new(target.Target == Target.Cpu ? Parameter.LookupStart : Parameter.GatherStart, place + 1, 0);

    static Label MembersOf(Ref<Partition> target, int place) => new(target.Target == Target.Cpu ? Parameter.LookupMembers : Parameter.GatherMembers, place + 1, 0);

    [Rule]
    static Facts<Happens> Searches(Table<BodyTask> all, Table<Seek> sides) =>
        from one in all.Rows
        join side in sides.Rows on one.Node equals side.User
        where FindsRows(one, side) && side.IsSearched && IsAsked(one, side) && !MetJoins.Meets(one.Node)
        select new Happens(
            one.In, one.Body, new Moment(one.Place, one.Part, Finds + side.Number), Happening.Search, side.Number, Nowhere(), Of(one.Node, RoleOf(side, Marks.Start)), Of(one.Node, RoleOf(side, Marks.Count)), Marks.Kernel(), one.Node, null, Nowhere());

    /// <summary>What the rows of a bucket come from, one after another.</summary>
    static Reckoned FormOf(int role) => role switch
    {
        Marks.Start or Marks.End => Reckoned.Column,
        Marks.All => Reckoned.Rows,
        Marks.Bucket => Reckoned.Bucket,
        _ => Reckoned.Operation,
    };

    static int FirstOf(int role) => role switch { Marks.Start => Marks.Bucket, Marks.Count => Marks.End, Marks.End => Marks.Next, Marks.Bucket => Marks.All, _ => Marks.Bucket };

    [Rule]
    static Facts<Reckoning> InBuckets(Table<BodyTask> all, Table<Seek> sides, Table<SideRows> rows) =>
        from one in all.Rows
        join side in sides.Rows on one.Node equals side.User
        where FindsRows(one, side) && !side.IsSearched && !Arrivals.IsChain(side) && IsAsked(one, side)
        from place in side.BucketsAt
        join found in rows.Rows on new { side.User, side.Number } equals new { found.User, found.Number }
        from slot in one.In.Slots.Part(Marks.Start, 6).Rows
        let role = slot.Number
        select new Reckoning(
            one.In, one.Body, Of(one.Node, RoleOf(side, role)), FormOf(role), role == Marks.Count ? (int)BinaryKind.Subtract : role == Marks.Next ? (int)BinaryKind.Add : side.Number,
            role == Marks.All ? Labels.RowsOf(found.From) : StartOf(one.In, place), Nowhere(), one.Node, Of(one.Node, RoleOf(side, FirstOf(role))),
            role == Marks.Count ? Of(one.Node, RoleOf(side, Marks.Start)) : Of(one.Node, Marks.One), Marks.Kernel());

    [Rule]
    static Facts<Reckoning> Numbers(Table<BodyTask> all) =>
        from one in all.Rows
        from slot in one.In.Slots.Part(0, 2).Rows
        select new Reckoning(one.In, one.Body, Of(one.Node, Marks.Zero + slot.Number), Reckoned.Number, slot.Number, Nowhere(), Nowhere(), null, Marks.Kernel(), Marks.Kernel(), Marks.Kernel());

    /// <summary>The row that was found: at once, or at its place among those of all buckets.</summary>
    static Mark Found(Ref<Seek> side) => Of(side.User, side.IsSearched || Arrivals.IsChain(side) ? Marks.Member : Marks.Row);

    [Rule]
    static Facts<Reckoning> RowsOfBuckets(Table<BodyTask> all, Table<Seek> sides) =>
        from one in all.Rows
        where HasMember(one) && one.Node.Kind == NodeKind.Join
        join side in sides.Rows on new { User = one.Node, Number = Arrivals.TurnOf(one.Number) } equals new { side.User, side.Number }
        where !side.IsSearched && !Arrivals.IsChain(side)
        from place in side.BucketsAt
        select new Reckoning(one.In, one.Body, Of(one.Node, Marks.Row), Reckoned.RowOf, 0, StartOf(one.In, place), MembersOf(one.In, place), null, Of(one.Node, Marks.Member), Marks.Kernel(), Marks.Kernel());

    [Rule]
    static Facts<Binding> RowsFound(Table<BodyTask> all, Table<Seek> sides, Table<SideRows> rows) =>
        from one in all.Rows
        where HasMember(one) && one.Node.Kind == NodeKind.Join
        join side in sides.Rows on new { User = one.Node, Number = Arrivals.TurnOf(one.Number) } equals new { side.User, side.Number }
        join found in rows.Rows on new { side.User, side.Number } equals new { found.User, found.Number }
        where found.From.Kind == NodeKind.Scan
        from row in found.From.First
        select new Binding(one.In, one.Body, new Moment(one.Place, one.Part, Binds), row, BoundAs.Row, null, Found(side), Nowhere());

    [Rule]
    static Facts<Binding> KeptOfFound(Table<BodyTask> all, Table<Seek> sides, Table<SideRows> rows, Table<Keeps> kept) =>
        from one in all.Rows
        where HasMember(one) && one.Node.Kind == NodeKind.Join
        join side in sides.Rows on new { User = one.Node, Number = Arrivals.TurnOf(one.Number) } equals new { side.User, side.Number }
        join found in rows.Rows on new { side.User, side.Number } equals new { found.User, found.Number }
        where found.From.Kind != NodeKind.Scan
        join variable in kept.Rows on found.From equals variable.Relation
        select new Binding(one.In, one.Body, new Moment(one.Place, one.Part, Binds), variable.Variable, BoundAs.Kept, found.From, Found(side), Nowhere());

    // Lists that are met. Each begins where the rows of its key do in its bucket, which are in the order of their values.

    static Label ValuesOf(Ref<Seek> side, int place) => side.IsSearched ? new(Parameter.ApplyWrites, place, (int)side.WordsOfSide + 1) : new(Parameter.LookupValues, place + 1, 0);

    static Mark FirstMet(Ref<Seek> side) => Of(side.User, side.IsSearched ? RoleOf(side, Marks.Start) : Marks.MetFirst);

    // Where a list is in its table as it is, its rows are searched for before any is given, also those of a join that comes later.
    [Rule]
    static Facts<Happens> SearchesFar(Table<BodyTask> all, Table<MetWith> met, Table<Seek> sides) =>
        from one in all.Rows
        where Arrivals.GoesOnRows(one.Do) && one.Node.IsMeeting
        join other in met on one.Node equals other.Near
        join side in sides.Rows on other.Far equals side.User
        where side.Number == 0 && side.IsSearched
        select new Happens(
            one.In, one.Body, new Moment(one.Place, one.Part, Finds), Happening.Search, 0, Nowhere(), Of(other.Far, RoleOf(side, Marks.Start)), Of(other.Far, RoleOf(side, Marks.Count)), Marks.Kernel(), other.Far, null, Nowhere());

    [Rule]
    static Facts<Reckoning> EndsOfSearched(Table<BodyTask> all, Table<Seek> sides) =>
        from one in all.Rows
        where Arrivals.GoesOnRows(one.Do) && MetJoins.IsOfMeet(one.Node)
        join side in sides.Rows on one.Node equals side.User
        where side.Number == 0 && side.IsSearched
        select new Reckoning(
            one.In, one.Body, Of(one.Node, Marks.MetFirst + 1), Reckoned.Operation, (int)BinaryKind.Add, Nowhere(), Nowhere(), null, Of(one.Node, RoleOf(side, Marks.Start)), Of(one.Node, RoleOf(side, Marks.Count)), Marks.Kernel());

    [Rule]
    static Facts<Reckoning> BoundsOfMet(Table<BodyTask> all, Table<Seek> sides) =>
        from one in all.Rows
        where Arrivals.GoesOnRows(one.Do) && MetJoins.IsOfMeet(one.Node)
        join side in sides.Rows on one.Node equals side.User
        where side.Number == 0 && !side.IsSearched
        from place in side.BucketsAt
        from slot in one.In.Slots.Part(0, 2).Rows
        select new Reckoning(
            one.In, one.Body, Of(one.Node, Marks.MetFirst + slot.Number), slot.Number == 0 ? Reckoned.KeyFirst : Reckoned.KeyAfter, 0, StartOf(one.In, place), MembersOf(one.In, place), one.Node,
            Of(one.Node, Marks.Start), Of(one.Node, Marks.End), Marks.Kernel());

    [Rule]
    static Facts<Happens> NearList(Table<BodyTask> all, Table<Seek> sides) =>
        from one in all.Rows
        where Arrivals.GoesOnRows(one.Do) && one.Node.IsMeeting
        join side in sides.Rows on one.Node equals side.User
        where side.Number == 0
        from place in side.BucketsAt
        select new Happens(
            one.In, one.Body, new Moment(one.Place, one.Part, 1), Happening.MeetSide, 0, ValuesOf(side, place), FirstMet(side), Of(one.Node, Marks.MetFirst + 1), Of(one.Node, Marks.Member), one.Node, null,
            Nowhere());

    [Rule]
    static Facts<Happens> FarLists(Table<BodyTask> all, Table<MetWith> met, Table<Seek> sides) =>
        from one in all.Rows
        where Arrivals.GoesOnRows(one.Do) && one.Node.IsMeeting
        join other in met on one.Node equals other.Near
        join side in sides.Rows on other.Far equals side.User
        where side.Number == 0
        from place in side.BucketsAt
        select new Happens(
            one.In, one.Body, new Moment(one.Place, one.Part, 1), Happening.MeetSide, (int)other.Far.MetPlace, ValuesOf(side, place), FirstMet(side), Of(other.Far, Marks.MetFirst + 1), Of(other.Far, Marks.Member), other.Far, null,
            Nowhere());

    [Rule]
    static Facts<Happens> Meets(Table<BodyTask> all) =>
        from one in all.Rows
        where Arrivals.GoesOnRows(one.Do) && one.Node.IsMeeting && !one.Node.OnlyCounted
        select new Happens(one.In, one.Body, new Moment(one.Place, one.Part, Opens), Happening.Meet, (int)one.Node.MetSides, Nowhere(), Marks.Kernel(), Marks.Kernel(), Marks.Kernel(), null, null, Nowhere());

    [Rule]
    static Facts<Happens> MetCounted(Table<BodyTask> all) =>
        from one in all.Rows
        where Arrivals.GoesOnRows(one.Do) && one.Node.OnlyCounted
        select new Happens(one.In, one.Body, new Moment(one.Place, one.Part, Opens), Happening.CountMeet, (int)one.Node.MetSides, Nowhere(), Marks.Kernel(), Marks.Kernel(), Marks.Kernel(), one.Node, null, Nowhere());

    // Lists that stay are given where the loop around the meeting begins.

    [Rule]
    static Facts<Happens> KeepsNear(Table<BodyTask> all, Table<BodyTask> loops, Table<Seek> sides) =>
        from one in all.Rows
        where Arrivals.GoesOnRows(one.Do) && one.Node.KeepsLists && !one.Node.ListVaries
        join other in loops.Rows on new { one.In, one.Body } equals new { other.In, other.Body }
        where Arrivals.GoesOnRows(other.Do) && other.Node == one.Node.LoopBelow
        join side in sides.Rows on one.Node equals side.User
        where side.Number == 0
        from place in side.BucketsAt
        select new Happens(
            one.In, one.Body, new Moment(other.Place, other.Part, 1), Happening.KeepList, 256 * (int)one.Node.MetSides, ValuesOf(side, place), Of(one.Node, Marks.MetFirst), Of(one.Node, Marks.MetFirst + 1),
            Marks.Kernel(), one.Node, null, Nowhere());

    [Rule]
    static Facts<Happens> KeepsFar(Table<BodyTask> all, Table<BodyTask> loops, Table<MetWith> met, Table<Seek> sides) =>
        from one in all.Rows
        where Arrivals.GoesOnRows(one.Do) && one.Node.KeepsLists
        join other in loops.Rows on new { one.In, one.Body } equals new { other.In, other.Body }
        where Arrivals.GoesOnRows(other.Do) && other.Node == one.Node.LoopBelow
        join far in met on one.Node equals far.Near
        where !far.Far.ListVaries
        join side in sides.Rows on far.Far equals side.User
        where side.Number == 0
        from place in side.BucketsAt
        select new Happens(
            one.In, one.Body, new Moment(other.Place, other.Part, 1), Happening.KeepList, 256 * (int)one.Node.MetSides + (int)far.Far.MetPlace, ValuesOf(side, place), Of(far.Far, Marks.MetFirst), Of(far.Far, Marks.MetFirst + 1),
            Marks.Kernel(), one.Node, null, Nowhere());

    [Rule]
    static Facts<Happens> GivesOrder(Table<BodyTask> all) =>
        from one in all.Rows
        where one.Do == Task.GiveKeys && one.Number == 0
        from order in one.Node.MetOrder
        select new Happens(one.In, one.Body, new Moment(one.Place, 0, 1 << 20), Happening.GiveWords, 0, Nowhere(), Marks.Kernel(), Marks.Kernel(), Marks.Kernel(), order, null, Nowhere());

    // Rows of other keys may be in the same bucket. On the CPU the buckets have the words of keys too.

    static bool AsksForKey(Ref<BodyTask> one) => (Arrivals.GoesOnRows(one.Do) || one.Do == Task.Enter) && one.Node.Kind == NodeKind.Join;

    [Rule]
    static Facts<Reckoning> HasKeys(Table<BodyTask> all, Table<Seek> sides) =>
        from one in all.Rows
        where AsksForKey(one) && one.In.Target == Target.Cpu && !MetJoins.IsOfMeet(one.Node)
        join side in sides.Rows on new { User = one.Node, Number = Arrivals.TurnOf(one.Number) } equals new { side.User, side.Number }
        where !side.IsSearched && !Arrivals.IsChain(side)
        from place in side.BucketsAt
        select new Reckoning(one.In, one.Body, Of(one.Node, Marks.Test), Reckoned.HasKey, side.Number, StartOf(one.In, place), MembersOf(one.In, place), one.Node, Of(one.Node, Marks.Member), Marks.Kernel(), Marks.Kernel());

    [Rule]
    static Facts<Happens> RequiresKey(Table<BodyTask> all, Table<Seek> sides) =>
        from one in all.Rows
        where AsksForKey(one) && one.In.Target == Target.Cpu && !MetJoins.IsOfMeet(one.Node)
        join side in sides.Rows on new { User = one.Node, Number = Arrivals.TurnOf(one.Number) } equals new { side.User, side.Number }
        where !side.IsSearched && !Arrivals.IsChain(side)
        select new Happens(one.In, one.Body, new Moment(one.Place, one.Part, Tests), Happening.Require, 0, Nowhere(), Of(one.Node, Marks.Test), Marks.Kernel(), Marks.Kernel(), null, null, Nowhere());

    [Rule]
    static Facts<Reckoning> WordsOfKeys(Table<BodyTask> all, Table<Seek> sides) =>
        from one in all.Rows
        where AsksForKey(one) && one.In.Target != Target.Cpu
        join side in sides.Rows on new { User = one.Node, Number = Arrivals.TurnOf(one.Number) } equals new { side.User, side.Number }
        where !side.IsSearched && !Arrivals.IsChain(side)
        from place in side.BucketsAt
        from word in one.In.Slots.Part(0, (int)side.WordsOfSide).Rows
        from slot in one.In.Slots.Part(0, Marks.OfWord).Rows
        let first = Marks.OfWord * word.Number
        select new Reckoning(
            one.In, one.Body, Of(one.Node, Marks.Has + first + slot.Number), slot.Number == 0 ? Reckoned.Column : slot.Number == 1 ? Reckoned.Word : Reckoned.Operation,
            slot.Number == 1 ? 2 * word.Number + side.Number : (int)BinaryKind.Equal, new Label(Parameter.ApplyWrites, place, word.Number + 1), Nowhere(), one.Node,
            Of(one.Node, slot.Number == 0 ? Marks.Row : Marks.Has + first), Of(one.Node, Marks.Wanted + first), Marks.Kernel());

    /// <summary>A chain has the rows of all keys with the same hash, in columns that say their words.</summary>
    [Rule]
    static Facts<Reckoning> WordsInChains(Table<BodyTask> all, Table<Seek> sides) =>
        from one in all.Rows
        where AsksForKey(one)
        join side in sides.Rows on new { User = one.Node, Number = Arrivals.TurnOf(one.Number) } equals new { side.User, side.Number }
        where Arrivals.IsChain(side)
        from place in side.BucketsAt
        from word in one.In.Slots.Part(0, (int)side.WordsOfSide).Rows
        from slot in one.In.Slots.Part(0, Marks.OfWord).Rows
        let first = Marks.OfWord * word.Number
        select new Reckoning(
            one.In, one.Body, Of(one.Node, Marks.Has + first + slot.Number), slot.Number == 0 ? Reckoned.Column : slot.Number == 1 ? Reckoned.Word : Reckoned.Operation,
            slot.Number == 1 ? 2 * word.Number + side.Number : (int)BinaryKind.Equal, new Label(Parameter.ChainWords, place, word.Number + 1), Nowhere(), one.Node,
            Of(one.Node, slot.Number == 0 ? Marks.Member : Marks.Has + first), Of(one.Node, Marks.Wanted + first), Marks.Kernel());

    [Rule]
    static Facts<Happens> GoesAlongChains(Table<BodyTask> all, Table<Seek> sides) =>
        from one in all.Rows
        where Arrivals.GoesOnRows(one.Do)
        join side in sides.Rows on new { User = one.Node, Number = Arrivals.TurnOf(one.Number) } equals new { side.User, side.Number }
        where Arrivals.IsChain(side)
        from place in side.BucketsAt
        select new Happens(
            one.In, one.Body, new Moment(one.Place, one.Part, Opens), Happening.Chain, side.Number, new Label(Parameter.ChainHeads, place, 0), Marks.Kernel(), Marks.Kernel(), Of(one.Node, Marks.Member), one.Node, null,
            new Label(Parameter.ChainNext, place, 0));

    [Rule]
    static Facts<Happens> RequiresWords(Table<BodyTask> all, Table<Seek> sides) =>
        from one in all.Rows
        where AsksForKey(one)
        join side in sides.Rows on new { User = one.Node, Number = Arrivals.TurnOf(one.Number) } equals new { side.User, side.Number }
        where !side.IsSearched && (one.In.Target != Target.Cpu || Arrivals.IsChain(side))
        from word in one.In.Slots.Part(0, (int)side.WordsOfSide).Rows
        select new Happens(
            one.In, one.Body, new Moment(one.Place, one.Part, Tests + word.Number), Happening.Require, 0, Nowhere(), Of(one.Node, Marks.IsSame + Marks.OfWord * word.Number), Marks.Kernel(), Marks.Kernel(), null, null, Nowhere());

    // Whether there are any, and of which there are fewer.

    [Rule]
    static Facts<Reckoning> HasSome(Table<BodyTask> all, Table<Seek> sides) =>
        from one in all.Rows
        where one.Do == Task.Run && one.Node.Kind == NodeKind.Exists
        join side in sides.Rows on one.Node equals side.User
        where side.IsSearched
        select new Reckoning(
            one.In, one.Body, Of(one.Node, Marks.Test), Reckoned.Operation, (int)BinaryKind.Greater, Nowhere(), Nowhere(), null, Of(one.Node, Marks.Count), Of(one.Node, Marks.Zero), Marks.Kernel());

    [Rule]
    static Facts<Happens> RequiresSome(Table<BodyTask> all, Table<Seek> sides) =>
        from one in all.Rows
        where one.Do == Task.Run && one.Node.Kind == NodeKind.Exists
        join side in sides.Rows on one.Node equals side.User
        select new Happens(
            one.In, one.Body, new Moment(one.Place, one.Part, Tests), side.IsSearched ? Happening.Require : Happening.RequireAny, 0, Nowhere(), Of(one.Node, Marks.Test), Marks.Kernel(), Marks.Kernel(), one.Node, null, Nowhere());

    [Rule]
    static Facts<Reckoning> HasFewer(Table<BodyTask> all) =>
        from one in all.Rows
        where one.Do == Task.Run && one.Node.Kind == NodeKind.Fewer
        select new Reckoning(
            one.In, one.Body, Of(one.Node, Marks.Test), Reckoned.Operation, (int)(one.Node.Operator == 1 ? BinaryKind.LessOrEqual : BinaryKind.Greater), Nowhere(), Nowhere(), null,
            Of(one.Node, Marks.Count), Of(one.Node, Marks.Count + Marks.OfSide), Marks.Kernel());

    // The members of a set. Where the set is finished, or is a list as it still grows, its fact says, and so does what its value is: where the
    // members are and how many there are, or which is the first. A set with a limit may be unknown, and then every row is a member.

    const int SetFirst = 600, SetCount = 601, SetUnknown = 602, SetZero = 603, SetRows = 604, SetCutAt = 605, SetAll = 606, SetHeld = 607, SetChosen = 608;

    static bool AsksForSet(Task task) => Arrivals.GoesOnRows(task) || Arrivals.HasCome(task) || task is Task.StoreRange or Task.HandOn;

    static bool GivesSetMember(Task task) => Arrivals.GoesOnRows(task) || Arrivals.HasCome(task);

    static bool AsksForRange(Task task) => Arrivals.GoesOnRows(task) || task is Task.StoreRange or Task.HandOn;

    /// <summary>Whether every row may be a member: the member is a row, and the set has a limit.</summary>
    static bool HasEveryRow(Ref<SetAt> one) => one.Fact.Limit > 0 && one.Member.Type is { } type && type.Form == TypeForm.Ref;

    [Rule]
    static Facts<SetAt> Sets(Table<BodyTask> all, Table<SetSource> found) =>
        from one in all.Rows
        where AsksForSet(one.Do) && one.Node.Kind == NodeKind.Members
        from set in one.Node.Second
        from member in one.Node.Third
        join source in found on set equals source.Node
        from fact in source.Is.Declared
        select new SetAt(one, set, member, fact);

    [Rule]
    static Facts<Reckoning> ValuesOfSet(Table<SetAt> all) =>
        from one in all.Rows
        from slot in one.Of.In.Slots.Part(0, 2).Rows
        select new Reckoning(one.Of.In, one.Of.Body, Of(one.Of.Node, SetFirst + slot.Number), Reckoned.Leaf, slot.Number, Nowhere(), Nowhere(), one.Set, Marks.Kernel(), Marks.Kernel(), Marks.Kernel());

    [Rule]
    static Facts<Reckoning> NoneOfSet(Table<SetAt> all) =>
        from one in all.Rows
        select new Reckoning(one.Of.In, one.Of.Body, Of(one.Of.Node, SetZero), Reckoned.Number, 0, Nowhere(), Nowhere(), null, Marks.Kernel(), Marks.Kernel(), Marks.Kernel());

    [Rule]
    static Facts<Reckoning> IsUnknownSet(Table<SetAt> all) =>
        from one in all.Rows
        select new Reckoning(
            one.Of.In, one.Of.Body, Of(one.Of.Node, SetUnknown), one.Fact.Limit == 0 ? Reckoned.False : Reckoned.Operation, one.Fact.Limit == 0 ? 0 : (int)BinaryKind.Less, Nowhere(), Nowhere(), null,
            Of(one.Of.Node, SetCount), Of(one.Of.Node, SetZero), Marks.Kernel());

    [Rule]
    static Facts<Reckoning> RowsOfAnySet(Table<SetAt> all) =>
        from one in all.Rows
        where HasEveryRow(one)
        from type in one.Member.Type
        from table in type.Declared
        select new Reckoning(
            one.Of.In, one.Of.Body, Of(one.Of.Node, SetRows), Reckoned.Rows, 0, new Label(Parameter.TableRows, table.Number, 0), Nowhere(), null, Marks.Kernel(), Marks.Kernel(), Marks.Kernel());

    [Rule]
    static Facts<Reckoning> CutOfSet(Table<SetAt> all) =>
        from one in all.Rows
        where HasEveryRow(one)
        from most in one.Of.Node.CutSet
        select new Reckoning(one.Of.In, one.Of.Body, Of(one.Of.Node, SetCutAt), Reckoned.Number, most, Nowhere(), Nowhere(), null, Marks.Kernel(), Marks.Kernel(), Marks.Kernel());

    /// <summary>How many rows are gone over if the set is unknown.</summary>
    [Rule]
    static Facts<Reckoning> EveryRow(Table<SetAt> all) =>
        from one in all.Rows
        let isCut = HasEveryRow(one) && one.Of.Node.CutSet is not null
        select new Reckoning(
            one.Of.In, one.Of.Body, Of(one.Of.Node, SetAll), isCut ? Reckoned.Operation : Reckoned.Same, isCut ? (int)BinaryKind.Min : 0, Nowhere(), Nowhere(), null,
            Of(one.Of.Node, HasEveryRow(one) ? SetRows : SetZero), isCut ? Of(one.Of.Node, SetCutAt) : Marks.Kernel(), Marks.Kernel());

    [Rule]
    static Facts<Reckoning> RangeOfSet(Table<SetAt> all) =>
        from one in all.Rows
        where AsksForRange(one.Of.Do) && !one.Of.Node.IsListSet
        from slot in one.Of.In.Slots.Part(0, 2).Rows
        let isLimited = one.Fact.Limit > 0
        select new Reckoning(
            one.Of.In, one.Of.Body, Of(one.Of.Node, slot.Number == 0 ? StartRole(one.Of) : CountRole(one.Of)), isLimited ? Reckoned.Choice : Reckoned.Same, 0, Nowhere(), Nowhere(), null,
            Of(one.Of.Node, isLimited ? SetUnknown : SetFirst + slot.Number), Of(one.Of.Node, slot.Number == 0 ? SetZero : SetAll), Of(one.Of.Node, SetFirst + slot.Number));

    static Label MemberColumn(Ref<Declared> fact) => new(Parameter.TableColumn, fact.Number, Labels.PartOf(fact.Keys, 0));

    [Rule]
    static Facts<Reckoning> HeldOfSet(Table<SetAt> all) =>
        from one in all.Rows
        where GivesSetMember(one.Of.Do) && one.Fact.Limit > 0
        from slot in one.Of.In.Slots.Part(0, 2).Rows
        select new Reckoning(
            one.Of.In, one.Of.Body, Of(one.Of.Node, slot.Number == 0 ? SetHeld : SetChosen), slot.Number == 0 ? Reckoned.ColumnOrNothing : Reckoned.Choice, 0, slot.Number == 0 ? MemberColumn(one.Fact) : Nowhere(), Nowhere(), null,
            Of(one.Of.Node, slot.Number == 0 ? Marks.Member : SetUnknown), Of(one.Of.Node, Marks.Member), Of(one.Of.Node, SetHeld));

    [Rule]
    static Facts<Binding> BindsFromSet(Table<SetAt> all) =>
        from one in all.Rows
        where GivesSetMember(one.Of.Do)
        let isLimited = one.Fact.Limit > 0
        select new Binding(
            one.Of.In, one.Of.Body, new Moment(one.Of.Place, one.Of.Part, Binds), one.Member, isLimited ? BoundAs.Marked : BoundAs.Read, null, Of(one.Of.Node, isLimited ? SetChosen : Marks.Member),
            isLimited ? Nowhere() : MemberColumn(one.Fact));

    [Rule]
    static Facts<Happens> GoesAlongSet(Table<SetAt> all) =>
        from one in all.Rows
        where Arrivals.GoesOnRows(one.Of.Do) && one.Of.Node.IsListSet
        select new Happens(
            one.Of.In, one.Of.Body, new Moment(one.Of.Place, one.Of.Part, Opens), Happening.AlongSet, 0, new Label(Parameter.TableNext, one.Fact.Number, 0), Of(one.Of.Node, SetFirst), Of(one.Of.Node, SetUnknown), Of(one.Of.Node, SetAll), null, null,
            Nowhere());

    [Rule]
    static Facts<Happens> HandsOnSet(Table<SetAt> all) =>
        from one in all.Rows
        where one.Of.Do == Task.HandOn && one.Of.Node.IsListSet && one.Fact.Limit == 0
        select new Happens(one.Of.In, one.Of.Body, new Moment(one.Of.Place, one.Of.Part, Tests), Happening.FollowFrom, 0, Nowhere(), Of(one.Of.Node, SetFirst), Marks.Kernel(), Marks.Kernel(), null, null, Nowhere());

    // Where a part of a rule begins with rows that are no run, and so it walks from one to the next.

    [Rule]
    static Facts<Walks> WalksSet(Table<SetAt> all) =>
        from one in all.Rows
        where one.Of.Do == Task.Enter && one.Of.Node.IsListSet
        select new Walks(one.Of.In, one.Of.Body, new Label(Parameter.TableNext, one.Fact.Number, 0));

    [Rule]
    static Facts<Walks> WalksChain(Table<BodyTask> all, Table<Seek> sides) =>
        from one in all.Rows
        where one.Do == Task.Enter && one.Node.Kind == NodeKind.Join
        join side in sides.Rows on new { User = one.Node, Number = Arrivals.TurnOf(one.Number) } equals new { side.User, side.Number }
        where Arrivals.IsChain(side)
        from place in side.BucketsAt
        select new Walks(one.In, one.Body, new Label(Parameter.ChainNext, place, 0));

    [Rule]
    static Facts<Walks> WalksReferences(Table<BodyTask> all, Table<FactRead> reads) =>
        from one in all.Rows
        where one.Do == Task.Enter && one.Node.IsChainJoin
        join read in reads.Rows on one.Node equals read.Read
        select new Walks(one.In, one.Body, ListAt(read.Lists, Parameter.ChainNext, 0));

    // What a body gives.

    [Rule]
    static Facts<Happens> GivesRange(Table<BodyTask> all) =>
        from one in all.Rows
        where one.Do == Task.StoreRange
        from slot in one.In.Slots.Part(0, 2).Rows
        select new Happens(one.In, one.Body, new Moment(one.Place, one.Part, Tests + slot.Number), Happening.Give, 0, Nowhere(), Of(one.Node, StartRole(one) + slot.Number), Marks.Kernel(), Marks.Kernel(), null, null, Nowhere());

    [Rule]
    static Facts<Happens> GivesFact(Table<BodyTask> all, Table<Inside> parts) =>
        from one in all.Rows
        where one.Do == Task.GiveFact
        join part in parts.Rows on one.Node equals part.Of
        from fact in one.Node.Declared
        select new Happens(one.In, one.Body, new Moment(one.Place, part.Place, 0), Happening.GiveValue, part.Place == fact.Keys ? 1 : 0, Nowhere(), Marks.Kernel(), Marks.Kernel(), Marks.Kernel(), part.Part, null, Nowhere());

    [Rule]
    static Facts<Happens> GivesValue(Table<BodyTask> all) =>
        from one in all.Rows
        where one.Do is Task.GiveVariable or Task.GiveValue
        select new Happens(one.In, one.Body, new Moment(one.Place, 0, 0), Happening.GiveValue, 0, Nowhere(), Marks.Kernel(), Marks.Kernel(), Marks.Kernel(), one.Node, null, Nowhere());

    // The words of keys, and the bucket after them. The CPU chooses that when it runs, and only asks which rows there are.

    [Rule]
    static Facts<Happens> GivesKeys(Table<BodyTask> all, Table<SideKey> keys) =>
        from one in all.Rows
        where one.Do == Task.GiveKeys
        join key in keys.Rows on one.Node equals key.Side.User
        where key.Side.Number == one.Number
        select new Happens(one.In, one.Body, new Moment(one.Place, 0, key.Place), Happening.GiveWords, 0, Nowhere(), Marks.Kernel(), Marks.Kernel(), Marks.Kernel(), key.Key, null, Nowhere());

    [Rule]
    static Facts<Happens> GivesKeysInRounds(Table<BodyTask> all, Table<SideKey> keys) =>
        from one in all.Rows
        where one.Do == Task.GiveWordsOfKeys
        join key in keys.Rows on one.Node equals key.Side.User
        where key.Side.Number == one.Number
        select new Happens(one.In, one.Body, new Moment(one.Place, 0, key.Place), Happening.GiveWords, 0, Nowhere(), Marks.Kernel(), Marks.Kernel(), Marks.Kernel(), key.Key, null, Nowhere());

    [Rule]
    static Facts<Reckoning> OwnBucket(Table<BodyTask> all, Table<SideRows> rows) =>
        from one in all.Rows
        where one.Do == Task.GiveKeys && one.In.Target != Target.Cpu
        join found in rows.Rows on new { User = one.Node, one.Number } equals new { found.User, found.Number }
        from slot in one.In.Slots.Part(Marks.All, 2).Rows
        select new Reckoning(
            one.In, one.Body, Of(one.Node, slot.Number), slot.Number == Marks.All ? Reckoned.Rows : Reckoned.OwnBucket, one.Number, slot.Number == Marks.All ? Labels.RowsOf(found.From) : Nowhere(), Nowhere(), one.Node,
            Of(one.Node, Marks.All), Marks.Kernel(), Marks.Kernel());

    [Rule]
    static Facts<Happens> GivesBucket(Table<BodyTask> all) =>
        from one in all.Rows
        where one.Do == Task.GiveKeys
        select new Happens(
            one.In, one.Body, new Moment(one.Place, 1, 0), Happening.Give, 0, Nowhere(), Of(one.Node, one.In.Target == Target.Cpu ? Marks.Zero : Marks.Bucket), Marks.Kernel(), Marks.Kernel(), null, null, Nowhere());

    // Both sides of a join that another one is composed with: the words of the keys of one side, and then what the rule gives of it.

    [Rule]
    static Facts<Happens> GivesSideKeys(Table<BodyTask> all, Table<Inside> parts) =>
        from one in all.Rows
        where one.Do == Task.GiveSide
        join part in parts.Rows on new { Of = one.Node, Role = 2 + one.Number % 2 } equals new { part.Of, part.Role }
        select new Happens(one.In, one.Body, new Moment(one.Place, 0, part.Place), Happening.GiveWords, 0, Nowhere(), Marks.Kernel(), Marks.Kernel(), Marks.Kernel(), part.Part, null, Nowhere());

    [Rule]
    static Facts<Happens> GivesSideValue(Table<BodyTask> all, Table<Node> nodes, Table<Inside> parts) =>
        from one in all.Rows
        where one.Do == Task.GiveSide
        join emit in nodes.Rows on one.Number / 16 equals emit.Number
        join part in parts.Rows on new { Of = emit, Place = one.Number / 2 % 2 } equals new { part.Of, part.Place }
        select new Happens(one.In, one.Body, new Moment(one.Place, 1, 0), Happening.GiveValue, 0, Nowhere(), Marks.Kernel(), Marks.Kernel(), Marks.Kernel(), part.Part, null, Nowhere());

    [Rule]
    static Facts<Happens> GivesSideAmount(Table<BodyTask> all, Table<Node> nodes, Table<Inside> parts) =>
        from one in all.Rows
        where one.Do == Task.GiveSide
        let amount = one.Number / 4 % 4
        where amount != 0
        join emit in nodes.Rows on one.Number / 16 equals emit.Number
        join part in parts.Rows on new { Of = emit, Place = Pairing.TotalAt } equals new { part.Of, part.Place }
        from value in amount == 1 ? part.Part : amount == 2 ? part.Part.First : part.Part.Second
        select new Happens(one.In, one.Body, new Moment(one.Place, 2, 0), Happening.GiveValue, 0, Nowhere(), Marks.Kernel(), Marks.Kernel(), Marks.Kernel(), value, null, Nowhere());

    // A row that an expression of a rule refers to, for each row of the leaf of the list. The names that it uses are those of the rule, but
    // what the leaf keeps is there already.

    [Rule] static Facts<IsThereAt> Kept(Table<Keeps> all) => from one in all select new IsThereAt(one.Relation, one.Variable);

    [Rule]
    static Facts<Binding> ReferenceNames(Table<BodyTask> all, Table<ReferenceList> lists, Table<Node> nodes) =>
        from one in all.Rows
        where one.Do == Task.GiveReference
        join list in lists.Rows on one.Node equals list.Reference
        join named in nodes.Rows on list.Rule equals named.Owner
        where named.Kind == NodeKind.Let
        from variable in named.Second
        where !list.Leaf.IsThereAt.Contains(variable)
        select new Binding(one.In, one.Body, new Moment(one.Place, 0, Binds), variable, BoundAs.Value, named.Third, Marks.Kernel(), Nowhere());

    [Rule]
    static Facts<Binding> ReferenceTaken(Table<BodyTask> all, Table<ReferenceList> lists, Table<Node> nodes) =>
        from one in all.Rows
        where one.Do == Task.GiveReference
        join list in lists.Rows on one.Node equals list.Reference
        join taken in nodes.Rows on list.Rule equals taken.Owner
        where taken.Kind == NodeKind.Present
        from variable in taken.Third
        where !list.Leaf.IsThereAt.Contains(variable)
        select new Binding(one.In, one.Body, new Moment(one.Place, 0, Binds), variable, BoundAs.Taken, taken.Second, Marks.Kernel(), Nowhere());

    // It is given after its names are said.
    [Rule]
    static Facts<Happens> GivesReference(Table<BodyTask> all) =>
        from one in all.Rows
        where one.Do == Task.GiveReference
        select new Happens(one.In, one.Body, new Moment(one.Place, 1, 0), Happening.GiveValue, 0, Nowhere(), Marks.Kernel(), Marks.Kernel(), Marks.Kernel(), one.Node, null, Nowhere());

    // Each member that is gone over, after the row that it is for.

    [Rule]
    static Facts<Happens> GivesRowOfMember(Table<BodyTask> all) =>
        from one in all.Rows
        where one.Do == Task.GiveMembers
        select new Happens(one.In, one.Body, new Moment(one.Place, one.Part + 1000, 0), Happening.Give, 0, Nowhere(), Marks.Kernel(), Marks.Kernel(), Marks.Kernel(), null, null, Nowhere());

    [Rule]
    static Facts<Happens> GivesMember(Table<BodyTask> all) =>
        from one in all.Rows
        where one.Do == Task.GiveMembers
        select new Happens(one.In, one.Body, new Moment(one.Place, one.Part + 1000, 1), Happening.Give, 0, Nowhere(), Of(one.Node, Marks.Member), Marks.Kernel(), Marks.Kernel(), null, null, Nowhere());

    // Whether an amount is less than zero. The row that it is about, if any, is the kernel's own, and names stand for what they are defined as.

    const int Nought = 210, IsLess = 211;

    [Rule]
    static Facts<Binding> NegativeRow(Table<BodyTask> all, Table<Node> nodes) =>
        from one in all.Rows
        where one.Do == Task.GiveIsNegative
        join row in nodes.Rows on one.Number equals row.Number
        select new Binding(one.In, one.Body, new Moment(one.Place, 0, Binds), row, BoundAs.Row, null, Marks.Kernel(), Nowhere());

    [Rule]
    static Facts<Binding> NegativeNames(Table<BodyTask> all, Table<Node> nodes) =>
        from one in all.Rows
        where one.Do == Task.GiveIsNegative
        join named in nodes.Rows on one.Node.Owner equals named.Owner
        where named.Kind == NodeKind.Let
        from variable in named.Second
        select new Binding(one.In, one.Body, new Moment(one.Place, 0, Binds), variable, BoundAs.Value, named.Third, Marks.Kernel(), Nowhere());

    [Rule]
    static Facts<Binding> NegativeTaken(Table<BodyTask> all, Table<Node> nodes) =>
        from one in all.Rows
        where one.Do == Task.GiveIsNegative
        join named in nodes.Rows on one.Node.Owner equals named.Owner
        where named.Kind == NodeKind.Present
        from variable in named.Third
        select new Binding(one.In, one.Body, new Moment(one.Place, 0, Binds), variable, BoundAs.Taken, named.Second, Marks.Kernel(), Nowhere());

    [Rule]
    static Facts<Reckoning> NegativeAmount(Table<BodyTask> all) =>
        from one in all.Rows
        where one.Do == Task.GiveIsNegative
        from slot in one.In.Slots.Part(0, 3).Rows
        let role = slot.Number
        select new Reckoning(
            one.In, one.Body, Of(one.Node, role == 0 ? Marks.Test : role == 1 ? Nought : IsLess), role == 0 ? Reckoned.Leaf : role == 1 ? Reckoned.Nought : Reckoned.Operation, role == 2 ? (int)BinaryKind.Less : 0,
            Nowhere(), Nowhere(), one.Node, role == 2 ? Of(one.Node, Marks.Test) : Marks.Kernel(), role == 2 ? Of(one.Node, Nought) : Marks.Kernel(), Marks.Kernel());

    [Rule]
    static Facts<Happens> GivesNegative(Table<BodyTask> all) =>
        from one in all.Rows
        where one.Do == Task.GiveIsNegative
        select new Happens(one.In, one.Body, new Moment(one.Place, 0, Tests), Happening.Give, 0, Nowhere(), Of(one.Node, IsLess), Marks.Kernel(), Marks.Kernel(), null, null, Nowhere());

    // Words by which something is put in an order, and what is added up.

    [Rule]
    static Facts<Happens> GivesWords(Table<BodyTask> all, Table<OrderKey> keys) =>
        from one in all.Rows
        where one.Do == Task.GiveWords
        join key in keys.Rows on one.Node equals key.By
        select new Happens(
            one.In, one.Body, new Moment(one.Place, 0, key.Place), key.IsDescending ? Happening.GiveInverted : Happening.GiveWords, 0, Nowhere(), Marks.Kernel(), Marks.Kernel(), Marks.Kernel(), key.Value, null, Nowhere());

    static bool IsAll(Ref<Node> total) => total.Kind == NodeKind.Total && (Combining)total.Operator == Combining.All;

    [Rule]
    static Facts<Reckoning> Amounts(Table<BodyTask> all) =>
        from one in all.Rows
        where one.Do == Task.GiveAmount
        from amount in one.Node.Second
        from slot in one.In.Slots.Part(Marks.Inverse - 1, 3).Rows
        let isValue = slot.Number < Marks.Inverse
        select new Reckoning(
            one.In, one.Body, Of(one.Node, isValue ? Marks.Test : slot.Number), isValue ? Reckoned.Leaf : slot.Number == Marks.Inverse ? Reckoned.Not : Reckoned.Wide, 0, Nowhere(), Nowhere(), amount,
            Of(one.Node, slot.Number == Marks.Wide && IsAll(one.Node) ? Marks.Inverse : Marks.Test), Marks.Kernel(), Marks.Kernel());

    [Rule]
    static Facts<Happens> GivesAmount(Table<BodyTask> all) =>
        from one in all.Rows
        where one.Do == Task.GiveAmount
        select new Happens(
            one.In, one.Body, new Moment(one.Place, 0, 0), Happening.Give, 0, Nowhere(), Of(one.Node, one.Node.Kind == NodeKind.Total ? Marks.Wide : Marks.Test), Marks.Kernel(), Marks.Kernel(), null, null, Nowhere());

    // The places of a group: what they begin with, what each row gives them, and what they have in the end.

    static Label PlaceIn(Ref<Node> group, int part) => new(Parameter.ApplyWrites, Times.Of(group.Number, 0), part);

    [Rule]
    static Facts<Happens> Begins(Table<BodyTask> all) =>
        from one in all.Rows
        where one.Do == Task.GiveStart
        select new Happens(one.In, one.Body, new Moment(one.Place, 0, 0), Happening.Give, 0, Nowhere(), Of(one.Node, Marks.Zero), Marks.Kernel(), Marks.Kernel(), null, null, Nowhere());

    [Rule]
    static Facts<Reckoning> Beginnings(Table<BodyTask> all, Table<NeededTotal> totals) =>
        from one in all.Rows
        where one.Do == Task.GiveStart
        join total in totals.Rows on one.Node equals total.Group
        let combine = (Combining)total.Total.Operator
        select new Reckoning(
            one.In, one.Body, Of(total.Total, Marks.Zero), combine == Combining.Sum ? Reckoned.WideNumber : Reckoned.Number, combine is Combining.Min or Combining.All ? -1 : 0, Nowhere(), Nowhere(), null, Marks.Kernel(),
            Marks.Kernel(), Marks.Kernel());

    [Rule]
    static Facts<Happens> GivesBeginnings(Table<BodyTask> all, Table<NeededTotal> totals) =>
        from one in all.Rows
        where one.Do == Task.GiveStart
        join total in totals.Rows on one.Node equals total.Group
        select new Happens(one.In, one.Body, new Moment(one.Place, 1, total.Place), Happening.Give, 0, Nowhere(), Of(total.Total, Marks.Zero), Marks.Kernel(), Marks.Kernel(), null, null, Nowhere());

    [Rule]
    static Facts<Reckoning> RowsKept(Table<BodyTask> all) =>
        from one in all.Rows
        where one.Do == Task.GiveTotals
        select new Reckoning(
            one.In, one.Body, Of(one.Node, Marks.Owner), Reckoned.Column, 0, new Label(Parameter.KeepIndex, Times.Of(one.Node.Number, Arranging.KeptBy), 0), Nowhere(), null, Marks.Kernel(), Marks.Kernel(), Marks.Kernel());

    [Rule]
    static Facts<Happens> GivesTotals(Table<BodyTask> all, Table<NeededTotal> totals) =>
        from one in all.Rows
        where one.Do == Task.GiveTotals
        join total in totals.Rows on one.Node equals total.Group
        select new Happens(
            one.In, one.Body, new Moment(one.Place, 0, total.Place), (Combining)total.Total.Operator == Combining.Sum ? Happening.GiveTotal : Happening.GiveBest, 0, PlaceIn(one.Node, 2 + total.Place),
            Of(one.Node, Marks.Owner), Marks.Kernel(), Marks.Kernel(), total.Total.Second, null, Nowhere());

    static bool IsRowOf(Ref<Inside> part) => part.Place == 0 && part.Role == (part.Of.Kind == NodeKind.Group ? 2 : 0);

    [Rule]
    static Facts<Reckoning> RowsGivenTo(Table<BodyTask> all, Table<Inside> parts) =>
        from one in all.Rows
        where one.Do == Task.GiveToPlace
        join part in parts.Rows on one.Node equals part.Of
        where IsRowOf(part)
        select new Reckoning(
            one.In, one.Body, Of(one.Node, one.Node.GoesToGroup is null ? Marks.Owner : Marks.Member), Reckoned.Leaf, 0, Nowhere(), Nowhere(), part.Part, Marks.Kernel(), Marks.Kernel(), Marks.Kernel());

    [Rule]
    static Facts<Reckoning> GroupsGivenTo(Table<BodyTask> all) =>
        from one in all.Rows
        where one.Do == Task.GiveToPlace
        from fact in one.Node.GoesToGroup
        select new Reckoning(one.In, one.Body, Of(one.Node, Marks.Owner), Reckoned.Column, 0, Unite.GroupOf(fact), Nowhere(), null, Of(one.Node, Marks.Member), Marks.Kernel(), Marks.Kernel());

    /// <summary>How the place of a row takes a value.</summary>
    internal static Happening ChangeBy(Combining combine) => combine == Combining.Only ? Happening.Claim : combine == Combining.Sum ? Happening.AddTo : combine is Combining.Min or Combining.All ? Happening.Lower : Happening.Raise;

    [Rule]
    static Facts<Happens> NotesGroup(Table<BodyTask> all) =>
        from one in all.Rows
        where one.Do == Task.GiveToPlace && one.Node.Kind == NodeKind.Group
        select new Happens(one.In, one.Body, new Moment(one.Place, 0, 0), Happening.Note, 0, PlaceIn(one.Node, 1), Of(one.Node, Marks.Owner), Marks.Kernel(), Marks.Kernel(), null, null, Nowhere());

    [Rule]
    static Facts<Happens> ChangesTotals(Table<BodyTask> all, Table<NeededTotal> totals) =>
        from one in all.Rows
        where one.Do == Task.GiveToPlace
        join total in totals.Rows on one.Node equals total.Group
        select new Happens(
            one.In, one.Body, new Moment(one.Place, 1, total.Place), ChangeBy((Combining)total.Total.Operator), 0, PlaceIn(one.Node, 2 + total.Place), Of(one.Node, Marks.Owner), Marks.Kernel(), Marks.Kernel(),
            total.Total.Second, null, Nowhere());

    // The same for facts of which there is one for each row.

    [Rule]
    static Facts<Happens> NotesFact(Table<BodyTask> all) =>
        from one in all.Rows
        where one.Do == Task.GiveToPlace
        from fact in one.Node.Declared
        where fact.Combine != Combining.Only
        select new Happens(
            one.In, one.Body, new Moment(one.Place, 0, 0), Happening.Note, 0, new Label(Parameter.PlaceIsThere, fact.Number, 0), Of(one.Node, Marks.Owner), Marks.Kernel(),
            Marks.Kernel(), one.Node, null, Nowhere());

    [Rule]
    static Facts<Happens> ChangesFact(Table<BodyTask> all, Table<Inside> parts) =>
        from one in all.Rows
        where one.Do == Task.GiveToPlace
        from fact in one.Node.Declared
        join part in parts.Rows on one.Node equals part.Of
        where part.Place == 1
        select new Happens(
            one.In, one.Body, new Moment(one.Place, 1, 0), ChangeBy(fact.Combine), 0, new Label(Parameter.PlaceValue, fact.Number, 1), Of(one.Node, Marks.Owner), Marks.Kernel(), Marks.Kernel(), part.Part, null, Nowhere());

    // Bodies about the facts that a repeat makes, which read only the columns that they are handed, and the checks on new facts. The columns of a fact are
    // handed by the numbers of their parts, and others in their order.

    const int Read = 200, Most = 201, Missing = 202, Present = 203, Looked = 204, Told = 205, Counted = 206, Position = 207, Nothing = 208, OfColumn = 300, MostOfColumn = 8;

    static Mark Column(Ref<Node> node, int column, int role) => Of(node, OfColumn + MostOfColumn * column + role);

    static bool ReadsOne(Task task) => task is Task.GiveIsTooDeep or Task.GiveIsAtDepth or Task.GiveIsLeft or Task.GiveFinalPlace;

    [Rule]
    static Facts<Reckoning> Handled(Table<BodyTask> all, Table<HandedTo> handed) =>
        from one in all.Rows
        where ReadsOne(one.Do)
        join first in handed.Rows on new { one.In, one.Body } equals new { first.In, first.Body }
        where first.Place == 0
        select new Reckoning(one.In, one.Body, Of(one.Node, Read), Reckoned.Column, 0, first.Is, Nowhere(), null, Marks.Kernel(), Marks.Kernel(), Marks.Kernel());

    /// <summary>Whether a candidate is nested deeper than its fact states.</summary>
    [Rule]
    static Facts<Reckoning> Deepest(Table<BodyTask> all) =>
        from one in all.Rows
        where one.Do == Task.GiveIsTooDeep
        from fact in one.Node.Declared
        from slot in one.In.Slots.Part(0, 2).Rows
        let isLimit = slot.Number == 0
        select new Reckoning(
            one.In, one.Body, Of(one.Node, isLimit ? Most : Told), isLimit ? Reckoned.Number : Reckoned.Operation, isLimit ? fact.Nesting : (int)BinaryKind.Greater, Nowhere(), Nowhere(), null,
            isLimit ? Marks.Kernel() : Of(one.Node, Read), isLimit ? Marks.Kernel() : Of(one.Node, Most), Marks.Kernel());

    /// <summary>Whether a row is as deep as the kernels go now, or whether it is that deep or deeper.</summary>
    [Rule]
    static Facts<Reckoning> Depth(Table<BodyTask> all, Table<HandedTo> handed) =>
        from one in all.Rows
        where one.Do == Task.GiveIsAtDepth || one.Do == Task.GiveIsLeft
        join second in handed.Rows on new { one.In, one.Body } equals new { second.In, second.Body }
        where second.Place == 1
        from slot in one.In.Slots.Part(0, 2).Rows
        let isRows = slot.Number == 0
        select new Reckoning(
            one.In, one.Body, Of(one.Node, isRows ? Most : Told), isRows ? Reckoned.Rows : Reckoned.Operation, isRows ? 0 : (int)(one.Do == Task.GiveIsLeft ? BinaryKind.GreaterOrEqual : BinaryKind.Equal), isRows ? second.Is : Nowhere(), Nowhere(), null,
            isRows ? Marks.Kernel() : Of(one.Node, Read), isRows ? Marks.Kernel() : Of(one.Node, Most), Marks.Kernel());

    /// <summary>The place that a row gets after those of rows that are less deep.</summary>
    [Rule]
    static Facts<Reckoning> NextPlaces(Table<BodyTask> all, Table<HandedTo> handed) =>
        from one in all.Rows
        where one.Do == Task.GiveNextPlace
        join first in handed.Rows on new { one.In, one.Body } equals new { first.In, first.Body }
        from slot in one.In.Slots.Part(0, 3).Rows
        let role = slot.Number
        select new Reckoning(
            one.In, one.Body, Of(one.Node, role == 0 ? Counted : role == 1 ? Position : Told), role == 0 ? Reckoned.Rows : role == 1 ? Reckoned.Here : Reckoned.Operation, role == 2 ? (int)BinaryKind.Add : 0,
            role == 0 ? first.Is : Nowhere(), Nowhere(), null, role == 2 ? Of(one.Node, Counted) : Marks.Kernel(), role == 2 ? Of(one.Node, Position) : Marks.Kernel(), Marks.Kernel());

    /// <summary>The place that a row that is referred to has now, or -1 if there is none.</summary>
    [Rule]
    static Facts<Reckoning> FinalPlaces(Table<BodyTask> all, Table<HandedTo> handed) =>
        from one in all.Rows
        where one.Do == Task.GiveFinalPlace
        join second in handed.Rows on new { one.In, one.Body } equals new { second.In, second.Body }
        where second.Place == 1
        from slot in one.In.Slots.Part(0, 5).Rows
        let role = slot.Number
        select new Reckoning(
            one.In, one.Body, Of(one.Node, role == 0 ? Nothing : role == 1 ? Present : role == 2 ? Looked : role == 3 ? Missing : Told),
            role == 0 || role == 3 ? Reckoned.Number : role == 1 ? Reckoned.Operation : role == 2 ? Reckoned.ColumnOrNothing : Reckoned.Choice, role == 1 ? (int)BinaryKind.GreaterOrEqual : role == 3 ? -1 : 0,
            role == 2 ? second.Is : Nowhere(), Nowhere(), null, role == 1 || role == 2 ? Of(one.Node, Read) : role == 4 ? Of(one.Node, Present) : Marks.Kernel(),
            role == 1 ? Of(one.Node, Nothing) : role == 4 ? Of(one.Node, Looked) : Marks.Kernel(), role == 4 ? Of(one.Node, Missing) : Marks.Kernel());

    static bool GivesOne(Task task) => task is Task.GiveIsTooDeep or Task.GiveIsAtDepth or Task.GiveIsLeft or Task.GiveNextPlace or Task.GiveFinalPlace;

    [Rule]
    static Facts<Happens> GivesHandled(Table<BodyTask> all) =>
        from one in all.Rows
        where GivesOne(one.Do)
        select new Happens(one.In, one.Body, new Moment(one.Place, 0, 0), Happening.Give, 0, Nowhere(), Of(one.Node, Told), Marks.Kernel(), Marks.Kernel(), null, null, Nowhere());

    // The words of a fact that is about to be merged, column by column.

    [Rule]
    static Facts<Happens> GivesWordsOfFact(Table<BodyTask> all, Table<HandedTo> handed) =>
        from one in all.Rows
        where one.Do == Task.GiveWordsOfFact
        from fact in one.Node.Declared
        from field in fact.Columns.Rows
        let column = fact.Columns.IndexOf(field) ?? 0
        join given in handed.Rows on new { one.In, one.Body } equals new { given.In, given.Body }
        where given.Place == Labels.PartOf(column, 0)
        select new Happens(one.In, one.Body, new Moment(one.Place, 0, column), Happening.GiveWords, 0, Nowhere(), Marks.Kernel(), Marks.Kernel(), Marks.Kernel(), null, field, given.Is);

    // How deep a candidate is nested: one more than the deepest row that it refers to.

    [Rule]
    static Facts<Reckoning> DepthNumbers(Table<BodyTask> all) =>
        from one in all.Rows
        where one.Do == Task.GiveDepth
        from slot in one.In.Slots.Part(0, 2).Rows
        select new Reckoning(one.In, one.Body, Of(one.Node, slot.Number == 0 ? Nothing : Position), Reckoned.Number, slot.Number, Nowhere(), Nowhere(), null, Marks.Kernel(), Marks.Kernel(), Marks.Kernel());

    static Reckoned FormOfNested(int role) => role == 0 ? Reckoned.Column : role == 2 ? Reckoned.ColumnOrNothing : role == 4 ? Reckoned.Choice : Reckoned.Operation;

    static Mark MostBefore(Ref<NestedHanded> one) => one.NestedHandedBefore is { } before ? Column(one.Of.Node, before, 5) : Of(one.Of.Node, Nothing);

    /// <summary>For each such column: the row that one is nested in, whether there is one, how deep that is, one more, that or nothing, and the most until then.</summary>
    [Rule]
    static Facts<Reckoning> Depths(Table<NestedHanded> columns) =>
        from one in columns.Rows
        from slot in one.Of.In.Slots.Part(0, 6).Rows
        let role = slot.Number
        let column = one.Column
        let node = one.Of.Node
        select new Reckoning(
            one.Of.In, one.Of.Body, Column(node, column, role), FormOfNested(role), (int)(role == 1 ? BinaryKind.GreaterOrEqual : role == 3 ? BinaryKind.Add : BinaryKind.Max),
            role == 0 ? one.Is : new Label(Parameter.TableNesting, one.In.Number, 0), Nowhere(), null,
            role switch { 0 => Marks.Kernel(), 1 or 2 => Column(node, column, 0), 3 => Column(node, column, 2), 4 => Column(node, column, 1), _ => MostBefore(one) },
            role switch { 1 => Of(node, Nothing), 3 => Of(node, Position), 4 => Column(node, column, 3), 5 => Column(node, column, one.IsOptional ? 4 : 3), _ => Marks.Kernel() },
            role == 4 ? Of(node, Nothing) : Marks.Kernel());

    [Rule]
    static Facts<Happens> GivesDepth(Table<BodyTask> all) =>
        from one in all.Rows
        where one.Do == Task.GiveDepth
        select new Happens(
            one.In, one.Body, new Moment(one.Place, 0, 0), Happening.Give, 0, Nowhere(), one.LastNestedHanded is { } last ? Column(one.Node, last, 5) : Of(one.Node, Nothing), Marks.Kernel(), Marks.Kernel(), null, null,
            Nowhere());

    // Facts at the places that a table says, which is still empty where there is none.

    static Label IndexOf(Ref<Declared> fact) => new(Parameter.TableIndex, fact.Number, 0);

    [Rule]
    static Facts<Reckoning> InOrderAt(Table<BodyTask> all) =>
        from one in all.Rows
        where one.Do == Task.GiveInOrder
        from fact in one.Node.Declared
        from slot in one.In.Slots.Part(0, 3).Rows
        let role = slot.Number
        select new Reckoning(
            one.In, one.Body, Of(one.Node, role == 0 ? Read : role == 1 ? Nothing : Present), role == 0 ? Reckoned.Column : role == 1 ? Reckoned.Number : Reckoned.Operation,
            role == 2 ? (int)BinaryKind.GreaterOrEqual : 0, role == 0 ? IndexOf(fact) : Nowhere(), Nowhere(), null, role == 2 ? Of(one.Node, Read) : Marks.Kernel(), role == 2 ? Of(one.Node, Nothing) : Marks.Kernel(),
            Marks.Kernel());

    [Rule]
    static Facts<Happens> RequiresInOrder(Table<BodyTask> all) =>
        from one in all.Rows
        where one.Do == Task.GiveInOrder
        select new Happens(one.In, one.Body, new Moment(one.Place, 0, 0), Happening.Require, 0, Nowhere(), Of(one.Node, Present), Marks.Kernel(), Marks.Kernel(), null, null, Nowhere());

    static Mark PartMark(Ref<Node> node, int part) => Of(node, OfColumn + part);

    [Rule]
    static Facts<Reckoning> InOrderParts(Table<BodyTask> all, Table<TableColumn> columns) =>
        from one in all.Rows
        where one.Do == Task.GiveInOrder
        from fact in one.Node.Declared
        join column in columns.Rows on fact equals column.Table
        let part = Labels.PartOf(column.Column, column.Leaf)
        select new Reckoning(
            one.In, one.Body, PartMark(one.Node, part), Reckoned.Stored, 0, new Label(Parameter.TableColumn, fact.Number, part), Nowhere(), null, Of(one.Node, Read), Marks.Kernel(), Marks.Kernel());

    [Rule]
    static Facts<Happens> GivesInOrder(Table<BodyTask> all, Table<TableColumn> columns) =>
        from one in all.Rows
        where one.Do == Task.GiveInOrder
        from fact in one.Node.Declared
        join column in columns.Rows on fact equals column.Table
        let part = Labels.PartOf(column.Column, column.Leaf)
        select new Happens(one.In, one.Body, new Moment(one.Place, 1, part), Happening.Give, 0, Nowhere(), PartMark(one.Node, part), Marks.Kernel(), Marks.Kernel(), null, null, Nowhere());

    // What is new in a round: the row that a rule begins with, a set's new member, and that no fact is there yet.

    const int New = 400, Row = 401, Key = 402, Placed = 403, Unmade = 404, Without = 405;

    static Label NewOf(Ref<Declared> fact) => new(Parameter.TableNew, fact.Number, 0);

    /// <summary>The rows that are new, or those that new facts are about.</summary>
    static Label ReadOf(Ref<Node> read, Ref<Declared> fact) => new(read.Kind == NodeKind.Scan || read.IsOnlyGoneThrough ? Parameter.TableNew : Parameter.TableChanged, fact.Number, 0);

    [Rule]
    static Facts<Reckoning> NewRows(Table<Doing> all) =>
        from one in all.Rows
        where one.Do == Task.BindNew && (!one.IsInFlow || one.Node.Kind != NodeKind.Scan)
        from grown in one.Node.GrownOf
        select new Reckoning(
            one.In, one.Body, Of(one.Node, New), Reckoned.Column, 0, one.IsInFlow ? RowsOf(grown.Fact) : ReadOf(one.Node, grown.Fact), Nowhere(), null, HandOf(one), Marks.Kernel(), Marks.Kernel());

    // A set's new member is at a place in the set, where the first column says whose it is.
    [Rule]
    static Facts<Reckoning> OwnersOfNew(Table<Doing> all) =>
        from one in all.Rows
        where one.Do == Task.BindNew && one.Node.IsOnlyGoneThrough && !one.IsInFlow
        from grown in one.Node.GrownOf
        select new Reckoning(
            one.In, one.Body, Of(one.Node, Row), Reckoned.Column, 0, new Label(Parameter.TableColumn, grown.Fact.Number, Labels.PartOf(0, 0)), Nowhere(), null, Of(one.Node, New), Marks.Kernel(), Marks.Kernel());

    [Rule]
    static Facts<Binding> BindsNew(Table<Doing> all) =>
        from one in all.Rows
        where one.Do == Task.BindNew
        from row in one.Node.First
        select new Binding(one.In, one.Body, new Moment(one.Place, 0, Binds), row, BoundAs.Row, null, NewRowOf(one), Nowhere());

    /// <summary>The row that something new is about. In a rule that is at once, a new row of a table is the row of the body itself.</summary>
    static Mark NewRowOf(Ref<Doing> one) =>
        one.IsInFlow ? (one.Node.Kind == NodeKind.Scan ? Marks.Kernel() : Of(one.Node, New)) : Of(one.Node, one.Node.IsOnlyGoneThrough ? Row : New);

    /// <summary>The row that a body began with, which the task that it begins with found: it is the one that this came from, or the one at hand.</summary>
    static Mark RootAfter(Ref<Doing> begins) => Arrivals.HasCome(begins.Do) && !begins.IsInFlow ? Of(begins.Node, Marks.Owner) : HandOf(begins);

    // A set's new member is the value of the column after the key, at the row that is new. It is read where the body begins.

    [Rule]
    static Facts<Reckoning> NewMembers(Table<Doing> all, Table<Doing> first) =>
        from one in all.Rows
        where one.Do == Task.DefineMember && !one.IsInFlow
        join begins in first.Rows on new { one.In, one.Body } equals new { begins.In, begins.Body }
        where begins.Place == -1
        from set in one.Node.Second
        from grown in set.GrownOf
        select new Reckoning(one.In, one.Body, Of(one.Node, New), Reckoned.Column, 0, NewOf(grown.Fact), Nowhere(), null, RootAfter(begins), Marks.Kernel(), Marks.Kernel());

    [Rule]
    static Facts<Binding> BindsMember(Table<Doing> all) =>
        from one in all.Rows
        where one.Do == Task.DefineMember
        from set in one.Node.Second
        from grown in set.GrownOf
        from member in one.Node.Third
        select new Binding(
            one.In, one.Body, new Moment(one.Place, 0, Binds), member, BoundAs.Read, null, one.IsInFlow ? Marks.Kernel() : Of(one.Node, New), new Label(Parameter.TableColumn, grown.Fact.Number, Labels.PartOf(grown.Fact.Keys, 0)));

    [Rule]
    static Facts<Reckoning> KeysOfNew(Table<BodyTask> all, Table<Inside> parts) =>
        from one in all.Rows
        where one.Do == Task.RequireNew
        join part in parts.Rows on one.Node equals part.Of
        where IsRowOf(part)
        select new Reckoning(one.In, one.Body, Of(one.Node, Key), Reckoned.Leaf, 0, Nowhere(), Nowhere(), part.Part, Marks.Kernel(), Marks.Kernel(), Marks.Kernel());

    [Rule]
    static Facts<Reckoning> IsUnmade(Table<BodyTask> all) =>
        from one in all.Rows
        where one.Do == Task.RequireNew
        from fact in one.Node.Declared
        from slot in one.In.Slots.Part(0, 3).Rows
        let role = slot.Number
        select new Reckoning(
            one.In, one.Body, Of(one.Node, role == 0 ? Placed : role == 1 ? Without : Unmade), role == 0 ? Reckoned.Column : role == 1 ? Reckoned.Number : Reckoned.Operation,
            role == 2 ? (int)BinaryKind.Less : 0, role == 0 ? IndexOf(fact) : Nowhere(), Nowhere(), null, role == 0 ? Of(one.Node, Key) : role == 2 ? Of(one.Node, Placed) : Marks.Kernel(),
            role == 2 ? Of(one.Node, Without) : Marks.Kernel(), Marks.Kernel());

    [Rule]
    static Facts<Happens> RequiresUnmade(Table<BodyTask> all) =>
        from one in all.Rows
        where one.Do == Task.RequireNew
        select new Happens(one.In, one.Body, new Moment(one.Place, 0, 0), Happening.Require, 0, Nowhere(), Of(one.Node, Unmade), Marks.Kernel(), Marks.Kernel(), null, null, Nowhere());

    [Rule]
    static Facts<Happens> RequiresUnknown(Table<BodyTask> all) =>
        from one in all.Rows
        where one.Do == Task.RequireUnknown
        select new Happens(one.In, one.Body, new Moment(one.Place, 0, 0), Happening.RequireUnknown, 0, Nowhere(), Marks.Kernel(), Marks.Kernel(), Marks.Kernel(), one.Node, null, Nowhere());

    // The rows of a relation that refer to the row that a new fact is about. They are next to each other among the members of that row, or in the list of it
    // if they still come.

    const int RefNew = 410, RefOwn = 411, RefRow = 412, After = 413, RefEnd = 414, Has = 415, IsIts = 416;

    static Label ListAt(Ref<Node> reference, Parameter parameter, int word) => new(parameter, Times.BeforeNodes(8, reference.Number, 0), word);

    static Label GatheredAt(Ref<Node> reference, Parameter parameter) => new(parameter, Times.AfterNodes(0, reference.Number, 1), 0);

    static bool GoesToReferring(Task task) => Arrivals.GoesOnRows(task) || Arrivals.HasCome(task);

    static bool AsksWhereReferring(Task task) => Arrivals.GoesOnRows(task) || task is Task.StoreRange or Task.HandOn;

    /// <summary>The row that a body began with, which is the one that the new fact is read at.</summary>
    static Mark RootOf(Ref<BodyTask> one) => one.RootRow is { } root ? root : Marks.Kernel();

    static Mark ReferredRow(Ref<BodyTask> one) => Of(one.Node, one.Node.IsOnlyGoneThrough && !one.IsFlowTask ? RefOwn : RefNew);

    /// <summary>The column of a fact's table that says which row each fact is about.</summary>
    static Label RowsOf(Ref<Declared> fact) => new(Parameter.TableColumn, fact.Number, Labels.PartOf(0, 0));

    static Mark ReferringRow(Ref<Node> read) => Of(read, read.IsChainJoin ? Marks.Member : RefRow);

    [Rule]
    static Facts<Reckoning> Referred(Table<BodyTask> all, Table<FactRead> reads) =>
        from one in all.Rows
        where GoesToReferring(one.Do) || one.Do is Task.StoreRange or Task.HandOn
        join read in reads.Rows on one.Node equals read.Read
        from grown in one.Node.GrownOf
        select new Reckoning(
            one.In, one.Body, Of(one.Node, RefNew), Reckoned.Column, 0, one.IsFlowTask ? RowsOf(grown.Fact) : ReadOf(one.Node, grown.Fact), Nowhere(), null, RootOf(one), Marks.Kernel(), Marks.Kernel());

    [Rule]
    static Facts<Reckoning> OwnersOfReferred(Table<BodyTask> all, Table<FactRead> reads) =>
        from one in all.Rows
        where (GoesToReferring(one.Do) || one.Do is Task.StoreRange or Task.HandOn) && one.Node.IsOnlyGoneThrough && !one.IsFlowTask
        join read in reads.Rows on one.Node equals read.Read
        from grown in one.Node.GrownOf
        select new Reckoning(
            one.In, one.Body, Of(one.Node, RefOwn), Reckoned.Column, 0, new Label(Parameter.TableColumn, grown.Fact.Number, Labels.PartOf(0, 0)), Nowhere(), null, Of(one.Node, RefNew), Marks.Kernel(), Marks.Kernel());

    [Rule]
    static Facts<Reckoning> Gathered(Table<BodyTask> all, Table<FactRead> reads) =>
        from one in all.Rows
        where AsksWhereReferring(one.Do) && !one.Node.IsChainJoin
        join read in reads.Rows on one.Node equals read.Read
        from slot in one.In.Slots.Part(0, 4).Rows
        let role = slot.Number
        select new Reckoning(
            one.In, one.Body, Of(one.Node, role == 0 ? Marks.Start : role == 1 ? After : role == 2 ? RefEnd : Marks.Count), role == 0 || role == 2 ? Reckoned.Column : Reckoned.Operation,
            role == 1 ? (int)BinaryKind.Add : role == 3 ? (int)BinaryKind.Subtract : 0, role == 0 || role == 2 ? GatheredAt(read.Lists, Parameter.GatherStart) : Nowhere(), Nowhere(), null,
            role == 0 || role == 1 ? ReferredRow(one) : role == 2 ? Of(one.Node, After) : Of(one.Node, RefEnd), role == 1 ? Of(one.Node, Marks.One) : role == 3 ? Of(one.Node, Marks.Start) : Marks.Kernel(),
            Marks.Kernel());

    [Rule]
    static Facts<Reckoning> RowsGathered(Table<BodyTask> all, Table<FactRead> reads) =>
        from one in all.Rows
        where GoesToReferring(one.Do) && !one.Node.IsChainJoin
        join read in reads.Rows on one.Node equals read.Read
        select new Reckoning(
            one.In, one.Body, Of(one.Node, RefRow), Reckoned.Column, 0, GatheredAt(read.Lists, Parameter.GatherMembers), Nowhere(), null, Of(one.Node, Marks.Member), Marks.Kernel(), Marks.Kernel());

    [Rule]
    static Facts<Happens> GoesAlongReferences(Table<BodyTask> all, Table<FactRead> reads) =>
        from one in all.Rows
        where Arrivals.GoesOnRows(one.Do) && one.Node.IsChainJoin
        join read in reads.Rows on one.Node equals read.Read
        select new Happens(
            one.In, one.Body, new Moment(one.Place, one.Part, Opens), Happening.Chain, 0, ListAt(read.Lists, Parameter.ChainHeads, 0), ReferredRow(one), Marks.Kernel(), Of(one.Node, Marks.Member), null, null,
            ListAt(read.Lists, Parameter.ChainNext, 0));

    // A list has the rows of all with the same hash.
    static bool AsksForRow(Task task) => Arrivals.GoesOnRows(task) || task == Task.Enter;

    [Rule]
    static Facts<Reckoning> IsReferring(Table<BodyTask> all, Table<FactRead> reads) =>
        from one in all.Rows
        where AsksForRow(one.Do) && one.Node.IsChainJoin
        join read in reads.Rows on one.Node equals read.Read
        from slot in one.In.Slots.Part(0, 2).Rows
        let isWord = slot.Number == 0
        select new Reckoning(
            one.In, one.Body, Of(one.Node, isWord ? Has : IsIts), isWord ? Reckoned.Column : Reckoned.Operation, isWord ? 0 : (int)BinaryKind.Equal, isWord ? ListAt(read.Lists, Parameter.ChainWords, 1) : Nowhere(),
            Nowhere(), null, isWord ? Of(one.Node, Marks.Member) : Of(one.Node, Has), isWord ? Marks.Kernel() : ReferredRow(one), Marks.Kernel());

    [Rule]
    static Facts<Happens> RequiresReferring(Table<BodyTask> all, Table<FactRead> reads) =>
        from one in all.Rows
        where AsksForRow(one.Do) && one.Node.IsChainJoin
        join read in reads.Rows on one.Node equals read.Read
        select new Happens(one.In, one.Body, new Moment(one.Place, one.Part, Tests), Happening.Require, 0, Nowhere(), Of(one.Node, IsIts), Marks.Kernel(), Marks.Kernel(), null, null, Nowhere());

    [Rule]
    static Facts<Binding> RowsReferring(Table<BodyTask> all, Table<FactRead> reads) =>
        from one in all.Rows
        where GoesToReferring(one.Do)
        join read in reads.Rows on one.Node equals read.Read
        where read.Leaf.Kind == NodeKind.Scan
        from row in read.Leaf.First
        select new Binding(one.In, one.Body, new Moment(one.Place, one.Part, Binds), row, BoundAs.Row, null, ReferringRow(one.Node), Nowhere());

    [Rule]
    static Facts<Binding> KeptOfReferring(Table<BodyTask> all, Table<FactRead> reads, Table<Keeps> kept) =>
        from one in all.Rows
        where GoesToReferring(one.Do)
        join read in reads.Rows on one.Node equals read.Read
        where read.Leaf.Kind != NodeKind.Scan
        join variable in kept.Rows on read.Leaf equals variable.Relation
        select new Binding(one.In, one.Body, new Moment(one.Place, one.Part, Binds), variable.Variable, BoundAs.Kept, read.Leaf, ReferringRow(one.Node), Nowhere());

    // What a part of a rule that is at once ends with, and what it was given.

    [Rule]
    static Facts<Reckoning> CameAtOnce(Table<Doing> all) =>
        from one in all.Rows
        where one.IsInFlow && Arrivals.HasCome(one.Do)
        select new Reckoning(one.In, one.Body, Of(one.Node, Marks.Member), Reckoned.Met, (int)one.MetBefore, Nowhere(), Nowhere(), null, Marks.Kernel(), Marks.Kernel(), Marks.Kernel());

    [Rule]
    static Facts<Happens> HandsOn(Table<BodyTask> all) =>
        from one in all.Rows
        where one.Do == Task.HandOn && one.Node.Kind != NodeKind.Join && !one.Node.IsChainJoin && !one.Node.IsListSet
        select new Happens(one.In, one.Body, new Moment(one.Place, one.Part, Tests), Happening.Go, 0, Nowhere(), Of(one.Node, Marks.Start), Of(one.Node, Marks.Count), Marks.Kernel(), null, null, Nowhere());

    [Rule]
    static Facts<Happens> HandsOnJoined(Table<BodyTask> all) =>
        from one in all.Rows
        where one.Do == Task.HandOn && one.Node.Kind == NodeKind.Join && !one.Node.IsChainSide.Contains(Arrivals.TurnOf(one.Number))
        select new Happens(one.In, one.Body, new Moment(one.Place, one.Part, Tests), Happening.Go, 0, Nowhere(), Of(one.Node, StartRole(one)), Of(one.Node, CountRole(one)), Marks.Kernel(), null, null, Nowhere());

    [Rule]
    static Facts<Happens> HandsOnChains(Table<BodyTask> all, Table<Seek> sides) =>
        from one in all.Rows
        where one.Do == Task.HandOn
        join side in sides.Rows on new { User = one.Node, Number = Arrivals.TurnOf(one.Number) } equals new { side.User, side.Number }
        where Arrivals.IsChain(side)
        from place in side.BucketsAt
        select new Happens(
            one.In, one.Body, new Moment(one.Place, one.Part, Tests), Happening.Follow, side.Number, new Label(Parameter.ChainHeads, place, 0), Marks.Kernel(), Marks.Kernel(), Marks.Kernel(), one.Node, null, Nowhere());

    [Rule]
    static Facts<Happens> HandsOnReferences(Table<BodyTask> all, Table<FactRead> reads) =>
        from one in all.Rows
        where one.Do == Task.HandOn && one.Node.IsChainJoin
        join read in reads.Rows on one.Node equals read.Read
        select new Happens(
            one.In, one.Body, new Moment(one.Place, one.Part, Tests), Happening.Follow, 0, ListAt(read.Lists, Parameter.ChainHeads, 0), ReferredRow(one), Marks.Kernel(), Marks.Kernel(), null, null, Nowhere());

    [Rule]
    static Facts<Happens> PutsIn(Table<BodyTask> all) =>
        from one in all.Rows
        where one.Do == Task.PutIn
        select new Happens(one.In, one.Body, new Moment(one.Place, one.Part, Tests), Happening.Insert, 0, Nowhere(), Marks.Kernel(), Marks.Kernel(), Marks.Kernel(), one.Node, null, Nowhere());
}
