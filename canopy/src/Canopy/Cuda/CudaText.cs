using System.Globalization;

namespace Canopy.Cuda;

/// <summary>A type of a CUDA kernel.</summary>
abstract record CudaType
{
    /// <summary>
    /// A number: b for truth, i and u for 32 bits, l and m for 64, f and d for floating point. The first of each pair has a
    /// sign. In memory there are also c and h for 8 bits, and s and t for 16.
    /// </summary>
    public sealed record Number(char Kind) : CudaType;

    public sealed record Pointer(CudaType Of, string Space) : CudaType;

    public sealed record Array(CudaType Of, int Count) : CudaType;

    public sealed record Struct(string Name, IReadOnlyList<(string Name, CudaType Type)> Fields) : CudaType
    {
        public override string ToString() => Name;
    }

    public static readonly Number Truth = new('b'), Int = new('i'), UInt = new('u'), Long = new('l'), ULong = new('m'), Float = new('f'), Double = new('d');

    /// <summary>The numbers and pointers it ends in, one after another.</summary>
    public IReadOnlyList<CudaType> Leaves => field ??= this switch
    {
        Array array => [.. Enumerable.Repeat(array.Of.Leaves, array.Count).SelectMany(l => l)],
        Struct all => [.. all.Fields.SelectMany(f => f.Type.Leaves)],
        _ => [this],
    };

    /// <summary>Its bytes in memory.</summary>
    public int Size => this switch
    {
        Number { Kind: 'c' or 'h' } => 1,
        Number { Kind: 's' or 't' } => 2,
        Number { Kind: 'l' or 'm' or 'd' } or Pointer => 8,
        Number => 4,
        Array array => array.Of.Size * array.Count,
        _ => (Leaves.Aggregate(0, (at, leaf) => Aligned(at, leaf.Size) + leaf.Size) + Alignment - 1) / Alignment * Alignment,
    };

    public int Alignment => Leaves.Max(l => l.Size);

    public static int Aligned(int at, int size) => (at + size - 1) / size * size;

    /// <summary>Where each leaf is.</summary>
    public IReadOnlyList<int> Offsets => field ??= FindOffsets();

    List<int> FindOffsets()
    {
        if (this is Array array) return [.. Enumerable.Range(0, array.Count).SelectMany(i => array.Of.Offsets.Select(o => i * array.Of.Size + o))];
        var (result, at) = (new List<int>(), 0);
        foreach (var leaf in Leaves)
        {
            at = Aligned(at, leaf.Size);
            result.Add(at);
            at += leaf.Size;
        }

        return result;
    }
}

abstract record CudaExpr
{
    public sealed record Literal(string Value, CudaType.Number Type) : CudaExpr;

    public sealed record Name(string Text) : CudaExpr;

    public sealed record Field(CudaExpr Of, string Text) : CudaExpr;

    public sealed record Index(CudaExpr Of, CudaExpr At) : CudaExpr;

    public sealed record Unary(char Operator, CudaExpr Value) : CudaExpr;

    public sealed record Binary(string Operator, CudaExpr Left, CudaExpr Right) : CudaExpr;

    public sealed record Choice(CudaExpr Condition, CudaExpr IfTrue, CudaExpr IfFalse) : CudaExpr;

    public sealed record Cast(CudaType Type, CudaExpr Value) : CudaExpr;

    public sealed record Call(string Function, IReadOnlyList<CudaExpr> Arguments) : CudaExpr;
}

abstract record CudaStatement
{
    public sealed record Block(IReadOnlyList<CudaStatement> Statements) : CudaStatement;

    /// <summary>A new variable. Without a type it has the one of its value.</summary>
    /// <param name="IsInMemory">Whether it is in memory of the thread's own, and not in registers.</param>
    public sealed record Declare(string Name, CudaType? Type, CudaExpr? Value, bool IsInMemory = false) : CudaStatement;

    public sealed record Assign(CudaExpr Target, string Operator, CudaExpr Value) : CudaStatement;

    public sealed record Do(CudaExpr Value) : CudaStatement;

    public sealed record If(CudaExpr Condition, CudaStatement Then, CudaStatement? Else) : CudaStatement;

    public sealed record Loop(CudaStatement? First, CudaExpr? Condition, CudaStatement? Next, CudaStatement Body) : CudaStatement;

    public sealed record Return(CudaExpr? Value) : CudaStatement;

    public sealed record Break : CudaStatement;

