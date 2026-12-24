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
            writers[i].Lines = Of(writers[i], all.AsSpan(begin..middle), all.AsSpan(middle..at));
        }
    }

    Lines Of(KernelWriter writer, ReadOnlySpan<BodyLine> code, ReadOnlySpan<BodyLine> vectors)
    {
        var result = new Lines([], null, [], [], [], [], []);
        var (given, functions) = (new List<Spelled>(), new List<int>());
        var isInFunction = writer.Results is not null;

        // A function that goes over something calls its columns by names too, so that they are found once.
        var hasNames = writer.Recorder.Target == Target.Cpu && !isInFunction;
        foreach (var line in code) hasNames |= writer.Recorder.Target == Target.Cpu && lines[line.Line.Index].Do is Act.Forever or Act.OverCount;
        var all = Spell(writer, code, isVector: false, given, hasNames);
        foreach (var line in all) Learn(line, result, functions, isInFunction && !hasNames && writer.Recorder.Target != Target.Cuda, writer.Recorder.Target);
        result.Sizes.UnionWith(writer.Sizes);
        return result with
        {
            Code = all, Given = given, Functions = functions,
            Vectors = vectors.Length == 0 ? null : Spell(writer, vectors, isVector: true, [], hasNames) is var several && several.Any(l => l.Operands.Any(o => o.Text == Rows)) ? [new(Act.VectorRows, 0, "", []), .. several] : several,
        };
    }

    /// <summary>What the numbers of the rows themselves are called where there are several.</summary>
    const string Rows = "rows";

    /// <summary>Adds which columns, sets and functions a line needs.</summary>
    static void Learn(CodeLine line, Lines to, List<int> functions, bool isUnnamed, Target target)
    {
        switch (line.Do)
        {
            case Act.Load or Act.HasBit: Column(line.A, isRead: true, line.Do == Act.HasBit || line.B == 1); break;
            case Act.Await or Act.TakeOne: Column(line.A, isRead: true); break;
            case Act.HasKey or Act.RowOf:
                Column(line.A, isRead: true);
                Column(line.B, isRead: true);
                break;
            case Act.OverChain:
                Column(line.A, isRead: true, isChecked: true);
                Column(line.B, isRead: true);
                break;
            case Act.OverSet or Act.WriteRange: Column(line.Do == Act.OverSet ? line.A : line.B, isRead: true); break;
            case Act.Store or Act.Mark or Act.Lower or Act.Raise or Act.AddTo: Column(line.A, isRead: false); break;
            case Act.Has: to.Sets.Add(line.A); break;
            case Act.Call or Act.WriteCall when !functions.Contains(line.A): functions.Add(line.A); break;
        }

        void Column(int column, bool isRead, bool isChecked = false)
        {
            // Whoever wants columns changed names those itself, except for CUDA.
            if (isUnnamed || (!isRead && target != Target.Cuda)) return;
            to.Names.Add(column);
            if (isChecked) to.Sizes.Add(column);
        }
    }

    List<CodeLine> Spell(KernelWriter writer, ReadOnlySpan<BodyLine> body, bool isVector, List<Spelled> given, bool hasNames)
    {
        var (result, depth, target) = (new List<CodeLine>(body.Length), 0, writer.Recorder.Target);
        foreach (var placed in body)
        {
            var line = lines[placed.Line.Index];
            var step = line.Step is { } s ? steps[s.Index] : (Deed?)null;
            var effect = line.Effect is { } e ? effects[e.Index] : (Effect?)null;

            // All pieces of a line have the name of the first.
            var name = names[placed.Line.Index - line.Piece];
            var taken = OperandsOf(placed.Line.Index, line, step, target, isVector);
            switch (line.Do)
            {
                case Act.Enter: continue;
                case Act.Give:
                    given.Add(taken[0]);
                    continue;
                case Act.End or Act.ElseBegin: depth--; break;
            }

            foreach (var made in line.Rank is LineRank.Value ? OfStep(line, step, name, taken, target, isVector, hasNames) : effect is { } known ? OfEffect(writer, line, known, name, taken, hasNames) : [new(line.Do, 0, "", taken)])
                result.Add(made with { Depth = depth });
            if (line.Do is Act.Begin or Act.IfBegin or Act.UnlessBegin or Act.ElseBegin or Act.Forever or Act.OverCount) depth++;
        }

        return result;
    }

    /// <summary>The line of a step, or a variable for one.</summary>
    static IEnumerable<CodeLine> OfStep(KernelLine line, Deed? step, string name, Spelled[] operands, Target target, bool isVector, bool hasNames)
    {
        var op = step?.Is ?? default;
        switch (line.Do)
        {
            case Act.UnlessBegin or Act.End: return [new(line.Do, 0, "", operands)];
            case Act.Vary:
                var kind = step is null ? Primitive.Bool : op.Kind;
                return [new(target == Target.Cpu ? Act.Copy : Act.Vary, 0, name, [new(Literals.Of(target, kind, "0"), kind)], kind)];
            case Act.Declare: return [new(Act.Declare, 0, name, [], op.Kind)];
        }

        var from = op.Do == Act.Load || operands.Length == 0 ? op.From : operands[0].Kind;
        var made = new CodeLine(line.Do, 0, name, operands, op.Kind, from, op.A, line.Do == Act.Load && op.B == 2 && hasNames ? 1 : op.B);

        // The compiler of WebGPU's language refuses constants that overflow, even where they would never be used.
        if (target == Target.WebGpu && line.Do == Act.Binary && Literals.Is(operands[1].Text) && (Literals.Is(operands[0].Text) || (BinaryKind)op.A is BinaryKind.Divide or BinaryKind.Remainder))
            return [new(Act.Copy, 0, name + "_", [operands[1]], operands[1].Kind), made with { Operands = [operands[0], new(name + "_", operands[1].Kind)] }];
        return [made];
    }

    static IEnumerable<CodeLine> OfEffect(KernelWriter writer, KernelLine line, Effect effect, string name, Spelled[] operands, bool hasNames)
    {
        var (target, x, y) = (writer.Recorder.Target, effect.X, effect.Y);
        CodeLine Plain(string result = "", Spelled[]? with = null) => new(line.Do, 0, result, with ?? operands, effect.Kind, effect.From, x, y);
        switch (line.Do)
        {
            case Act.VectorStore: return [Plain(with: [operands[1]])];
            case Act.OverRows: return [Plain(with: [name, .. operands])];
            case Act.OverCount: return [Plain(with: [name, x.ToString(CultureInfo.InvariantCulture)])];
            case Act.Vary: return [new(target == Target.Cpu ? Act.Copy : Act.Vary, 0, name, operands, effect.Kind)];
            case Act.Load: return [Plain(name) with { B = target == Target.Cpu ? y : y == 1 || writer.Recorder.IsText(x) ? 1 : 0 }];
            case Act.SpreadLower or Act.SpreadRaise when target == Target.Cpu:
                return [Plain(with: [operands[0], operands[1], effect.Z.ToString(CultureInfo.InvariantCulture), operands[2]])];

            // Each core has a place of its own for what it adds up.
            case Act.AddTo when target == Target.Cpu: return [Plain(with: [name, .. operands])];

            case Act.ReturnField or Act.EndOfLine when effect.Do == Act.ReturnAll: return [Plain() with { A = line.Do == Act.EndOfLine ? 1 : line.Piece - 1 }];
            case Act.WriteCall or Act.ReturnAll or Act.CountMade: return [Plain()];
        }

        var isGiving = effect.Do is Act.Copy or Act.LoadArray or Act.NewArray or Act.Await or Act.TakeOne or Act.OverChain or Act.OverSet or Act.HashedKey;
        return [Plain(isGiving ? name : "")];
    }

    // Operands.

    Spelled[] OperandsOf(int index, KernelLine line, Deed? step, Target target, bool isVector)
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
                if (Lower.OperandAt(own.Is, i) is var code && Lower.IsConstant(code)) Put(i, Constant(target, own.Is.Do == Act.Choose ? own.Is.Kind : own.Is.From, code, isVector));
        for (var i = starts[index]; i < starts[index + 1]; i++)
        {
            var operand = operands[i];

            // A part of what a call gives may have a variable of its own.
            var isOwn = operand.Name is { } by && lines[by.Index].Step?.Index == operand.Step?.Index;
            var name = operand.Name is { } from ? names[from.Index] : null;
            Put(operand.Place, operand.Step is { } s && !(isOwn && steps[s.Index].Is.Do == Act.Item) ? Named(steps[s.Index], name, target, isVector) : new(name!, operand.Step is { } o ? steps[o.Index].Is.Kind : Primitive.Bool));
        }

        // Whether something is known.
        if (line is { Rank: LineRank.Result, Step: null }) Put(1, new("true", Primitive.Bool));
        return result[..count];
    }

    static Spelled Constant(Target target, Primitive kind, int code, bool isVector)
    {
        var value = Lower.ValueOf(code);
        var text = kind == Primitive.Bool ? value == 0 ? "false" : "true" : value.ToString(CultureInfo.InvariantCulture);
        return new(isVector ? Literals.OfVector(kind, text) : Literals.Of(target, kind, text), kind);
    }

    /// <summary>What a function that gives the bytes of a number calls how many there are, and the words with them.</summary>
    static readonly IReadOnlyList<string> PartsOfBytes = ["size", "first", "second", "third"];

    Spelled Named(Deed step, string? name, Target target, bool isVector)
    {
        var (text, op) = (bodies.TextOf(quantities[step.Of.Index].Said), step.Is);
        return op.Do switch
        {
            Act.Literal when op.A == Lower.Nothing => new(isVector ? Literals.OfVector(op.Kind, text) : Literals.Of(target, op.Kind, text), op.Kind),
            Act.Literal => Constant(target, op.Kind, op.A, isVector),
            Act.Named => new(text, op.Kind),
            Act.Row => new(isVector ? Rows : "i", op.Kind),
            Act.Member => new(target switch { Target.Cpu => "at", Target.Cuda => "(int)place", _ => "bitcast<i32>(place)" }, op.Kind),
            Act.Item => new(op.B == 1 ? $"{name}.{PartsOfBytes[op.A]}" : target == Target.Cpu ? $"{name}.Item{op.A + 1}" : $"{name}.v{op.A}", op.Kind),
            _ => new(name!, op.Kind),
        };
    }
}

