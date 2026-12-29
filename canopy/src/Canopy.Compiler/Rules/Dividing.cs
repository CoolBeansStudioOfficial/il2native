using Canopy.Compiler.Division;
using Canopy.Compiler.Plan;

namespace Canopy.Compiler.Rules;

// The division of a plan, as rules: from the relations of its rules to commands, and to what their kernels do.
//
// Every kind of relation has rules of its own. They say
//   - which variables its input must have (NeededAfter, from the output of a rule down to what it goes over),
//   - where its rows are, if they are stored (AlsoCalled for how many there are, and which columns each variable has, and Keeps in which way),
//   - which commands make them (Command and Argument), and
//   - what the kernels of these do (Doing).
// All facts have the partition that they are for, because back ends may do something in different ways. What is the same for all of them needs
// no rule more for that: it is said for each partition. All plans of a program and all back ends are divided in one run.
//
// How a column is called follows from the command that makes it, so none of this waits for anything else, and a rule needs a join only for what
// it must know and not for what it names. A new kind of relation needs no change in another one's rules.

/// <summary>A plan as one back end is to run it.</summary>
/// <param name="IsMerged">Whether steps are merged into larger kernels.</param>
/// <param name="IsSolved">Whether the plan is a solution, whose rules are no longer looked at one by one.</param>
/// <param name="Slots">All numbers there are, so that a rule can make as many of something as it needs.</param>
[Table] public readonly partial record struct Partition(Target Target, bool IsMerged, bool IsSolved, Range<Slot> Slots);

/// <summary>A step of the plan that is a rule or the general form of several, and is divided by rules and not by C#.</summary>
/// <param name="Step">Its number among the steps of the plan, as <see cref="Time.Step"/> has it.</param>
/// <param name="GoesToPlaces">Whether what it makes goes straight to the places that its fact has for each row that it could be about.</param>
[Table] public readonly partial record struct DividedRule(Ref<Partition> In, int Step, Ref<Owner> Rule, bool GoesToPlaces);

/// <summary>A rule in a step that is divided by rules, alone or with others. What does not depend on how it ends is said for these.</summary>
[Fact(Combine.Any)] public readonly partial record struct OwnerIn(Ref<Partition> In, int Step, Ref<Owner> Rule);

/// <summary>
/// That the facts of a repeat are tables that get longer in each round, for a partition. Another may run the same repeat otherwise: a
/// processor can spread what a card does in rounds.
/// </summary>
[Fact(Combine.Union)] public readonly partial record struct RunsInRounds(Ref<Partition> In, Ref<Together> Repeat);

// What is asked for.

/// <summary>A variable that an expression, or anything else in a rule, uses.</summary>
[Fact(Combine.Union)] public readonly partial record struct UsesVariable(Ref<Node> Node, Ref<Node> Variable);

/// <summary>That something after a relation uses a variable of its rows. The relation itself may not have it.</summary>
[Fact(Combine.Union)] public readonly partial record struct NeededAfter(Ref<Node> Relation, Ref<Node> Variable);

/// <summary>A variable that rows of a relation have.</summary>
[Fact(Combine.Union)] public readonly partial record struct Has(Ref<Node> Relation, Ref<Node> Variable);

// Where rows are.

/// <summary>How a variable of some rows is kept.</summary>
public enum Located
{
    /// <summary>It is the number of the row.</summary>
    Row,

    /// <summary>It has columns.</summary>
    Columns,

    /// <summary>The same for a bool whose column counts what makes it false.</summary>
    Inverted,
}

/// <summary>
/// That the rows of a relation have a variable once they are stored, and how it is kept. Its columns are called <see cref="Labels.VariableOf"/>.
/// It is only there if something needs it.
/// </summary>
[Fact(Combine.Only)] public readonly partial record struct Keeps(Ref<Node> Relation, Ref<Node> Variable, Located As);