    public sealed record Continue : CudaStatement;
}

sealed record CudaFunction(string Name, IReadOnlyList<(string Name, CudaType Type)> Parameters, CudaType? Result, CudaStatement.Block Body)
{
    /// <summary>The names that are given new values.</summary>
    public HashSet<string> Changes => field ??= [.. ChangedBy(Body)];

    public static IEnumerable<string> ChangedBy(CudaStatement? statement) => statement switch
    {
        CudaStatement.Block block => block.Statements.SelectMany(ChangedBy),
        CudaStatement.Assign assign => ChangedBy(assign.Target),
        CudaStatement.If choice => ChangedBy(choice.Then).Concat(ChangedBy(choice.Else)),
        CudaStatement.Loop loop => ChangedBy(loop.First).Concat(ChangedBy(loop.Next)).Concat(ChangedBy(loop.Body)),
        _ => [],
    };

    /// <summary>The variable that a place is, or is a part of.</summary>
    static IEnumerable<string> ChangedBy(CudaExpr target) => target switch
    {
        CudaExpr.Name name => [name.Text],
        CudaExpr.Field field => ChangedBy(field.Of),
        CudaExpr.Index index => ChangedBy(index.Of),
        _ => [],
    };
}

/// <summary>
/// Reads what the CUDA back end's kernels are written in: C with NVIDIA's operations on warps, 64-bit numbers and pointers.
/// <c>shared</c> declares what a block shares, <c>own</c> what each thread keeps, <c>stack</c> an array in memory of the thread's
/// own, whose content is not known at first, and <c>kernel(n)</c> is where blocks of n threads begin. A second number is how many
/// registers each thread may have, which decides how many blocks a processor can work on at a time.
/// What is behind a <c>live</c> pointer is read again each time, because other threads change it.
/// </summary>
sealed class CudaText
{
    static readonly Dictionary<string, CudaType> Numbers = new()
    {
        ["bool"] = CudaType.Truth, ["int"] = CudaType.Int, ["uint"] = CudaType.UInt, ["long"] = CudaType.Long, ["ulong"] = CudaType.ULong,
        ["float"] = CudaType.Float, ["double"] = CudaType.Double, ["sbyte"] = new CudaType.Number('c'), ["byte"] = new CudaType.Number('h'),
        ["short"] = new CudaType.Number('s'), ["ushort"] = new CudaType.Number('t'),
    };

    static readonly string[] Pairs = ["<<=", ">>=", "==", "!=", "<=", ">=", "&&", "||", "<<", ">>", "++", "--", "+=", "-=", "*=", "/=", "%=", "|=", "&=", "^="];

    readonly List<string> tokens = [];
    readonly Dictionary<string, CudaType> types;
    int next;

    public Dictionary<string, CudaFunction> Functions { get; }

    public Dictionary<string, CudaExpr> Constants { get; }

    public Dictionary<string, CudaType> Own { get; }

    public Dictionary<string, CudaType> Shared { get; }

    public int Threads { get; private set; }

    /// <summary>The most registers of a thread, or zero for as many as the driver likes.</summary>
    public int Registers { get; private set; }

    public CudaStatement.Block Main { get; private set; } = new([]);

    /// <param name="library">What was read before, which the text can use.</param>
    public CudaText(string text, CudaText? library = null)
    {
        types = new(library?.types ?? Numbers);
        (Functions, Constants) = (new(library?.Functions ?? []), new(library?.Constants ?? []));
        (Own, Shared) = (new(library?.Own ?? []), new(library?.Shared ?? []));
        Divide(text);
        tokens.Add("");
        while (tokens[next] != "") ReadDeclaration();
    }

    static bool IsLetterOrDigit(char c) => c is (>= 'a' and <= 'z') or (>= 'A' and <= 'Z') or (>= '0' and <= '9');

    void Divide(string text)
    {
        for (var i = 0; i < text.Length;)
        {
            var c = text[i];
            if (char.IsWhiteSpace(c))
            {
                i++;
                continue;
            }

            if (c == '/' && text[i + 1] == '/')
            {
                while (i < text.Length && text[i] != '\n') i++;
                continue;
            }

            var end = i + 1;
            if (IsLetterOrDigit(c) || c == '_')
            {
                while (end < text.Length && (IsLetterOrDigit(text[end]) || text[end] == '_')) end++;
            }
            else
            {
                foreach (var pair in Pairs)
                    if (string.CompareOrdinal(text, i, pair, 0, pair.Length) == 0)
                    {
                        end = i + pair.Length;
                        break;
                    }
            }

            tokens.Add(text.Substring(i, end - i));
            i = end;
        }
    }

