using Canopy.Compiler.Plan;

namespace Canopy.Compiler.Rules;

// What a program declares, in two halves. The first is what C# knows of its types, before any rule has looked at it. The second is what they
// are in a plan: Name, Typed, Field and Declared of Tables.cs, and the numbers of enums. FlatTables fills it once the first has been decided on.
// Expressions refer to the second half alone.

/// <summary>A value that an enum declares.</summary>
/// <param name="Of">The enum.</param>
/// <param name="Number">Its number. One of 64 bits without a sign has the same bits.</param>
[Table] public readonly partial record struct EnumNumber(Ref<Typed> Of, Ref<Name> Name, long Number);

/// <summary>What C# calls a type.</summary>
public enum SymbolForm
{
    /// <summary>One of the numbers, or a bool.</summary>
    Primitive,

    /// <summary>An optional value of another type.</summary>
    Nullable,

    /// <summary>The types of Canopy that are about others.</summary>
    Ref, Range, Set,

    Enum, Struct,

    /// <summary>One that the C# compiler reports itself.</summary>
    Error,

    Other,
}

/// <summary>A type as C# knows it, once for each that is different. Those that a type is about or has members of are there too.</summary>
/// <param name="Name">What it is called in a plan. See Names.Of.</param>
/// <param name="Short">Its own name alone.</param>
/// <param name="Shown">What a message calls it.</param>
/// <param name="Primitive">For a number or a bool, and for an enum that of its numbers.</param>
/// <param name="Of">For an optional value, a Ref, a Range or a Set: the type it is about.</param>
/// <param name="In">The type that it is declared in.</param>
/// <param name="IsAnnotated">Whether it has a question mark that is no type of its own, as after a Ref.</param>
/// <param name="HasSource">Whether it is declared in this project.</param>
/// <param name="HasTable">Whether it is marked with [Table], or is the bytes.</param>
/// <param name="HasFact">Whether it is marked with [Fact].</param>
/// <param name="Combine">What [Fact] says of it, or -1 if that is no number.</param>
/// <param name="Columns">The properties that its positional constructor declares.</param>
[Table] public readonly partial record struct Symbol(
    SymbolForm Form, Ref<Name> Name, Ref<Name> Short, Ref<Name> Shown, Primitive Primitive, Ref<Symbol>? Of, Ref<Symbol>? In, bool IsAnnotated, bool HasSource, bool IsRecord, bool IsReadOnly, bool IsPartial,
    bool IsGeneric, bool IsVisible, bool IsTuple, bool HasTable, bool HasFact, int Combine, int Limit, int Nesting, Range<SymbolColumn> Columns);

/// <summary>A property of a positional record struct.</summary>
[Table] public readonly partial record struct SymbolColumn(Ref<Name> Name, Ref<Symbol> Type);
