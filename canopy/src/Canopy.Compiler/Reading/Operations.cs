using Canopy.Compiler.Plan;
using Canopy.Compiler.Rules;

namespace Canopy.Compiler.Reading;

// What the C# compiler understood of rules and row functions, as tables. OperationWalker.cs fills them, and nothing is decided there.

/// <summary>What an operation is.</summary>
public enum Form
{
    /// <summary>A whole rule or row function. <see cref="Operation.A"/> is what a rule returns, and a row function has a list of statements.</summary>
    Method,

    /// <summary>What a rule or a row function is given.</summary>
    Parameter,

    /// <summary>An exclamation mark that calls a value present.</summary>
    Forced,

    // Values.

    /// <summary>A value that the C# compiler knows. Its parts are not there.</summary>
    Constant,

    /// <summary>No value, as one of a type.</summary>
    Null,

    Default,

    /// <summary>A as another type.</summary>
    Convert,

    /// <summary>A variable.</summary>
    Use,

    Property, Field,

    /// <summary>A call, whose first arguments are A to D. All of them are its list.</summary>
    Call,

    /// <summary>A new value of a type. The arguments are its list.</summary>
    Create,

    Unary, Binary,

    /// <summary>Whether A matches the pattern B.</summary>
    Test,

    /// <summary>A switch expression over A. Its list are arms.</summary>
    Switch,

    /// <summary>C where the case A holds.</summary>
    Arm,

    /// <summary>Whether the pattern A matches and B holds, if there is one.</summary>
    Case,

    /// <summary>What a switch does where nothing else holds.</summary>
    Otherwise,

    Anonymous, Tuple,

    /// <summary>A as a part with a name.</summary>
    Part,

    /// <summary>B where A holds, and otherwise C.</summary>
    Conditional,

    /// <summary>A, or B where there is none.</summary>
    Coalesce,

    /// <summary>B, which asks something of A if there is an A. There <see cref="Accessed"/> stands for A, and says in <see cref="Operation.On"/> whose.</summary>
    Access, Accessed,

    /// <summary>A with other values for the parts in its list.</summary>
    With,

    /// <summary>A lambda that computes A, or that is more than an expression.</summary>
    Lambda,

    /// <summary>Something else where a lambda belongs.</summary>
    NotLambda,

    // Values that rules do not have.
    Assignment, Throw, Query, Nothing, Other, Invalid,

    // Patterns.
    Any, Not, Both, Equal, Compared, Declared,

    /// <summary>A pattern that asks for parts, which are its list.</summary>
    Parts,

    /// <summary>What a pattern asks of one part.</summary>
    Item,

    OtherPattern,

    // Statements.
    Block, Declare, Return,

    /// <summary>What an assignment gives its value to. It has a variable only if it is one.</summary>
    Goal,

    /// <summary>Gives the goal A the value B, itself or with an operator.</summary>
    Set, SetWith,

    /// <summary>Counts the goal A up or down.</summary>
    Count,

    If,

    /// <summary>A switch over A. Its list are sections, the one without a condition last.</summary>
    Choose,

    /// <summary>The statements in its list, where one of the clauses that end with A holds.</summary>
    Section,

    /// <summary>Whether the case A holds or one of the clauses before does.</summary>
    Clause,

    /// <summary>A loop with a variable that begins with A, while B, with C after each time. D is what it does.</summary>
    Loop,

    Break, Continue, Empty, OtherLoop, ThrowStatement, Useless, OtherStatement,
}

/// <summary>Which of Canopy's types something has.</summary>
public enum Shape { Other, Ref, Range, Set, Table, Query, Ordered, InOrder, Grouping, Write, Facts, Bytes, Nullable }

/// <summary>What Canopy and .NET give rules: the name of the type and that of the member.</summary>
public enum Member
{
    None,

    /// <summary>What is generated for references to rows.</summary>
    ColumnOfRow, NestingOfRow, FactOfRow, ByteOfRow,

    /// <summary>A column of a row, or a part of a struct.</summary>
    Column,

    NullableHasValue, NullableValue,
    RangeCount, RangeRows, RangeAt, RangeContains, RangeIndexOf, RangePart, RangeSolveSequence,
    SetContains, SetIsUnknown,
    TableRows, TableSolveSequence, TableSolveUp, TableSolveDown, TableFollow, TableCollapse,
    QueryWhere, QuerySelect, QuerySelectMany, QueryJoin, QueryGroupBy, QueryOrderBy, QueryOrderByDescending,
    OrderedThenBy, OrderedThenByDescending, OrderedSelect, OrderedNumber, OrderedRunningTotal, OrderedWriteBytes,
    InOrderNumber, InOrderRunningTotal, InOrderWriteBytes,
    GroupingKey, GroupingCount, GroupingSum, GroupingMin, GroupingMax, GroupingAny, GroupingAll,
    WriteNothing, WriteSize, WriteByte, WriteUInt16, WriteUInt32, WriteUInt64, WriteUnsigned, WriteSigned, WriteText, WriteBytes,
    ArithmeticDivide, ArithmeticRemainder, ArithmeticAddSaturating, ArithmeticSubtractSaturating,
    MathMin, MathMax,
    BitOperationsPopCount, BitOperationsLeadingZeroCount, BitOperationsTrailingZeroCount, BitOperationsRotateLeft, BitOperationsRotateRight,
}

public enum BodyKind { Rule, Function, Description }

/// <summary>Names that rules give parts themselves.</summary>
[Table] public readonly partial record struct Words(Ref<Name> Row, Ref<Name> Position, Ref<Name> Before, Ref<Name> After, Ref<Name> Group, Ref<Name> End, Ref<Name> Steps);