    NotSupportedException Unclear() => new($"A CUDA kernel cannot be read at: {string.Join(" ", tokens.Skip(Math.Max(0, next - 10)).Take(20))}");

    bool Is(string token)
    {
        if (tokens[next] != token) return false;
        next++;
        return true;
    }

    void Expect(string token)
    {
        if (!Is(token)) throw Unclear();
    }

    string Take() => tokens[next++];

    bool IsType(int at) => types.ContainsKey(tokens[at]);

    CudaType ReadType()
    {
        var space = Is("shared") ? "shared" : Is("live") ? "live" : "global";
        if (!types.TryGetValue(Take(), out var type)) throw Unclear();
        while (Is("*")) type = new CudaType.Pointer(type, space);
        return type;
    }

    /// <summary>The length after an array's name, if there is one.</summary>
    CudaType ReadLength(CudaType type)
    {
        if (!Is("[")) return type;
        var count = ReadExpr() switch
        {
            CudaExpr.Literal number => int.Parse(number.Value, CultureInfo.InvariantCulture),
            CudaExpr.Name name when Constants[name.Text] is CudaExpr.Literal known => int.Parse(known.Value, CultureInfo.InvariantCulture),
            _ => throw Unclear(),
        };
        Expect("]");
        return new CudaType.Array(type, count);
    }

    void ReadDeclaration()
    {
        if (Is(";")) return;
        if (Is("struct"))
        {
            var (name, fields) = (Take(), new List<(string, CudaType)>());
            Expect("{");
            while (!Is("}"))
            {
                var type = ReadType();
                do
                {
                    var field = Take();
                    fields.Add((field, ReadLength(type)));
                }
                while (Is(","));
                Expect(";");
            }

            types.Add(name, new CudaType.Struct(name, fields));
            return;
        }

        if (tokens[next] is "shared" or "own")
        {
            var isShared = Take() == "shared";
            var type = ReadType();
            var name = Take();
            (isShared ? Shared : Own).Add(name, ReadLength(type));
            Expect(";");
            return;
        }

        if (Is("const"))
        {
            ReadType();
            var name = Take();
            Expect("=");
            Constants.Add(name, ReadExpr());
            Expect(";");
            return;
        }

        if (Is("kernel"))
        {
            Expect("(");
            Threads = int.Parse(Take(), CultureInfo.InvariantCulture);
            if (Is(",")) Registers = int.Parse(Take(), CultureInfo.InvariantCulture);
            Expect(")");
            Main = ReadBlock();
            return;
        }

        var result = Is("void") ? null : ReadType();
        var function = Take();
        var parameters = new List<(string, CudaType)>();
        Expect("(");
        while (!Is(")"))
        {
            var type = ReadType();
            parameters.Add((Take(), type));
            Is(",");
        }

        Functions.Add(function, new(function, parameters, result, ReadBlock()));
    }

    CudaStatement.Block ReadBlock()
    {
        Expect("{");
        var statements = new List<CudaStatement>();
        while (!Is("}"))
            if (!Is(";"))
                statements.Add(ReadStatement());
        return new(statements);
    }

    CudaStatement ReadStatement()
    {
        switch (tokens[next])
        {
            case "{": return ReadBlock();
            case "if":
            {
                next++;
                var condition = ReadCondition();
                var then = ReadStatement();
                return new CudaStatement.If(condition, then, Is("else") ? ReadStatement() : null);
            }

            case "while":
            {
                next++;
                var condition = ReadCondition();
                return new CudaStatement.Loop(null, condition is CudaExpr.Literal { Value: "1" } ? null : condition, null, ReadStatement());
            }

            case "for":
            {
                next++;
                Expect("(");
                var first = tokens[next] == ";" ? null : ReadSimple();
                Expect(";");
                var condition = tokens[next] == ";" ? null : ReadExpr();
                Expect(";");
                var step = tokens[next] == ")" ? null : ReadSimple();
                Expect(")");
                return new CudaStatement.Loop(first, condition, step, ReadStatement());
            }

            default:
                var simple = ReadSimple();
                Expect(";");
                return simple;
        }
    }

    CudaExpr ReadCondition()
    {
        Expect("(");
        var condition = ReadExpr();
        Expect(")");
        return condition;
    }

