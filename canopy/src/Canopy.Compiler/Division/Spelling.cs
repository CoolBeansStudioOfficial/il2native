using System.Globalization;
using System.Text;
using Canopy.Compiler.Plan;
using Canopy.Compiler.Rules;

namespace Canopy.Compiler.Division;

/// <summary>Turns what the rules found for all bodies into lines, with the names that values have in them.</summary>
sealed class Spelling(Bodies bodies, BodyLowering.Output output, IReadOnlyList<KernelWriter> writers)
{
    readonly KernelLine[] lines = [.. output.KernelLine];
    readonly Quantity[] quantities = [.. output.Quantity];
    readonly Deed[] steps = [.. output.Deed];
    readonly Effect[] effects = [.. output.Effect];
    readonly LineOperand[] operands = [.. output.LineOperand];

    /// <summary>What each line's value is called.</summary>
    readonly string[] names = new string[output.KernelLine.Count];

    /// <summary>Where the operands of each line begin.</summary>
    readonly int[] starts = new int[output.KernelLine.Count + 1];

    public void All()
    {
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
        var given = new List<Spelled>();
        var all = Spell(code, isVector: false, given);
        var several = vectors.Length == 0 ? null : Spell(vectors, isVector: true, []);
        if (several is not null && several.Any(l => l.Operands.Any(o => o.Text == Rows))) several.Insert(0, new(Act.VectorRows, 0, "", []));
        return new(all, several, given, [.. all.Where(l => l.Do is Act.Call or Act.WriteCall).Select(l => l.A).Distinct()]);
    }

    /// <summary>What the numbers of the rows themselves are called where there are several.</summary>
    const string Rows = "rows";

    List<CodeLine> Spell(ReadOnlySpan<BodyLine> body, bool isVector, List<Spelled> given)
    {
        var (result, depth) = (new List<CodeLine>(body.Length), 0);
        foreach (var placed in body)
        {
            var line = lines[placed.Line.Index];
            var step = line.Step is { } s ? steps[s.Index] : (Deed?)null;
            var effect = line.Effect is { } e ? effects[e.Index] : (Effect?)null;

            // All pieces of a line have the name of the first.
            var name = names[placed.Line.Index - line.Piece];
            var taken = OperandsOf(placed.Line.Index, line, step, isVector);
            switch (line.Do)
            {
                case Act.Enter: continue;
                case Act.Give:
                    given.Add(taken[0]);
                    continue;
                case Act.End or Act.ElseBegin: depth--; break;
            }

            var made = line.Rank is LineRank.Value ? OfStep(line, step, name, taken) : effect is { } known ? OfEffect(line, known, name, taken) : new(line.Do, 0, "", taken);
            result.Add(made with { Depth = depth });
            if (line.Do is Act.Begin or Act.IfBegin or Act.UnlessBegin or Act.ElseBegin or Act.Forever or Act.OverCount) depth++;
        }

        return result;
    }

    /// <summary>The line of a step, or a variable for one.</summary>
    static CodeLine OfStep(KernelLine line, Deed? step, string name, Spelled[] operands)
    {
        var op = step?.Is ?? default;
        return line.Do switch
        {
            Act.UnlessBegin or Act.End => new(line.Do, 0, "", operands),
            Act.Vary when step is null => new(Act.Vary, 0, name, [Numbered(Primitive.Bool, 0)], Primitive.Bool),
            Act.Vary => new(Act.Vary, 0, name, [Numbered(op.Kind, 0)], op.Kind),
            Act.Declare => new(Act.Declare, 0, name, [], op.Kind),
            _ => new(line.Do, 0, name, operands, op.Kind, op.Do == Act.Load || operands.Length == 0 ? op.From : operands[0].Kind, op.A, op.B),
        };
    }

    static CodeLine OfEffect(KernelLine line, Effect effect, string name, Spelled[] operands)
    {
        var plain = new CodeLine(line.Do, 0, name, operands, effect.Kind, effect.From, effect.X, effect.Y);
        return line.Do switch
        {
            Act.VectorStore => plain with { Operands = [operands[1]] },
            Act.OverRows => plain with { Operands = [name, .. operands] },
            Act.OverCount => plain with { Operands = [name, Numbered(Primitive.I32, effect.X)] },
            Act.SpreadLower or Act.SpreadRaise => plain with { Operands = [.. operands, Numbered(Primitive.I32, effect.Z)] },
            Act.ReturnField or Act.EndOfLine when effect.Do == Act.ReturnAll => plain with { A = line.Do == Act.EndOfLine ? 1 : line.Piece - 1 },
            _ => plain,
        };
    }

    // Operands.

    Spelled[] OperandsOf(int index, KernelLine line, Deed? step, bool isVector)
    {
        var result = new Spelled[line.Piece > 0 ? 1 : 4];
        var count = 0;
        void Put(int place, Spelled operand)
        {
            result[place] = operand;
            count = Math.Max(count, place + 1);
        }

        // Small constants are said by the step itself.
        if (line.Rank == LineRank.Value && line.Piece == 0 && step is { } own && !Lower.TakesList(own.Is.Do) && line.Do is not (Act.Vary or Act.Declare))
            for (var i = 0; i < 3; i++)
                if (Lower.OperandAt(own.Is, i) is var code && Lower.IsConstant(code)) Put(i, Numbered(own.Is.Do == Act.Choose ? own.Is.Kind : own.Is.From, Lower.ValueOf(code)));
        for (var i = starts[index]; i < starts[index + 1]; i++)
        {
            var operand = operands[i];

            // A part of what a call gives may have a variable of its own.
            var isOwn = operand.Name is { } by && lines[by.Index].Step?.Index == operand.Step?.Index;
            var name = operand.Name is { } from ? names[from.Index] : null;
            Put(operand.Place, operand.Step is { } s && !(isOwn && steps[s.Index].Is.Do == Act.Item) ? Named(steps[s.Index], name, isVector) : new(name!, operand.Step is { } o ? steps[o.Index].Is.Kind : Primitive.Bool));
        }

        // Whether something is known.
        if (line is { Rank: LineRank.Result, Step: null }) Put(1, Numbered(Primitive.Bool, 1));
        return result[..count];
    }

    static Spelled Numbered(Primitive kind, long number) => new("", kind, OperandForm.Number, number);

    /// <summary>A number of the plan. One with a fraction is given as its bits.</summary>
    static long NumberOf(string text) =>
        text == "true" ? 1 : text == "false" ? 0
        : text[0] == '-' ? long.Parse(text, CultureInfo.InvariantCulture) : unchecked((long)ulong.Parse(text, CultureInfo.InvariantCulture));

    /// <summary>What a function that gives the bytes of a number calls how many there are, and the words with them.</summary>
    static readonly IReadOnlyList<string> PartsOfBytes = ["size", "first", "second", "third"];

    Spelled Named(Deed step, string? name, bool isVector)
    {
        var op = step.Is;
        return op.Do switch
        {
            Act.Literal => Numbered(op.Kind, op.A == Lower.Nothing ? NumberOf(bodies.TextOf(quantities[step.Of.Index].Said)) : Lower.ValueOf(op.A)),
            Act.Named => new(bodies.TextOf(quantities[step.Of.Index].Said), op.Kind),
            Act.Row => new(isVector ? Rows : "i", op.Kind),
            Act.Member => new("", op.Kind, OperandForm.Member),
            Act.Item when op.B == 1 => new($"{name}.{PartsOfBytes[op.A]}", op.Kind),
            Act.Item => new(name!, op.Kind, OperandForm.Item, op.A),
            _ => new(name!, op.Kind),
        };
    }
}
