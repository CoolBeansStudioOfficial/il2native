using Canopy.Compiler.Plan;
using Canopy.Compiler.Rules;

namespace Canopy.Compiler.Division;

/// <summary>
/// A kernel for a graphics card, as it is put together: frames, which are texts in the device's language with holes in them, and between
/// them what writers wrote.
/// </summary>
/// <param name="adapt">What a frame becomes for this kernel, or null if it stays as it is.</param>
sealed class CardText(Func<string, string>? adapt = null)
{
    readonly List<CodeLine> lines = [];

    public IReadOnlyList<CodeLine> Lines => lines;

    /// <summary>
    /// Adds a frame. A hole is a letter and a digit between two paragraph signs. The digit says which number belongs there, and the letter
    /// what is written for it: where that column begins (p), its size (s), the count that it is of rows (r), or the number itself (n).
    /// </summary>
    public CardText Fill(string frame, params int[] numbers)
    {
        var parts = (adapt is null ? frame : adapt(frame)).Replace("\r", "").Split('§');
        for (var i = 0; i < parts.Length; i++)
        {
            if (i % 2 == 0)
            {
                if (parts[i].Length > 0) lines.Add(new(Act.Put, 0, "", [parts[i]]));
                continue;
            }

            lines.Add(new(parts[i][0] switch { 'p' => Act.PutPlace, 's' => Act.PutSize, 'r' => Act.PutRows, 'n' => Act.PutNumber, _ => throw new NotSupportedException(parts[i]) }, 0, "", [], A: numbers[parts[i][1] - '0']));
        }

        return this;
    }

    public CardText Do(Act act, int a = 0, int b = 0, Primitive kind = default, int depth = 0, params Spelled[] operands)
    {
        lines.Add(new(act, depth, "", operands, kind, default, a, b));
        return this;
    }

    /// <summary>Adds what was written elsewhere, inside so many blocks.</summary>
    public CardText Add(IEnumerable<CodeLine> others, int depth = 0)
    {
        lines.AddRange(others.Select(l => l with { Depth = l.Depth + depth }));
        return this;
    }

    public CardText Add(CardText other) => Add(other.Lines);
}
