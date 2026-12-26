using System.Globalization;
using Canopy.Compiler.Plan;
using Canopy.Compiler.Rules;

namespace Canopy.Compiler.Division;

/// <summary>Puts the names that values have into the lines that the rules found for all bodies. What a line is, the rules say: see <see cref="LineCode"/>.</summary>
sealed class Spelling(Bodies bodies, BodyLowering.Output output, IReadOnlyList<KernelWriter> writers)
{
    readonly KernelLine[] lines = [.. output.KernelLine];
    readonly Quantity[] quantities = [.. output.Quantity];
    readonly Deed[] steps = [.. output.Deed];
    readonly LineOperand[] operands = [.. output.LineOperand];
    readonly LineCode[] codes = new LineCode[output.KernelLine.Count];

    /// <summary>What each line's value is called.</summary>
    readonly string[] names = new string[output.KernelLine.Count];

    /// <summary>Where the operands of each line begin.</summary>
    readonly int[] starts = new int[output.KernelLine.Count + 1];

    public void All()
    {
        foreach (var code in output.LineCode) codes[code.Line.Index] = code;
        foreach (var operand in operands) starts[operand.Line.Index + 1]++;
        for (var i = 1; i < starts.Length; i++) starts[i] += starts[i - 1];
        BodyLine[] all = [.. output.BodyLine];
        foreach (var line in all) names[line.Line.Index] = writers[line.Body.Index].Prefix + line.Place.ToString(CultureInfo.InvariantCulture);
        var at = 0;
        for (var i = 0; i < writers.Count; i++)
        {
            var begin = at;
            while (at < all.Length && all[at].Body.Index == i && !all[at].IsVectors) at++;
            var middle = at;
            while (at < all.Length && all[at].Body.Index == i) at++;
            writers[i].Lines = Of(all.AsSpan(begin..middle), all.AsSpan(middle..at));
        }
    }

    Lines Of(ReadOnlySpan<BodyLine> code, ReadOnlySpan<BodyLine> vectors)
    {
        var (given, called) = (new List<Spelled>(), new List<int>());
        var all = Spell(code, given, called);
        return new(all, vectors.Length == 0 ? null : Spell(vectors, [], []), given, [.. called.Distinct()]);
    }

    List<CodeLine> Spell(ReadOnlySpan<BodyLine> body, List<Spelled> given, List<int> called)
    {
        var (result, depth) = (new List<CodeLine>(body.Length), 0);
        foreach (var placed in body)
        {
            var index = placed.Line.Index;
            var (line, code) = (lines[index], codes[index]);
            var taken = OperandsOf(index);
            if (code.IsGiven)
            {
                given.Add(taken[0]);
                continue;
            }

            depth += code.Before;

            // All pieces of a line have the name of the first.
            result.Add(new(line.Do, depth, code.IsNamed ? names[index - line.Piece] : "", taken, code.Kind, code.From, code.A, code.B));
            if (code.Calls == 1) called.Add(code.A);
            depth += code.After;
        }

        return result;
    }

    // Operands.

    Spelled[] OperandsOf(int index)
    {
        var from = starts[index];
        var count = 0;
        for (var i = from; i < starts[index + 1]; i++) count = Math.Max(count, operands[i].Place + 1);
        var result = new Spelled[count];
        for (var i = from; i < starts[index + 1]; i++) result[operands[i].Place] = Said(operands[i]);
        return result;
    }

    /// <summary>A number of the plan. One with a fraction is given as its bits.</summary>
    static long NumberOf(string text) =>
        text == "true" ? 1 : text == "false" ? 0
        : text[0] == '-' ? long.Parse(text, CultureInfo.InvariantCulture) : unchecked((long)ulong.Parse(text, CultureInfo.InvariantCulture));

    Spelled Said(LineOperand operand)
    {
        string TextOfStep() => bodies.TextOf(quantities[steps[operand.Step is { } step ? step.Index : -1].Of.Index].Said);
        var name = operand.Name is { } by ? names[by.Index] : "";
        return operand.By switch
        {
            OperandForm.Said => new(TextOfStep(), operand.Kind),
            OperandForm.Written => new("", operand.Kind, OperandForm.Number, NumberOf(TextOfStep())),
            OperandForm.Number or OperandForm.Row or OperandForm.Rows or OperandForm.Member or OperandForm.Walked => new("", operand.Kind, operand.By, operand.Number),
            _ => new(name, operand.Kind, operand.By, operand.Number),
        };
    }
}