/// <summary>
/// That what goes by one name is what another one names. The rows of a relation go by its number, and with this whoever stores them says how
/// many they are, so that nobody who goes over them needs to know what stores them.
/// </summary>
[Fact(Combine.Any)] public readonly partial record struct AlsoCalled(Ref<Partition> In, Label Name, Label Is);

// Commands.

/// <summary>A command, without its arguments. A loop is one too, and those that are in it have its time but for <see cref="Time.Inside"/>.</summary>
/// <param name="Rule">The rule whose cost it is part of.</param>
[Fact(Combine.Any)] public readonly partial record struct Command(Ref<Partition> In, Time At, CommandKind Do, Ref<Owner>? Rule);

/// <summary>How a column is stored.</summary>
public enum Stored { Narrow, Wide, Small, Text }

/// <summary>What is given to a parameter of a command.</summary>
public enum Giving
{
    /// <summary>This says nothing.</summary>
    Nothing,

    /// <summary>The number of the column with a label. The command reads or changes it.</summary>
    Column,

    /// <summary>The same for a column that this command makes. It is called after the command and the parameter.</summary>
    NewColumn,

    /// <summary>The number of the row count with a label, and the same for one that this command makes.</summary>
    Count, NewCount,

    /// <summary>
    /// The number of a kernel. The label is that of its body, which other kernels may have too, and the number says which <see cref="KernelForm"/>
    /// it has. A command that takes several has them one after another, by their item.
    /// </summary>
    Kernel,

    /// <summary>The columns and the row counts that the kernels of the command read. They are only known once their lines are found.</summary>
    ColumnsRead, CountsRead,

    /// <summary>The number itself.</summary>
    Number,

    /// <summary>What <see cref="ArgumentKind"/> says for them.</summary>
    True, False, Null, Combine, Rounds, List, Record, LastList,

    /// <summary>The number of a growing fact, by that among all of them.</summary>
    Grown,

    /// <summary>In place of a row count, or of the list of the columns that go with it: all that earlier steps gave for the table.</summary>
    Earlier,

    /// <summary>What is said to whoever wrote the rules if something is wrong: that there are two values for a key of the table, that references between its rows form a loop, or that a row is nested too deep.</summary>
    TwoValues, FormsLoop, TooDeep,

    /// <summary>Every value that what is carried by the command can have.</summary>
    States,

    /// <summary>The number of the kernel with a label that an earlier command of the step has.</summary>
    KernelMade,
}

/// <summary>What is given to a parameter, or is one of the items of what is given.</summary>
public readonly record struct Handed(Giving Is, Label Label, Stored Stored, int Number);

/// <summary>What a command is given.</summary>
/// <param name="Item">Which list or record it is in or begins, if there are several.</param>
/// <param name="Field">Which field of a record it is or is in, from 1 on. 0 for what is not in a record.</param>
/// <param name="Place">For what is in a list: its place, above 0. Places need not follow each other. A new column has it as the part of its label.</param>
/// <param name="Table">For what is said if something is wrong.</param>
[Fact(Combine.Any)] public readonly partial record struct Argument(Ref<Partition> In, Time At, Parameter As, int Item, int Field, int Place, Handed Value, Ref<Declared>? Table);

/// <summary>Everything that can be given.</summary>
static class Hand
{
    /// <summary>For a parameter that other rules say something of, or that is a list.</summary>
    public static Handed Nothing() => new(Giving.Nothing, Labels.One(), Stored.Narrow, 0);

    public static Handed Column(Label label) => new(Giving.Column, label, Stored.Narrow, 0);

    public static Handed NewColumn(Stored stored) => new(Giving.NewColumn, Labels.One(), stored, 0);

    public static Handed Count(Label label) => new(Giving.Count, label, Stored.Narrow, 0);

    public static Handed NewCount() => new(Giving.NewCount, Labels.One(), Stored.Narrow, 0);

    public static Handed Kernel(KernelForm form, Label body) => new(Giving.Kernel, body, Stored.Narrow, (int)form);

