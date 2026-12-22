using System.Globalization;

namespace Canopy.Cuda;

/// <summary>A type of a kernel. Structs and arrays are made of others, and end in numbers and truth values.</summary>
abstract record KernelType
{
    public sealed record Number(char Kind) : KernelType;

    public sealed record Vector(int Count) : KernelType;

    public sealed record Array(KernelType Of, int Count) : KernelType;

    public sealed record Struct(string Name, IReadOnlyList<(string Name, KernelType Type)> Fields) : KernelType;

    public static readonly Number Unsigned = new('u'), Signed = new('i'), Truth = new('b'), Plain = new('n');

    /// <summary>What it ends in, one after another.</summary>
    public IReadOnlyList<Number> Leaves => field ??= this switch
    {
        Number number => [number],
        Vector vector => [.. Enumerable.Repeat(Unsigned, vector.Count)],
        Array array => [.. Enumerable.Repeat(array.Of.Leaves, array.Count).SelectMany(l => l)],
        Struct all => [.. all.Fields.SelectMany(f => f.Type.Leaves)],
        _ => throw new NotSupportedException(GetType().Name),
    };
}

/// <summary>An expression of a kernel.</summary>
abstract record KernelExpr
{
    public sealed record Literal(uint Value, KernelType.Number Type) : KernelExpr;

    public sealed record Name(string Text) : KernelExpr;

    public sealed record Field(KernelExpr Of, string Text) : KernelExpr;

    public sealed record Index(KernelExpr Of, KernelExpr At) : KernelExpr;

    public sealed record Unary(char Operator, KernelExpr Value) : KernelExpr;

    public sealed record Binary(string Operator, KernelExpr Left, KernelExpr Right) : KernelExpr;

    /// <summary>A call, a conversion or a new value. What is changed atomically is the first argument.</summary>
    public sealed record Call(string Function, KernelType? Type, IReadOnlyList<KernelExpr> Arguments) : KernelExpr;
}

abstract record KernelStatement
{
    public sealed record Block(IReadOnlyList<KernelStatement> Statements) : KernelStatement;

    public sealed record Declare(string Name, KernelType? Type, KernelExpr? Value, bool IsVariable) : KernelStatement;

    public sealed record Assign(KernelExpr Target, string Operator, KernelExpr Value) : KernelStatement;

    public sealed record Do(KernelExpr Call) : KernelStatement;

    public sealed record If(KernelExpr Condition, KernelStatement Then, KernelStatement? Else) : KernelStatement;

    /// <summary>Any loop. Without a condition it ends with a break.</summary>
    public sealed record Loop(KernelStatement? First, KernelExpr? Condition, KernelStatement? Next, KernelStatement Body) : KernelStatement;

    public sealed record Switch(KernelExpr Value, IReadOnlyList<(IReadOnlyList<KernelExpr> Cases, KernelStatement Body)> Parts) : KernelStatement;

    public sealed record Return(KernelExpr? Value) : KernelStatement;

    public sealed record Break : KernelStatement;

    public sealed record Continue : KernelStatement;
}

sealed record KernelFunction(string Name, IReadOnlyList<(string Name, KernelType Type)> Parameters, KernelType? Result, KernelStatement.Block Body);

/// <summary>
/// Reads the notation that kernels are written in, which is the part of WGSL that Canopy uses.
/// </summary>
sealed class KernelText
{
    readonly List<string> tokens = [];
    readonly Dictionary<string, KernelType> types = [];
    int next;

    public Dictionary<string, KernelFunction> Functions { get; } = [];

    public Dictionary<string, KernelExpr> Constants { get; } = [];

    /// <summary>The variables that each thread has, and those that a group shares.</summary>
    public Dictionary<string, (KernelType Type, KernelExpr? Value)> Own { get; } = [];

    public Dictionary<string, KernelType> Shared { get; } = [];

    /// <summary>The number of each buffer: the heap, the state, the script, and one more.</summary>
    public Dictionary<string, int> Buffers { get; } = [];

    /// <summary>How many threads work together.</summary>
    public int GroupSize { get; private set; } = 1;

    public KernelText(string text)
    {
        Divide(text);
        tokens.Add("");
        while (tokens[next] != "") ReadDeclaration();
    }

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
            if (char.IsAsciiLetterOrDigit(c) || c == '_')
            {
                while (end < text.Length && (char.IsAsciiLetterOrDigit(text[end]) || text[end] == '_')) end++;
            }
            else
            {
                // A type's brackets may close right after each other, and are taken one at a time.
                foreach (var pair in (string[])["<<=", ">>=", "->", "==", "!=", "<=", ">=", "&&", "||", "<<", ">>", "++", "--", "+=", "-=", "*=", "/=", "%=", "|=", "&=", "^="])
                    if (string.CompareOrdinal(text, i, pair, 0, pair.Length) == 0)
                    {
                        end = i + pair.Length;
                        break;
                    }
            }