/// <summary>Constants in the language of each back end.</summary>
static class Literals
{
    public static string Of(Target target, Primitive kind, string value) => target switch { Target.Cpu => OfCpu(kind, value), Target.Cuda => OfCuda(kind, value), _ => OfWebGpu(kind, value) };

    /// <summary>Whether a name is a constant of WebGPU's language.</summary>
    public static bool Is(string text) => char.IsDigit(text[0]) || text[0] == '(' || text.StartsWith("bitcast<i32>(0x", StringComparison.Ordinal);

    static string OfCpu(Primitive kind, string value)
    {
        const string Bits = "global::System.BitConverter";
        return kind switch
        {
            Primitive.Bool => value == "0" ? "false" : value,
            Primitive.F32 => value == "0" ? "0f" : $"{Bits}.UInt32BitsToSingle({value}u)",
            Primitive.F64 => value == "0" ? "0d" : $"{Bits}.UInt64BitsToDouble({value}ul)",
            Primitive.I32 => value == "-2147483648" ? "int.MinValue" : Signed(value),
            Primitive.U32 => value + "u",
            Primitive.I64 => value == "-9223372036854775808" ? "long.MinValue" : Signed(value + "L"),
            Primitive.U64 => value + "ul",
            Primitive.I8 => $"(sbyte){Signed(value)}",
            Primitive.U8 => $"(byte){Signed(value)}",
            Primitive.I16 => $"(short){Signed(value)}",
            _ => $"(ushort){Signed(value)}",
        };
    }

