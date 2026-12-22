namespace Canopy;

/// <summary>Marks a record struct as a table. Each of its properties is a column.</summary>
[AttributeUsage(AttributeTargets.Struct)]
public sealed class TableAttribute : Attribute;

/// <summary>What happens when rules produce one key more than once.</summary>
public enum Combine
{
    /// <summary>True if any is true. Without a <c>bool</c> as its last column, the fact's presence is its value.</summary>
    Any,

    /// <summary>True if all are true. A key that no rule produced reads as true.</summary>
    All,

    /// <summary>The smallest.</summary>
    Min,

    /// <summary>The largest.</summary>
    Max,

    /// <summary>All members of a set. More than <see cref="FactAttribute.Limit"/> of them become "unknown".</summary>
    Union,

    /// <summary>The total, wrapping as .NET's arithmetic does. Not allowed inside a repeat.</summary>
    Sum,

    /// <summary>One distinct value. Two different values are a defect in the rules.</summary>
    Only,
}

/// <summary>
/// Marks a record struct as a fact: a row of a table that rules produce. Its last column is its value and the others
/// are its key, except that a fact combined by <see cref="Combine.Any"/> has a value only if that column is a
/// <c>bool</c>.
/// </summary>
[AttributeUsage(AttributeTargets.Struct)]
public sealed class FactAttribute(Combine combine) : Attribute
{
    public Combine Combine { get; } = combine;

    /// <summary>For <see cref="Combine.Union"/>: the most members a set may have before it becomes "unknown".</summary>
    public int Limit { get; init; }

    /// <summary>
    /// Lets rows refer to this fact's rows while its repeat still makes them, as in a type whose arguments are such types.
    /// This is how deep they may refer to each other. A row that refers to none has nesting 0. Rules read it as
    /// <c>row.Nesting</c> and must not make a row that is nested deeper, which is a defect.
    /// </summary>
    public int Nesting { get; init; }
}

/// <summary>Marks a static method as a rule: a function from tables to facts, or to bytes.</summary>
[AttributeUsage(AttributeTargets.Method)]
public sealed class RuleAttribute : Attribute;

/// <summary>Marks a static class whose rules are applied until they produce nothing new.</summary>
[AttributeUsage(AttributeTargets.Class)]
public sealed class RepeatAttribute : Attribute
{
    /// <summary>What bounds the number of rounds, such as "call depth".</summary>
    public required string BoundedBy { get; init; }
}

/// <summary>
/// Marks a static class as a stage. It holds its own rules, those of the repeats nested in it, and those of the
/// classes named by <see cref="Rules"/>.
/// </summary>
[AttributeUsage(AttributeTargets.Class)]
public sealed class StageAttribute : Attribute
{
    /// <summary>The tables the stage is given. It may also read the facts it produces.</summary>
    public required Type[] Reads { get; init; }

    /// <summary>Classes of rules, and repeats, that are declared elsewhere.</summary>
    public Type[] Rules { get; init; } = [];
}

/// <summary>Marks a static partial class as a pipeline: the unit Canopy compiles and runs.</summary>
[AttributeUsage(AttributeTargets.Class)]
public sealed class PipelineAttribute : Attribute
{
    /// <summary>The tables the host supplies. <c>typeof(byte)</c> stands for bytes.</summary>
    public required Type[] Inputs { get; init; }

    /// <summary>The stages, in order.</summary>
    public required Type[] Stages { get; init; }

    /// <summary>The facts the host receives. The bytes written by a rule are always an output.</summary>
    public Type[] Outputs { get; init; } = [];
}
