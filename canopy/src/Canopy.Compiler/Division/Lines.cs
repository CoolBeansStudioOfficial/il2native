using Canopy.Compiler.Plan;
using Canopy.Compiler.Rules;

namespace Canopy.Compiler.Division;

/// <summary>What an operand is called.</summary>
readonly record struct Spelled(string Text, Primitive Kind)
{
    /// <summary>Something whose kind does not matter.</summary>
    public static implicit operator Spelled(string text) => new(text, default);
}

/// <summary>The lines of a body, and what whoever puts them into a kernel needs to know of them.</summary>
/// <param name="Vectors">The same for several rows at a time, or null if that cannot be.</param>
/// <param name="Given">What the body gives.</param>
/// <param name="Reads">The columns read.</param>
/// <param name="Names">The columns that it calls by their names.</param>
/// <param name="Sizes">Those of them whose size it needs.</param>
/// <param name="Counts">The row counts it looks at.</param>
/// <param name="Functions">The numbers of the functions that it calls.</param>
/// <param name="Sets">The growing tables in which it looks for something.</param>
sealed record Lines(
    IReadOnlyList<CodeLine> Code, IReadOnlyList<CodeLine>? Vectors, IReadOnlyList<Spelled> Given, SortedSet<int> Reads, SortedSet<int> Names, SortedSet<int> Sizes, SortedSet<int> Counts,
    IReadOnlyList<int> Functions, SortedSet<int> Sets)
{
    public static readonly Lines None = new([], null, [], [], [], [], [], [], []);
}
