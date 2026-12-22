using Canopy;

namespace IL2Native.Front;

[Fact(Combine.Only)] public readonly partial record struct Within(Ref<byte> At, Ref<Body> Body);

/// <summary>The instruction that a byte would begin, if one began there.</summary>
[Fact(Combine.Only)] public readonly partial record struct Meaning(Ref<byte> At, Ref<Opcode> Opcode);

/// <summary>The byte after that instruction.</summary>
[Fact(Combine.Only)] public readonly partial record struct Following(Ref<byte> At, Ref<byte> Next);

[Fact(Combine.Any)] public readonly partial record struct Opening(Ref<byte> At);

/// <summary>Whether an instruction really begins at a byte.</summary>
[Fact(Combine.Any)] public readonly partial record struct Instruction(Ref<byte> At);

/// <summary>The number in an instruction: a token, a variable or how far a jump goes.</summary>
[Fact(Combine.Only)] public readonly partial record struct Operand(Ref<byte> At, int Value);

/// <summary>What an instruction's token means.</summary>
[Fact(Combine.Only)] public readonly partial record struct Refers(Ref<byte> At, Ref<Token> Token);

/// <summary>That a method's body mentions another method.</summary>
[Fact(Combine.Any)] public readonly partial record struct Mentions(Ref<Method> From, Ref<Method> To);

/// <summary>A method that could run. Whatever a body mentions counts, and every method that replaces such a one.</summary>
[Fact(Combine.Any)] public readonly partial record struct Possible(Ref<Method> Method);

/// <summary>
/// Finds, for every body, where its instructions begin and what they refer to, and then the methods that could run at all.
/// </summary>
[Stage(
    Reads = [typeof(byte), typeof(Opcode), typeof(Number), typeof(Format), typeof(Method), typeof(Replacement), typeof(Body), typeof(Token)],
    Rules = [typeof(Reaching)])]
public static class Outline
{
    [Rule]
    static Facts<Within> BytesOfBodies(Table<Body> bodies) =>
        from body in bodies.Rows from at in body.Code.Rows select new Within(at, body);

    // Every byte is read as if an instruction began there. Only some of them are, but they need each other to say which.
    [Rule]
    static Facts<Meaning> Meanings(Table<Body> bodies) =>
        from body in bodies.Rows
        from at in body.Code.Rows
        let second = body.Code.At((body.Code.IndexOf(at) ?? 0) + 1)
        let opcode = at.Value != 0xFE ? body.Format.Short.At(at.Value) : second is { } next ? body.Format.Long.At(next.Value) : null
        from known in opcode
        where known.Size != 0
        select new Meaning(at, known);

    [Rule]
    static Facts<Following> Next(Table<Body> bodies) =>
        from body in bodies.Rows
        from at in body.Code.Rows
        from opcode in at.Meaning
        let place = body.Code.IndexOf(at) ?? 0
        let targets = opcode.Operand == OperandKind.Targets ? IL.Int32(body.Code, place + 1) & 0xFFFFFF : 0
        from next in body.Code.At(place + opcode.Size + 4 * targets)
        select new Following(at, next);

    [Rule]
    static Facts<Opening> First(Table<Body> bodies) =>
        from body in bodies.Rows from at in body.Code.At(0) select new Opening(at);

    [Rule]
    static Facts<Instruction> Instructions(Table<byte> bytes) =>
        from at in bytes.Follow(at => at.Opening, at => at.Following) select new Instruction(at);

    [Rule]
    static Facts<Operand> Operands(Table<Body> bodies) =>
        from body in bodies.Rows
        from at in body.Code.Rows
        where at.Instruction
        from opcode in at.Meaning
        where opcode.Operand != OperandKind.None
        select new Operand(at, IL.OperandOf(body.Code, (body.Code.IndexOf(at) ?? 0) + opcode.Size, opcode.Operand));

    [Rule]
    static Facts<Refers> Tokens(Table<Body> bodies, Table<Token> tokens) =>
        from body in bodies.Rows
        from at in body.Code.Rows
        from opcode in at.Meaning
        where at.Instruction && opcode.Operand == OperandKind.Token
        join token in tokens.Rows on new { body.Module, Value = at.Operand ?? 0 } equals new { token.Module, token.Value }
        select new Refers(at, token);

    [Rule]
    static Facts<Mentions> MethodsMentioned(Table<Refers> refers) =>
        from one in refers
        from body in one.At.Within
        from method in one.Token.Method
        select new Mentions(body.Method, method);
}

[Repeat(BoundedBy = "call depth")]
static class Reaching
{
    [Rule] static Facts<Possible> Roots(Table<Method> methods) =>
        from method in methods.Rows where method.IsRoot select new Possible(method);

    [Rule] static Facts<Possible> Mentioned(Table<Mentions> mentions) =>
        from one in mentions where one.From.Possible select new Possible(one.To);

    [Rule] static Facts<Possible> Replacing(Table<Replacement> replacements) =>
        from one in replacements where one.Slot.Possible select new Possible(one.Target);
}

/// <summary>Reading IL's numbers, which have their lowest byte first.</summary>
static class IL
{
    static int Byte(Range<byte> code, int place) => code.At(place) is { } at ? at.Value : 0;

    public static int Int32(Range<byte> code, int place) =>
        Byte(code, place) | Byte(code, place + 1) << 8 | Byte(code, place + 2) << 16 | Byte(code, place + 3) << 24;

    /// <param name="end">The place after the instruction, or for a switch after the number of its targets.</param>
    public static int OperandOf(Range<byte> code, int end, OperandKind kind) => kind switch
    {
        OperandKind.One => Byte(code, end - 1),
        OperandKind.NearTarget => (sbyte)Byte(code, end - 1),
        OperandKind.Two => Byte(code, end - 2) | Byte(code, end - 1) << 8,
        _ => Int32(code, end - 4),
    };
}
