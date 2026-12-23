namespace Canopy.Compiler.Plan;

/// <summary>
/// A value computed from one row. Every expression has a result for every input, so any of them may be computed
/// before it is known to be needed.
/// </summary>
public abstract record Expr(PlanType Type);

/// <summary>A constant. Numbers and enums are written in decimal, floating-point values as their bits.</summary>
public sealed record Const(PlanType Type, string Value) : Expr(Type);

/// <summary>A variable of a rule or function. Its number is unique there.</summary>
public sealed record Local(PlanType Type, int Id) : Expr(Type);

/// <summary>A column of the row a reference refers to. The only column of the bytes table is named Value.</summary>
public sealed record ColumnOf(PlanType Type, Expr Row, string Table, string Name) : Expr(Type);

/// <summary>
/// The value of the fact whose key is a row. When there is no such fact: false for Any, true for All, zero for Sum,
/// the empty set for Union, and none for the others.
/// </summary>
public sealed record FactOf(PlanType Type, Expr Row, string Fact) : Expr(Type);

/// <summary>
/// How deep a row of a fact is nested: one more than the deepest row it refers to, of all facts that state a nesting.
/// </summary>
public sealed record NestingOf(PlanType Type, Expr Row, string Fact) : Expr(Type);

public sealed record FieldOf(PlanType Type, Expr Value, string Name) : Expr(Type);

/// <summary>A struct from its fields, in order.</summary>
public sealed record Make(PlanType Type, Seq<Expr> Fields) : Expr(Type);

public enum UnaryKind { Not, Negate, Complement, PopCount, LeadingZeros, TrailingZeros }

public sealed record Unary(PlanType Type, UnaryKind Kind, Expr Value) : Expr(Type);

/// <summary>
/// Arithmetic is .NET's, and wraps. A shift uses the low bits of its count, as .NET does. Divide and Remainder are
/// used only where the divisor is neither zero nor -1.
/// </summary>
public enum BinaryKind
{
    Add, Subtract, Multiply, Divide, Remainder,
    And, Or, Xor, ShiftLeft, ShiftRight, ShiftRightUnsigned, RotateLeft, RotateRight,
    Equal, NotEqual, Less, LessOrEqual, Greater, GreaterOrEqual,
    Min, Max, AddSaturating, SubtractSaturating,
}

public sealed record Binary(PlanType Type, BinaryKind Kind, Expr Left, Expr Right) : Expr(Type);

/// <summary>
/// Division with a stated result for a zero divisor. For a divisor of -1 the quotient wraps and the remainder is zero.
/// </summary>
public sealed record SafeDivide(PlanType Type, bool Remainder, Expr Value, Expr Divisor, Expr IfZero) : Expr(Type);

/// <summary>A conversion between numbers and enums, as C# converts them in an unchecked context.</summary>
public sealed record Convert(PlanType Type, Expr Value) : Expr(Type);

/// <summary>Selects one of two values. Both may be computed.</summary>
public sealed record Choose(PlanType Type, Expr Condition, Expr IfTrue, Expr IfFalse) : Expr(Type);

public sealed record Call(PlanType Type, string Function, Seq<Expr> Arguments) : Expr(Type);

public sealed record None(PlanType Type) : Expr(Type);

public sealed record Some(PlanType Type, Expr Value) : Expr(Type);

public sealed record HasValue(PlanType Type, Expr Optional) : Expr(Type);

/// <summary>
/// The value of an optional. The result is used only where there is one. Where there is none it may be anything, and
/// whatever is computed from it is dropped.
/// </summary>
public sealed record ValueOf(PlanType Type, Expr Optional) : Expr(Type);

public sealed record RangeCount(PlanType Type, Expr Range) : Expr(Type);

/// <summary>A row of a range by position, or none.</summary>
public sealed record RangeAt(PlanType Type, Expr Range, Expr Position) : Expr(Type);

public sealed record RangeContains(PlanType Type, Expr Range, Expr Row) : Expr(Type);

/// <summary>The position of a row in a range, or none.</summary>
public sealed record RangeIndex(PlanType Type, Expr Range, Expr Row) : Expr(Type);

/// <summary>The rows of a range from a position on, at most so many. Positions that it does not have are left out.</summary>
public sealed record RangePart(PlanType Type, Expr Range, Expr From, Expr Count) : Expr(Type);

/// <summary>Whether a set contains a member. An unknown set contains every one.</summary>
public sealed record SetContains(PlanType Type, Expr Set, Expr Member) : Expr(Type);

public sealed record SetIsUnknown(PlanType Type, Expr Set) : Expr(Type);

/// <summary>Part of a row function.</summary>
public abstract record Statement;

public sealed record Assign(Local Variable, Expr Value) : Statement;

public sealed record If(Expr Condition, Seq<Statement> Then, Seq<Statement> Else) : Statement;

/// <summary>Runs its body a fixed number of times, with the variable at start, start + step, and so on.</summary>
public sealed record Loop(Local Variable, long Start, long Step, int Count, Seq<Statement> Body) : Statement;

public sealed record Break : Statement;

public sealed record Continue : Statement;

public sealed record Return(Expr Value) : Statement;

/// <summary>A row function. Every path through it returns.</summary>
public sealed record Function(string Name, Seq<Local> Parameters, PlanType Result, Seq<Statement> Body) : RowFunction(Name, Parameters);

/// <summary>What rules may call for a row.</summary>
public abstract record RowFunction(string Name, Seq<Local> Parameters);