/// <summary>A rule or a row function that this project has the source of.</summary>
/// <param name="Name">Its name in a plan.</param>
/// <param name="Short">What a message calls it.</param>
/// <param name="Returns">What a rule returns.</param>
/// <param name="Result">What a row function returns, if that is a value.</param>
/// <param name="Fact">What a rule makes, if that is a fact.</param>
/// <param name="IsPlain">Whether it is an ordinary static method. A rule may not be in a type with type parameters either.</param>
/// <param name="HasResult">Whether it returns anything.</param>
/// <param name="IsUnknown">Whether the C# compiler does not know what it returns.</param>
[Table] public readonly partial record struct Body(
    BodyKind Kind, Ref<Name> Name, Ref<Name> Short, Shape Returns, Ref<Typed>? Result, Ref<Rules.Declared>? Fact, bool IsPlain, bool HasResult, bool IsUnknown, Ref<Operation> Root,
    Ref<Typed> Bool, Ref<Typed> Int32, Ref<Typed> Int64, Ref<Words> Words);

/// <summary>A variable of C#: a parameter, a local or what a pattern or a lambda declares.</summary>
/// <param name="By">What declares it. A variable from elsewhere has nothing.</param>
/// <param name="Place">Which of the parameters.</param>
/// <param name="Table">What a table that a rule is given has rows of.</param>
/// <param name="IsRef">Whether it is a reference to a row.</param>
[Table] public readonly partial record struct Variable(Ref<Name> Name, Ref<Operation>? By, int Place, Ref<Typed>? Type, Ref<Rules.Declared>? Table, bool IsRef);

/// <summary>A type, method, property or field that an operation names.</summary>
/// <param name="In">The type it is in.</param>
/// <param name="Shown">What a message calls it in full, or for a row function of a library its name in a plan.</param>
/// <param name="Table">The table that it is a column of, that it is a fact of or that it is.</param>
/// <param name="Field">The column or the part of a struct.</param>
/// <param name="Body">For a row function with a source.</param>
/// <param name="Result">What a row function returns.</param>
/// <param name="Of">Which of Canopy's types it is in.</param>
/// <param name="IsStatic">Whether it needs no instance. For a type: whether it is a struct.</param>
/// <param name="IsGiven">Whether it is a row function of a library that carries its plan.</param>
/// <param name="IsOrdinary">Whether it is an ordinary method, and neither it nor its type has type parameters.</param>
[Table] public readonly partial record struct Referent(
    Member Member, Shape Of, Ref<Name> Name, Ref<Name> In, Ref<Name> Shown, Ref<Rules.Declared>? Table, Ref<Field>? Field, Ref<Body>? Body, Ref<Typed>? Result, bool IsStatic, bool IsRule, bool IsGiven, bool IsOrdinary);

/// <summary>A column of ranges of the rows of a table.</summary>
/// <param name="Rows">What a message calls the table, and <paramref name="Short"/> the one that has the column.</param>
[Table] public readonly partial record struct RangeColumn(Ref<Rules.Declared> Of, Ref<Rules.Declared> Owner, Ref<Field> Column, Ref<Name> Rows, Ref<Name> Short);

/// <summary>A number of a part, of which there are few. <paramref name="Is"/> always holds.</summary>
[Table] public readonly partial record struct Slot(bool Is, int Number);

/// <summary>Something that a rule or a row function does, as the C# compiler understands it.</summary>
/// <param name="Enter">When a walk through all of them comes to it, and <paramref name="Leave"/> when it has seen all of its parts.</param>
/// <param name="Type">Its type, if a plan has that.</param>
/// <param name="As">For an argument: the type of the parameter.</param>
/// <param name="Text">A constant, the name of a part, or for <see cref="Form.Other"/> what C# calls it.</param>
/// <param name="Number">A constant, or the operator.</param>
/// <param name="First">The first of its list, and <paramref name="Last"/> the last.</param>
/// <param name="Next">The next in the list that it is in, and <paramref name="Before"/> the one before.</param>
/// <param name="Place">Its place there.</param>
/// <param name="Block">For a statement: what has the list of all statements that it is one of, whichever braces are around some.</param>
/// <param name="IsRows">Whether it is where a query goes on from.</param>
/// <param name="IsExpanded">Whether it is what a second <c>from</c> goes through.</param>
/// <param name="IsPresent">Whether the C# compiler has shown that there is a value.</param>
/// <param name="IsRow">Whether it is a row itself and not a reference to one.</param>
/// <param name="HasMethod">Whether a type defines what it does.</param>
/// <param name="HasMore">Whether a new value has an initializer, a pattern matches no value too, or a break ends a loop.</param>
[Table] public readonly partial record struct Operation(
    Ref<Body> In, Form Form, int Enter, int Leave, Ref<Typed>? Type, Ref<Typed>? As, Shape Shape, Ref<Name>? Text, long Number, Ref<Referent>? Target, Ref<Variable>? Variable,
    Ref<Operation>? Parent, Ref<Operation>? On, Ref<Operation>? A, Ref<Operation>? B, Ref<Operation>? C, Ref<Operation>? D, Ref<Operation>? First, Ref<Operation>? Last,
    Ref<Operation>? Next, Ref<Operation>? Before, int Place, Ref<Operation>? Block, bool IsRows, bool IsExpanded, bool IsPresent, bool IsRow, bool HasMethod, bool IsLifted, bool IsChecked,
    bool IsIdentity, bool HasMore);