    static string Signed(string value) => value.StartsWith("-", StringComparison.Ordinal) ? $"({value})" : value;

    /// <summary>The same number for several rows at once. Each has 32 bits, and a bool is all ones or zero.</summary>
    public static string OfVector(Primitive kind, string value)
    {
        const string Ints = "global::System.Numerics.Vector<int>";
        return kind switch
        {
            Primitive.Bool => value == "true" ? $"{Ints}.AllBitsSet" : $"{Ints}.Zero",
            Primitive.U32 => $"new {Ints}(unchecked((int){value}u))",
            _ => value == "0" ? $"{Ints}.Zero" : $"new {Ints}({value})",
        };
    }

    static string OfWebGpu(Primitive kind, string value) => kind switch
    {
        Primitive.Bool => value == "0" ? "false" : value,
        Primitive.I8 or Primitive.I16 or Primitive.I32 =>
            value == "-2147483648" ? "bitcast<i32>(0x80000000u)" : value[0] == '-' ? $"({value}i)" : value + "i",
        Primitive.I64 or Primitive.U64 or Primitive.F64 =>
            (value[0] == '-' ? unchecked((ulong)long.Parse(value, CultureInfo.InvariantCulture)) : ulong.Parse(value, CultureInfo.InvariantCulture)) is var bits ? $"vec2<u32>({(uint)bits}u, {(uint)(bits >> 32)}u)" : "",
        _ => value + "u",
    };

    /// <summary>A number with a fraction is given as its bits.</summary>
    static string OfCuda(Primitive kind, string value) => kind switch
    {
        Primitive.Bool => value is "0" or "false" ? "false" : "true",
        Primitive.I8 or Primitive.I16 or Primitive.I32 => value,
        Primitive.I64 => $"{value}l",
        Primitive.U64 => $"{value}ul",
        Primitive.F32 => $"as_float((uint){value}l)",
        Primitive.F64 => $"as_double((ulong){value}{(value[0] == '-' ? "l" : "ul")})",
        _ => $"{value}u",
    };
}