    CudaStatement ReadSimple()
    {
        switch (tokens[next])
        {
            case "var":
            {
                next++;
                var name = Take();
                Expect("=");
                return new CudaStatement.Declare(name, null, ReadExpr());
            }

            case "return":
                next++;
                return new CudaStatement.Return(tokens[next] == ";" ? null : ReadExpr());
            case "break":
                next++;
                return new CudaStatement.Break();
            case "continue":
                next++;
                return new CudaStatement.Continue();
        }

        if (Is("stack"))
        {
            var type = ReadType();
            var name = Take();
            return new CudaStatement.Declare(name, ReadLength(type), null, IsInMemory: true);
        }

        if (tokens[next] == "shared" || (IsType(next) && tokens[next + 1] != "("))
        {
            var type = ReadType();
            var name = Take();
            type = ReadLength(type);
            return new CudaStatement.Declare(name, type, Is("=") ? ReadExpr() : null);
        }

        var target = ReadUnary();
        switch (tokens[next])
        {
            case "++" or "--": return new CudaStatement.Assign(target, Take().Substring(0, 1), new CudaExpr.Literal("1", CudaType.Int));
            case "=":
                next++;
                return new CudaStatement.Assign(target, "", ReadExpr());
            case ['+' or '-' or '*' or '/' or '%' or '|' or '&' or '^', '='] or "<<=" or ">>=":
                var change = Take();
                change = change.Substring(0, change.Length - 1);
                return new CudaStatement.Assign(target, change, ReadExpr());
            default: return new CudaStatement.Do(target);
        }
    }

    // The operators that bind less come first.
    static readonly string[][] Levels = [["||"], ["&&"], ["|"], ["^"], ["&"], ["==", "!="], ["<", ">", "<=", ">="], ["<<", ">>"], ["+", "-"], ["*", "/", "%"]];

    CudaExpr ReadExpr()
    {
        var condition = ReadExpr(0);
        if (!Is("?")) return condition;
        var ifTrue = ReadExpr();
        Expect(":");
        return new CudaExpr.Choice(condition, ifTrue, ReadExpr());
    }

    CudaExpr ReadExpr(int level)
    {
        if (level == Levels.Length) return ReadUnary();
        var left = ReadExpr(level + 1);
        while (Levels[level].Contains(tokens[next])) left = new CudaExpr.Binary(Take(), left, ReadExpr(level + 1));
        return left;
    }

    CudaExpr ReadUnary()
    {
        if (tokens[next] is "-" or "!" or "~" or "&" or "*") return new CudaExpr.Unary(Take()[0], ReadUnary());
        if (tokens[next] == "(" && (IsType(next + 1) || tokens[next + 1] is "shared" or "live"))
        {
            next++;
            var type = ReadType();
            Expect(")");
            return new CudaExpr.Cast(type, ReadUnary());
        }

        var value = ReadPrimary();
        while (true)
        {
            if (Is("."))
            {
                value = new CudaExpr.Field(value, Take());
            }
            else if (Is("["))
            {
                value = new CudaExpr.Index(value, ReadExpr());
                Expect("]");
            }
            else
            {
                return value;
            }
        }
    }

    CudaExpr ReadPrimary()
    {
        if (Is("("))
        {
            var inner = ReadExpr();
            Expect(")");
            return inner;
        }

        var token = Take();
        if (token is "true" or "false") return new CudaExpr.Literal(token == "true" ? "1" : "0", CudaType.Truth);
        if (token.Length > 0 && token[0] is >= '0' and <= '9')
        {
            var digits = token.TrimEnd('u', 'l');
            var type = token.Substring(digits.Length) switch { "" => CudaType.Int, "u" => CudaType.UInt, "l" => CudaType.Long, "ul" => CudaType.ULong, _ => throw Unclear() };
            var value = digits.StartsWith("0x", StringComparison.Ordinal) ? ulong.Parse(digits.Substring(2), NumberStyles.HexNumber, CultureInfo.InvariantCulture) : ulong.Parse(digits, CultureInfo.InvariantCulture);
            return new CudaExpr.Literal(value.ToString(CultureInfo.InvariantCulture), type);
        }

        if (tokens[next] != "(") return new CudaExpr.Name(token);
        var arguments = new List<CudaExpr>();
        Expect("(");
        while (!Is(")"))
        {
            arguments.Add(ReadExpr());
            Is(",");
        }

        return new CudaExpr.Call(token, arguments);
    }
}