            tokens.Add(text[i..end]);
            i = end;
        }
    }

    Exception Unclear() => new NotSupportedException($"The CUDA back end cannot read a kernel at: {string.Join(" ", tokens.Skip(Math.Max(0, next - 8)).Take(20))}");

    bool Is(string token)
    {
        if (tokens[next] != token) return false;
        next++;
        return true;
    }

    void Expect(string token)
    {
        if (Is(token)) return;
        if (token == ">" && tokens[next].StartsWith('>') && tokens[next].Length > 1)
        {
            tokens[next] = tokens[next][1..];
            return;
        }

        throw Unclear();
    }

    string Take() => tokens[next++];

    int binding, set;

    void ReadDeclaration()
    {
        switch (Take())
        {
            case ";": break;
            case "@":
                var attribute = Take();
                if (attribute == "compute") break;
                Expect("(");
                var value = Take();
                while (!Is(")")) next++;
                if (attribute == "group") set = int.Parse(value, CultureInfo.InvariantCulture);
                else if (attribute == "binding") binding = int.Parse(value, CultureInfo.InvariantCulture);
                else GroupSize = int.Parse(value.TrimEnd('u'), CultureInfo.InvariantCulture);
                break;
            case "alias":
                var alias = Take();
                Expect("=");
                types.Add(alias, ReadType());
                break;
            case "const":
                var constant = Take();
                if (Is(":")) ReadType();
                Expect("=");
                Constants.Add(constant, ReadExpr());
                break;
            case "struct":
                var name = Take();
                var fields = new List<(string, KernelType)>();
                Expect("{");
                while (!Is("}"))
                {
                    var field = Take();
                    Expect(":");
                    fields.Add((field, ReadType()));
                    Is(",");
                }

                types.Add(name, new KernelType.Struct(name, fields));
                break;
            case "var":
                Expect("<");
                var kind = Take();
                while (!Is(">")) next++;
                var variable = Take();
                Expect(":");
                if (kind == "storage")
                {
                    while (tokens[next] != ";") next++;
                    Buffers.Add(variable, set == 1 ? 3 : binding);
                    break;
                }

                var type = ReadType();
                if (kind == "workgroup") Shared.Add(variable, type);
                else Own.Add(variable, (type, Is("=") ? ReadExpr() : null));
                break;
            case "fn": ReadFunction(); break;
            default: throw Unclear();
        }
    }

    void ReadFunction()
    {
        var name = Take();
        var parameters = new List<(string, KernelType)>();
        Expect("(");
        while (!Is(")"))
        {
            while (Is("@"))
            {
                next++;
                Expect("(");
                while (!Is(")")) next++;
            }

            var parameter = Take();
            Expect(":");
            parameters.Add((parameter, ReadType()));
            Is(",");
        }

        var result = Is("->") ? ReadType() : null;
        Functions.Add(name, new(name, parameters, result, ReadBlock()));
    }

    KernelType ReadType()
    {
        var name = Take();
        switch (name)
        {
            case "u32": return KernelType.Unsigned;
            case "i32": return KernelType.Signed;
            case "bool": return KernelType.Truth;
            case "vec2" or "vec3" or "vec4":
                Expect("<");
                ReadType();
                Expect(">");
                return new KernelType.Vector(name[3] - '0');
            case "atomic":
                Expect("<");
                var inner = ReadType();
                Expect(">");
                return inner;
            case "array":
                Expect("<");
                var of = ReadType();
                Expect(",");
                var count = int.Parse(Take().TrimEnd('u'), CultureInfo.InvariantCulture);
                Expect(">");
                return new KernelType.Array(of, count);
            default: return types.TryGetValue(name, out var known) ? known : throw Unclear();
        }
    }

    KernelStatement.Block ReadBlock()
    {
        Expect("{");
        var statements = new List<KernelStatement>();
        while (!Is("}"))
            if (!Is(";"))
                statements.Add(ReadStatement());
        return new(statements);
    }

    KernelStatement ReadStatement()
    {
        switch (tokens[next])
        {
            case "{": return ReadBlock();
            case "if":
                next++;
                var condition = ReadExpr();
                var then = ReadBlock();
                return new KernelStatement.If(condition, then, Is("else") ? ReadStatement() : null);
            case "loop":
                next++;
                return new KernelStatement.Loop(null, null, null, ReadBlock());
            case "while":
                next++;
                var goesOn = ReadExpr();
                return new KernelStatement.Loop(null, goesOn, null, ReadBlock());
            case "for":
            {
                next++;
                Expect("(");
                var first = tokens[next] == ";" ? null : ReadSimple();
                Expect(";");
                var until = tokens[next] == ";" ? null : ReadExpr();
                Expect(";");
                var step = tokens[next] == ")" ? null : ReadSimple();
                Expect(")");
                return new KernelStatement.Loop(first, until, step, ReadBlock());
            }

            case "switch":
            {
                next++;
                var value = ReadExpr();
                var parts = new List<(IReadOnlyList<KernelExpr>, KernelStatement)>();
                Expect("{");
                while (!Is("}"))
                {
                    var cases = new List<KernelExpr>();
                    if (!Is("default"))
                    {
                        Expect("case");
                        do cases.Add(ReadExpr());
                        while (Is(",") && tokens[next] is not (":" or "{"));
                    }

                    Is(":");
                    parts.Add((cases, ReadBlock()));
                }

                return new KernelStatement.Switch(value, parts);
            }

            default:
                var simple = ReadSimple();
                Expect(";");
                return simple;
        }
    }

    KernelStatement ReadSimple()
    {
        switch (tokens[next])
        {
            case "let" or "var" or "const":
                var isVariable = Take() == "var";
                var name = Take();
                var type = Is(":") ? ReadType() : null;
                return new KernelStatement.Declare(name, type, Is("=") ? ReadExpr() : null, isVariable);
            case "return":
                next++;
                return new KernelStatement.Return(tokens[next] == ";" ? null : ReadExpr());
            case "break":
                next++;
                return new KernelStatement.Break();
            case "continue":
                next++;
                return new KernelStatement.Continue();
        }

        var target = ReadPostfix();
        switch (tokens[next])
        {
            case "++" or "--": return new KernelStatement.Assign(target, Take()[..1], new KernelExpr.Literal(1, KernelType.Plain));
            case "=":
                next++;
                return new KernelStatement.Assign(target, "", ReadExpr());
            case ['+' or '-' or '*' or '/' or '%' or '|' or '&' or '^', '='] or "<<=" or ">>=":
                var change = Take()[..^1];
                return new KernelStatement.Assign(target, change, ReadExpr());
            default: return new KernelStatement.Do(target);
        }
    }

    // The operators that bind less come first.
    static readonly string[][] Levels = [["||"], ["&&"], ["|"], ["^"], ["&"], ["==", "!="], ["<", ">", "<=", ">="], ["<<", ">>"], ["+", "-"], ["*", "/", "%"]];

    KernelExpr ReadExpr(int level = 0)
    {
        if (level == Levels.Length) return ReadUnary();
        var left = ReadExpr(level + 1);
        while (Levels[level].Contains(tokens[next])) left = new KernelExpr.Binary(Take(), left, ReadExpr(level + 1));
        return left;
    }

    KernelExpr ReadUnary() => tokens[next] is "-" or "!" or "~" ? new KernelExpr.Unary(Take()[0], ReadUnary()) : ReadPostfix();

    KernelExpr ReadPostfix()
    {
        // The place that is changed atomically needs no mark of its own.
        Is("&");
        var value = ReadPrimary();
        while (true)
        {
            if (Is("."))
            {
                value = new KernelExpr.Field(value, Take());
            }
            else if (Is("["))
            {
                value = new KernelExpr.Index(value, ReadExpr());
                Expect("]");
            }
            else
            {
                return value;
            }
        }
    }

    KernelExpr ReadPrimary()
    {
        if (Is("("))
        {
            var inner = ReadExpr();
            Expect(")");
            return inner;
        }

        var token = tokens[next];
        if (token is "true" or "false")
        {
            next++;
            return new KernelExpr.Literal(token == "true" ? 1u : 0, KernelType.Truth);
        }

        if (token.Length > 0 && char.IsAsciiDigit(token[0]))
        {
            next++;
            var type = token[^1] switch { 'u' => KernelType.Unsigned, 'i' => KernelType.Signed, _ => KernelType.Plain };
            var digits = type == KernelType.Plain ? token : token[..^1];
            return new KernelExpr.Literal(
                digits.StartsWith("0x", StringComparison.OrdinalIgnoreCase) ? uint.Parse(digits.AsSpan(2), NumberStyles.HexNumber, CultureInfo.InvariantCulture) : uint.Parse(digits, CultureInfo.InvariantCulture), type);
        }

        // A type here makes a value of it.
        if (token is "array" or "vec2" or "vec3" or "vec4" or "u32" or "i32" or "bool" || (types.ContainsKey(token) && tokens[next + 1] == "(")) return new KernelExpr.Call("", ReadType(), ReadArguments());
        next++;
        if (token == "bitcast")
        {
            Expect("<");
            var to = ReadType();
            Expect(">");
            return new KernelExpr.Call("bitcast", to, ReadArguments());
        }

        return tokens[next] == "(" ? new KernelExpr.Call(token, null, ReadArguments()) : new KernelExpr.Name(token);
    }

    List<KernelExpr> ReadArguments()
    {
        var arguments = new List<KernelExpr>();
        Expect("(");
        while (!Is(")"))
        {
            arguments.Add(ReadExpr());
            Is(",");
        }

        return arguments;
    }
}