    public static Handed States() => new(Giving.States, Labels.One(), Stored.Narrow, 0);

    /// <summary>What the kernels of the command read.</summary>
    public static Handed ColumnsRead() => new(Giving.ColumnsRead, Labels.One(), Stored.Narrow, 0);

    public static Handed CountsRead() => new(Giving.CountsRead, Labels.One(), Stored.Narrow, 0);

    public static Handed Number(int number) => new(Giving.Number, Labels.One(), Stored.Narrow, number);

    /// <summary>Begins one of several lists. What has the same item is in it.</summary>
    public static Handed List() => new(Giving.List, Labels.One(), Stored.Narrow, 0);

    public static Handed Combine(Parallel.GrownCombine combine) => new(Giving.Combine, Labels.One(), Stored.Narrow, (int)combine);

    /// <summary>Says that the command has its last argument, which is a list.</summary>
    public static Handed LastList() => new(Giving.LastList, Labels.One(), Stored.Narrow, 0);

    public static Handed Rounds(Parallel.Rounds rounds) => new(Giving.Rounds, Labels.One(), Stored.Narrow, (int)rounds);

    /// <summary>A kernel that another command of the step, one before this, has.</summary>
    public static Handed KernelMade(Label body) => new(Giving.KernelMade, body, Stored.Narrow, 0);

    public static Handed Grown(int number) => new(Giving.Grown, Labels.One(), Stored.Narrow, number);

    /// <summary>For something that the table alone says.</summary>
    public static Handed Said(Giving what) => new(what, Labels.One(), Stored.Narrow, 0);

    public static Handed Flag(bool isSo) => new(isSo ? Giving.True : Giving.False, Labels.One(), Stored.Narrow, 0);
}

// Kernels.

/// <summary>What a back end puts around what a body does for one row.</summary>
public enum KernelForm
{
    /// <summary>Each row stores something in its own place, and does nothing else.</summary>
    Each,

    /// <summary>Each row may stop early or go over others. If it does not store anything, there is a zero.</summary>
    Stage,

    /// <summary>Each row stores something in its own place. The last column gets -1 for those that are left out.</summary>
    Some,

    /// <summary>Rows change something in columns that are there already, and only there.</summary>
    Change,

    /// <summary>The same where several rows may change one place.</summary>
    SharedChange,

    /// <summary>Rows make any number of others, or change something, and give the values that they make. On the CPU one kernel does that at once.</summary>
    Stream,

    /// <summary>The same in two kernels: how many each row makes, and then the rows. One command may have both.</summary>
    Counting, Storing, CountingAndStoring,

    /// <summary>All parts of the rules of a repeat, for rows that come while it runs.</summary>
    AtOnce,

    /// <summary>Each row makes one or none.</summary>
    Compact,

    /// <summary>Each row writes bytes, or stores the pieces that they are made of.</summary>
    Bytes, Pieces,

    /// <summary>Rows are made findable by the words that the body gives.</summary>
    Chain,

    /// <summary>The numbers of rows that something is true of, for each part of the body.</summary>
    Count,

    /// <summary>Goes along rows with what is carried to each, and makes the results of the general form, or only finds what is carried on.</summary>
    Along, Measure,

    /// <summary>The three kernels of a fold.</summary>
    Fold,

    /// <summary>One of the kernels of a repeat whose facts spread, and one that says what a link does to a value. See <see cref="SpreadDividing"/>.</summary>
    Spread, Link,

    /// <summary>Goes along each chain of rows once, from its start on or from its ends on, where what a row gets depends on others.</summary>
    Climb, Ascend, Rise,

    /// <summary>The kernel by which facts spread, in rounds: there are too many for an entry of a queue to say which it is of.</summary>
    SpreadInRounds,

    /// <summary>Counts, for a repeat whose facts spread, what its parts give; and marks the rows that it starts from.</summary>
    SpreadCount, SpreadFirst,

