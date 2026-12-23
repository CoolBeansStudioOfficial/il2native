using Canopy.Compiler.Plan;
using Canopy.Compiler.Rules;

namespace Canopy.Compiler.Division;

/// <summary>One line of a kernel, before it is text in a back end's language.</summary>
/// <param name="Depth">How many blocks it is in.</param>
/// <param name="Result">What the value that it computes is called, if it computes one.</param>
/// <param name="Operands">What it uses, by what each is called.</param>
/// <param name="Kind">What kind of value it computes or stores.</param>
/// <param name="From">What kind its first operand is.</param>
/// <param name="A">A number that says more, such as a column. What it is depends on the operation.</param>
sealed record CodeLine(Act Do, int Depth, string Result, IReadOnlyList<Leaf> Operands, Primitive Kind = default, Primitive From = default, int A = 0, int B = 0)
{
    /// <summary>A line that is text already.</summary>
    public static CodeLine Of(int depth, string text) => new(text.Length == 0 ? Act.Blank : Act.Text, depth, "", text.Length == 0 ? [] : (Leaf[])[text]);

    /// <summary>Lines that are text already, by how far they are from the margin.</summary>
    public static IEnumerable<CodeLine> Of(string text) => text.Replace("\r", "").Split('\n').Select(line => Of((line.Length - line.TrimStart(' ').Length) / 4, line.TrimStart(' ')));
}
