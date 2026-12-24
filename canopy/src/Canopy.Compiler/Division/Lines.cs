using Canopy.Compiler.Plan;
using Canopy.Compiler.Rules;

namespace Canopy.Compiler.Division;

/// <summary>What an operand is called.</summary>
/// <param name="By">Whether the text says it, or the number does.</param>
readonly record struct Spelled(string Text, Primitive Kind, OperandForm By = OperandForm.Text, long Number = 0)
{
    /// <summary>Something whose kind does not matter.</summary>
    public static implicit operator Spelled(string text) => new(text, default);
}

/// <summary>The lines of a body, and what whoever puts them into a kernel needs to know of them.</summary>
/// <param name="Vectors">The same for several rows at a time, or null if that cannot be.</param>
/// <param name="Given">What the body gives.</param>
/// <param name="Functions">The numbers of the functions that it calls.</param>
sealed record Lines(
    IReadOnlyList<CodeLine> Code, IReadOnlyList<CodeLine>? Vectors, IReadOnlyList<Spelled> Given, IReadOnlyList<int> Functions)
{
    public static readonly Lines None = new([], null, [], []);
}