    /// <summary>Rows change columns that are there, or leave themselves out, where they are: the CPU's forms of <see cref="Some"/> and the changes.</summary>
    SomeInPlace, Update,

    /// <summary>Rows write which class of them they are, for a table that is for classes.</summary>
    Classify,

    /// <summary>Rows make any number of others that are all put together into one, on a processor: a total of all, or the smallest or largest. It stays at hand until the last.</summary>
    Total,

    /// <summary>The same where all that one row makes is put together into one, whose key only the row says.</summary>
    RowTotal,

    /// <summary>Rows store more pieces of what they write, in columns that the kernel with the first of them has made.</summary>
    MorePieces,
}

/// <summary>One thing that a body does for its row.</summary>
public enum Task
{
    /// <summary>The variables of a relation, which is the node, are those of the row at hand.</summary>
    Bind,

    /// <summary>Does the step that is the node: tests what it tests, and gives its variables what they mean. The row may be left out.</summary>
    Run,

    /// <summary>Only gives the variables of the step what they mean, for rows that meet it.</summary>
    Define,

    /// <summary>Goes over the rows that the step gives the row at hand, and does with each what follows.</summary>
    GoOver,

    /// <summary>
    /// The row at hand is one of those that the step gives another one, which a command Expand has put next to each other. The number is the place
    /// of that command. The other one is at hand from then on. Enter does with it what is done with rows that are gone over, and At only gives
    /// variables what they mean.
    /// </summary>
    Enter, At,

    /// <summary>Stores where the rows begin that the step gives the row at hand, and how many there are, in the columns that the command makes.</summary>
    StoreRange,

    /// <summary>Gives the columns of the fact that the node emits.</summary>
    GiveFact,

    /// <summary>Does what the solution that is the node does for a row, with what is carried to it.</summary>
    Carry,

    /// <summary>Does what the command with a number does for the solution that is the node, on a graphics card. See <see cref="FoldDividing"/>.</summary>
    Fold,

    /// <summary>Does what the command with a number does for a repeat, for the read that is the node or for all of it.</summary>
    Spread, Unite,

    /// <summary>Does what the command with a number does for the tree that is the node. See <see cref="Climbing"/>.</summary>
    Solve,

    /// <summary>The variables are those of what is new in a round: the row of a scan, or the one that a new fact is about. The node is the scan, or what reads the fact.</summary>
    BindNew,

    /// <summary>The member that the node, a step, gives is the new one that its rule has begun with.</summary>
    DefineMember,

    /// <summary>Leaves out what the node, an output, emits if there is such a fact already.</summary>
    RequireNew,

    /// <summary>Gives the words of the fact that the node emits. Its columns are handed to the body.</summary>
    GiveWordsOfFact,

    /// <summary>For the nested fact that the node emits: how deep a candidate is, from its columns, and whether a depth is more than the fact states. These are handed to the body.</summary>
    GiveDepth, GiveIsTooDeep,

    /// <summary>Whether a depth is a row count, what comes after a row count for each row, and the place of the row that a column refers to, from all places. These are handed to the body in that order.</summary>
    GiveIsAtDepth, GiveNextPlace, GiveFinalPlace, GiveIsLeft,

    /// <summary>In kernels that make all of a repeat: says for which rows the next part is that the node, a step or a read, gives the row at hand, and puts in the fact that the node emits.</summary>
    HandOn, PutIn,

    /// <summary>Goes over the rows that the node, a step or a read, gives the row at hand one after another, and gives that one and each of them.</summary>
    GiveMembers,

    /// <summary>Gives the fact that the node emits which is about the row at hand, if there is one.</summary>
    GiveInOrder,

    /// <summary>Gives the row that the node, an expression, refers to.</summary>
    GiveReference,

    /// <summary>Says whether the amount that the node is, an expression, is negative. The number is that of the variable of the row that says so, or -1.</summary>
    GiveIsNegative,

    /// <summary>The same as <see cref="GiveKeys"/> without the bucket.</summary>
    GiveWordsOfKeys,

