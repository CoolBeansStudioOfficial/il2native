using Canopy.Compiler.Division;
using Canopy.Compiler.Plan;

namespace Canopy.Compiler.Rules;

// The division of a plan, as rules: from the relations of its rules to commands, and to what their kernels do.
//
// Every kind of relation has rules of its own. They say
//   - which variables its input must have (IsAsked, from the output of a rule down to what it goes over),
//   - where its rows are (Frame, and KeptAt for each variable that is needed after it),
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
[Table] public readonly partial record struct Partition(Target Target, bool IsMerged, bool IsSolved);

/// <summary>A step of the plan that is a rule, and is divided by rules and not by C#.</summary>
/// <param name="Step">Its number among the steps of the plan, as <see cref="Time.Step"/> has it.</param>
[Table] public readonly partial record struct DividedRule(Ref<Partition> In, int Step, Ref<Owner> Rule);

// What is asked for.

/// <summary>A variable that an expression, or anything else in a rule, uses.</summary>
[Fact(Combine.Any)] public readonly partial record struct UsesVariable(Ref<Node> Node, Ref<Node> Variable);

/// <summary>That something after a relation uses a variable of its rows. The relation itself may not have it.</summary>
[Fact(Combine.Any)] public readonly partial record struct IsAsked(Ref<Node> Rows, Ref<Node> Variable);

// Where rows are.

/// <summary>Where the rows of a relation are once they are stored, or once something can go over them without that.</summary>
/// <param name="Rows">How many there are.</param>
[Fact(Combine.Only)] public readonly partial record struct Frame(Ref<Partition> In, Ref<Node> Relation, Label Rows);

/// <summary>How a variable of some rows is kept.</summary>
public enum Located
{
    /// <summary>It is the number of the row.</summary>
    Row,

    /// <summary>Each of its stored parts has a column. The label is that of the first, and the others have the next parts.</summary>
    Columns,

    /// <summary>The same for a bool whose column counts what makes it false.</summary>
    Inverted,
}

/// <summary>Where a variable of the rows of a relation is.</summary>
[Fact(Combine.Any)] public readonly partial record struct KeptAt(Ref<Partition> In, Ref<Node> Relation, Ref<Node> Variable, Located As, Label First);

/// <summary>That what goes by one name is what another one names. Such are the columns of a table, which some command makes under its own name.</summary>
[Fact(Combine.Any)] public readonly partial record struct AlsoCalled(Ref<Partition> In, Label Name, Label Is);

// Commands.

/// <summary>A command, without its arguments. A loop is one too, and those that are in it have its time but for <see cref="Time.Inside"/>.</summary>
/// <param name="Rule">The rule whose cost it is part of.</param>
[Fact(Combine.Any)] public readonly partial record struct Command(Ref<Partition> In, Time At, CommandKind Do, Ref<Name>? Rule);

/// <summary>How a column is stored.</summary>
public enum Stored { Narrow, Wide, Small, Text }

/// <summary>What is given to a parameter of a command.</summary>
public enum Giving
{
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

    /// <summary>What is said to whoever wrote the rules if something is wrong: that there are two values for a key of the table, that references between its rows form a loop, or that a row is nested too deep.</summary>
    TwoValues, FormsLoop, TooDeep,
}

/// <summary>What a command is given, for a parameter that is no list or for one item of a list.</summary>
/// <param name="Item">Which list or record it is in or begins, if there are several.</param>
/// <param name="Field">Which field of a record it is or is in, from 1 on. 0 for what is not in a record.</param>
/// <param name="Place">For what is in a list: its place, above 0. Places need not follow each other.</param>
/// <param name="Table">For what is said if something is wrong.</param>
[Fact(Combine.Any)] public readonly partial record struct Argument(
    Ref<Partition> In, Time At, Parameter As, int Item, int Field, int Place, Giving Is, Label Label, Stored Stored, int Number, Ref<Declared>? Table);

// Kernels.

/// <summary>What a back end puts around what a body does for one row.</summary>
public enum KernelForm
{
    /// <summary>Each row stores something in its own place, and does nothing else.</summary>
    Each,

    /// <summary>Each row may stop early or go over others. If it does not store anything, there is a zero.</summary>
    Stage,

    /// <summary>Rows change something in columns that are there already, and only there.</summary>
    Change,

    /// <summary>The same where several rows may change one place.</summary>
    SharedChange,

    /// <summary>Rows make any number of others, or change something, and give the values that they make. On the CPU one kernel does that at once.</summary>
    Stream,

    /// <summary>The same in two kernels: how many each row makes, and then the rows.</summary>
    Counting, Storing,

    /// <summary>Each row makes one or none.</summary>
    Compact,

    /// <summary>Rows are made findable by the words that the body gives.</summary>
    Chain,

    /// <summary>The numbers of rows that something is true of, for each part of the body.</summary>
    Count,
}

/// <summary>One thing that a body does for its row, of those that <see cref="Doing"/> has in their order.</summary>
public enum Task
{
    /// <summary>The variables of a relation's rows are those of the row that is at hand. If there is a label, that is the column that has its number.</summary>
    Bind,

    /// <summary>A variable gets the value of the node, which is computed where it is needed.</summary>
    Define,

    /// <summary>A variable gets what is inside of an optional, for rows that certainly have it.</summary>
    DefineInside,

    /// <summary>The row goes on only if the node holds, or if the optional that it is has a value.</summary>
    Require, RequireInside,

    /// <summary>Goes over the rows of the range that the node is.</summary>
    Over,

    /// <summary>The columns from the label on get the value of the node.</summary>
    Store,

    /// <summary>The same for the words that order it. The number is 1 if the largest comes first.</summary>
    StoreWords,
}

/// <summary>What the body of a kernel does.</summary>
/// <param name="Body">The label of the body: the command it is for, and the parameter that has the kernel.</param>
/// <param name="Place">When it does it. What is less comes first.</param>
[Fact(Combine.Any)] public readonly partial record struct Doing(Ref<Partition> In, Label Body, int Place, Task Do, Ref<Node>? Node, Ref<Node>? Variable, Label Label, int Number);