    /// <summary>Gives the variable that the node is, for the relation that has the number. There is one for each that is stored.</summary>
    GiveVariable,

    /// <summary>
    /// Gives what the node says of the row that it names, to the places of that row: a rule its fact, and a group its totals.
    /// </summary>
    GiveToPlace,

    /// <summary>Gives the value of the node, or the words that order it: of a total its value, and of a relation the keys of its order or its groups.</summary>
    GiveValue, GiveWords,

    /// <summary>Gives what is added up for the node, with 64 bits. Any counts what is true, and All what is not.</summary>
    GiveAmount,

    /// <summary>Gives what the places of the node, a group, have before anything is given to them, and what is at the place of a row in the end.</summary>
    GiveStart, GiveTotals,

    /// <summary>Writes the bytes that the node says, or gives the pieces that they are made of.</summary>
    GiveBytes,

    /// <summary>For a fact whose rows are put in an order: whether one is nested deeper than it states. How deep it is, is <see cref="GiveDepth"/>.</summary>
    CountDeep,

    /// <summary>For sets with a limit: whether each is unknown, how many members it keeps, and that with 64 bits.</summary>
    GiveSizes,

    /// <summary>For sets: the row that each is about, where its members begin, and how many there are, or -1 if it is unknown.</summary>
    GiveLists,


    /// <summary>Gives the words of the keys that the node, a step, looks for rows by, and their bucket after them. The number says which rows.</summary>
    GiveKeys,

    /// <summary>
    /// Gives what one side of the node, a join, says: the words of its keys and one column of an output. The number is four times that of the
    /// output, and two more for its second column, and one more for the right side.
    /// </summary>
    GiveSide,

    /// <summary>Leaves out what the node, an output, emits if it is in the growing table of its fact.</summary>
    RequireUnknown,
}

/// <summary>What the body of a kernel does.</summary>
/// <param name="Body">The label of the body: the command that it is for, and the parameter that has the kernel.</param>
/// <param name="Place">When it does it. What is less comes first. For a step that is the number of the node.</param>
/// <param name="Number">
/// Which of several things of the node it is for, or what <see cref="Task"/> says. If it is negative, the row at hand is one of the second side of the
/// join that the node is, and those of the first are looked for. What it says otherwise is then -1 less it.
/// </param>
[Fact(Combine.Any)] public readonly partial record struct Doing(Ref<Partition> In, Label Body, int Place, Task Do, Ref<Node> Node, int Number);

// Between rules and C#, for as long as there is some of both.

/// <summary>A column that is needed for a value of a type.</summary>
/// <param name="Leaf">Its place among them.</param>
[Table] public readonly partial record struct TypeColumn(Ref<Typed> Type, int Leaf, Stored As);

/// <summary>The same for a column of a table.</summary>
[Table] public readonly partial record struct TableColumn(Ref<Declared> Table, int Column, int Leaf, Stored As);

/// <summary>Rows that a step looks for. The same relation can be in several rules, if they were made from one.</summary>
/// <param name="Rows">The same number for all that look for rows of one relation of a plan by the same keys.</param>
[Table] public readonly partial record struct SideOfStep(Ref<Node> User, int Number, int Rows);

/// <summary>All numbers there are, for what is no part of a partition. There is one row, with the number 0.</summary>
[Table] public readonly partial record struct Digits(int Number, Range<Slot> Slots);

/// <summary>What a rule has made of its fact, before that is combined.</summary>
/// <param name="At">The command that did. In a round there is one for each time that the rule runs.</param>
/// <param name="First">The label of its columns, but for the part. That is <see cref="Labels.PartOf"/> the column and the leaf.</param>
/// <param name="IsClaimed">Whether the table of the fact took the rows as they were made, so that they are not in these columns.</param>
[Fact(Combine.Any)] public readonly partial record struct MadeFacts(Ref<Partition> In, Time At, Ref<Node> Output, Label Rows, Label First, bool IsClaimed);
