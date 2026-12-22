using Canopy;

namespace IL2Native.Front;

/// <summary>An instruction of a method that could run.</summary>
[Fact(Combine.Any)] public readonly partial record struct Imported(Ref<byte> At);

/// <summary>Where an instruction may jump to.</summary>
[Fact(Combine.Any)] public readonly partial record struct Jumps(Ref<byte> From, Ref<byte> To);

/// <summary>An instruction that begins a block. Blocks are named by it.</summary>
[Fact(Combine.Any)] public readonly partial record struct Leader(Ref<byte> At);

/// <summary>An instruction that begins a handler, and whether the exception is on the stack then.</summary>
[Fact(Combine.Only)] public readonly partial record struct Handler(Ref<byte> At, bool HasException);

/// <summary>How many blocks begin at or before a byte.</summary>
[Fact(Combine.Only)] public readonly partial record struct Ordinal(Ref<byte> At, int Blocks);

[Fact(Combine.Only)] public readonly partial record struct InBlock(Ref<byte> At, Ref<byte> Block);

public readonly record struct Effect(int Pops, int Pushes);

[Fact(Combine.Only)] public readonly partial record struct Effects(Ref<byte> At, Effect Value);

/// <summary>What the instructions before one add to the stack, counted through the whole program.</summary>
[Fact(Combine.Only)] public readonly partial record struct Height(Ref<byte> At, int Values);

/// <summary>What a whole block adds to the stack.</summary>
[Fact(Combine.Sum)] public readonly partial record struct Growth(Ref<byte> Block, int Values);

/// <summary>That one block may follow another, and whether the stack is empty then.</summary>
[Fact(Combine.Any)] public readonly partial record struct Edge(Ref<byte> From, bool IsEmpty, Ref<byte> To);

/// <summary>How much is on the stack when a block begins. Blocks that nothing leads to have none.</summary>
[Fact(Combine.Only)] public readonly partial record struct Depth(Ref<byte> Block, int Values);

/// <summary>
/// Variables of a method that are not values: something has their address, or they are used in more than one block of a method
/// with handlers, which may begin at any time. Variables have the numbers below zero.
/// </summary>
[Fact(Combine.Union)] public readonly partial record struct Exposed(Ref<Body> Body, int Slot);

/// <summary>A variable's use, by the instruction and its number.</summary>
[Fact(Combine.Only)] public readonly partial record struct Variable(Ref<byte> At, int Slot);

/// <summary>
/// A place that an instruction reads or writes: one on the stack, from zero, or a variable, below zero. An instruction reads before
/// it writes.
/// </summary>
/// <param name="Index">Which of the values it takes or gives this is.</param>
[Fact(Combine.Any)] public readonly partial record struct Access(Ref<byte> Block, int Slot, Ref<byte> At, bool IsWrite, int Index);

/// <summary>How many writes come before an access, in the order of blocks, places and instructions.</summary>
[Fact(Combine.Only)] public readonly partial record struct WritesBefore(Ref<Access> Access, int Count);

/// <summary>
/// A value: what an instruction writes to a place, or what a block needs in a place from the blocks before it, which is the block's
/// parameter.
/// </summary>
/// <param name="At">The instruction, or the block's first one.</param>
[Fact(Combine.Any)] public readonly partial record struct Value(Ref<byte> At, bool IsParameter, int Slot);

/// <summary>The places a block writes.</summary>
[Fact(Combine.Union)] public readonly partial record struct Writes(Ref<byte> Block, int Slot);

/// <summary>The last write of a place in a block.</summary>
[Fact(Combine.Max)] public readonly partial record struct LastWrite(Ref<byte> Block, int Slot, Ref<byte> At);

/// <summary>The write whose value a read gets, if it is in the same block.</summary>
[Fact(Combine.Only)] public readonly partial record struct Found(Ref<Access> Read, Ref<Access> Write);

/// <summary>A place whose value a block needs from the blocks before it.</summary>
[Fact(Combine.Any)] public readonly partial record struct Needs(Ref<byte> Block, int Slot);

/// <summary>What an instruction reads, as it is before looking through copies.</summary>
[Fact(Combine.Only)] public readonly partial record struct Taken(Ref<Access> Read, Ref<Value> Value);

/// <summary>That an instruction only passes a value on.</summary>
[Fact(Combine.Only)] public readonly partial record struct CopyOf(Ref<Value> Copy, Ref<Value> Of);

/// <summary>The value that a copy is of, however often it was copied.</summary>
[Fact(Combine.Only)] public readonly partial record struct Root(Ref<Value> Value, Ref<Value> Of);

/// <summary>What a parameter gets from a block before it.</summary>
[Fact(Combine.Any)] public readonly partial record struct Given(Ref<Value> To, Ref<Value> From);

/// <summary>
/// What an instruction wrote that a parameter can have, or a caller gave. If that is always the same the parameter is only another
/// name for it. If there are more, the set is unknown and the parameter is a value of its own.
/// </summary>
[Fact(Combine.Union, Limit = 1)] public readonly partial record struct Always(Ref<Value> Parameter, Ref<Value> Value);

/// <summary>The value that everything which has this one uses in its place.</summary>
[Fact(Combine.Only)] public readonly partial record struct Final(Ref<Value> Value, Ref<Value> Of);

/// <summary>What an instruction takes from the stack: its operands in SSA form.</summary>
[Fact(Combine.Only)] public readonly partial record struct Argument(Ref<byte> At, int Index, Ref<Value> Value);

/// <summary>What a parameter that is a value of its own gets from the blocks before it.</summary>
[Fact(Combine.Any)] public readonly partial record struct Incoming(Ref<Value> Parameter, Ref<Value> Value);

[Fact(Combine.Max)] public readonly partial record struct Kind(Ref<Value> Value, StackKind Is);

/// <summary>Turns the IL of every method that could run into values and what uses them.</summary>
[Stage(
    Reads = [
        typeof(byte), typeof(Opcode), typeof(Number), typeof(Format), typeof(Method), typeof(Body), typeof(Clause), typeof(Token),
        typeof(Within), typeof(Meaning), typeof(Following), typeof(Opening), typeof(Instruction), typeof(Operand), typeof(Refers), typeof(Possible)],
    Rules = [typeof(Depths), typeof(Needing), typeof(Passing), typeof(Kinds)])]
public static class Import
{
    // Blocks.

    [Rule]
    static Facts<Imported> InstructionsOfPossible(Table<byte> bytes) =>
        from at in bytes.Rows
        where at.Instruction
        from body in at.Within
        where body.Method.Possible
        select new Imported(at);

    [Rule]
    static Facts<Jumps> Targets(Table<Body> bodies) =>
        from body in bodies.Rows
        from at in body.Code.Rows
        from opcode in at.Meaning
        where at.Imported && opcode.Operand is OperandKind.NearTarget or OperandKind.FarTarget
        from target in body.Code.At((body.Code.IndexOf(at) ?? 0) + opcode.Size + (at.Operand ?? 0))
        select new Jumps(at, target);

    [Rule]
    static Facts<Jumps> SwitchTargets(Table<Body> bodies) =>
        from body in bodies.Rows
        from at in body.Code.Rows
        from opcode in at.Meaning
        where at.Imported && opcode.Operand == OperandKind.Targets
        let first = (body.Code.IndexOf(at) ?? 0) + opcode.Size
        let size = 4 * (at.Operand ?? 0)
        from entry in body.Code.Part(first, size).Rows
        let place = body.Code.IndexOf(entry) ?? 0
        where ((place - first) & 3) == 0
        from target in body.Code.At(first + size + IL.Int32(body.Code, place))
        select new Jumps(at, target);

    [Rule] static Facts<Leader> AfterJumps(Table<Jumps> jumps) => from jump in jumps select new Leader(jump.To);

    [Rule]
    static Facts<Leader> AfterControl(Table<byte> bytes) =>
        from at in bytes.Rows
        from opcode in at.Meaning
        where at.Imported && opcode.Control != Control.Next
        from next in at.Following
        select new Leader(next);

    [Rule]
    static Facts<Handler> Handlers(Table<Body> bodies) =>
        from body in bodies.Rows
        where body.Method.Possible
        from clause in body.Clauses
        from at in body.Code.At(clause.Start)
        select new Handler(at, clause.HasException);

    [Rule]
    static Facts<Leader> OpeningsAndHandlers(Table<byte> bytes) =>
        from at in bytes.Rows where at.Imported && (at.Opening || at.Handler is not null) select new Leader(at);

    [Rule]
    static Facts<Ordinal> CountBlocks(Table<byte> bytes) =>
        from one in (from at in bytes.Rows orderby at select at).RunningTotal(at => at.Leader ? 1 : 0)
        select new Ordinal(one.Row, (int)one.Before + (one.Row.Leader ? 1 : 0));

    [Rule]
    static Facts<InBlock> Blocks(Table<byte> bytes, Table<Leader> leaders) =>
        from at in bytes.Rows
        where at.Imported
        join leader in leaders on at.Ordinal equals leader.At.Ordinal
        select new InBlock(at, leader.At);

    // The stack.

    [Rule]
    static Facts<Effects> WhatInstructionsDo(Table<byte> bytes) =>
        from at in bytes.Rows
        where at.Imported
        from opcode in at.Meaning
        from body in at.Within
        select new Effects(at, EffectOf(opcode, body, at));

    static Effect EffectOf(Ref<Opcode> opcode, Ref<Body> body, Ref<byte> at)
    {
        var pops = opcode.Pops;
        var pushes = opcode.Pushes;
        if (opcode.Control == Control.Return && body.Returns) pops = 1;
        if (at.Refers is { } token)
        {
            if (opcode.Special == Special.Call)
            {
                pops += token.Arguments;
                pushes = token.Kind == StackKind.None ? 0 : 1;
            }

            // The new object is not taken from the stack.
            if (opcode.Special == Special.Create) pops = token.Arguments - 1;
        }

        return new(pops, pushes);
    }

    [Rule]
    static Facts<Height> Heights(Table<byte> bytes) =>
        from one in (from at in bytes.Rows orderby at select at).RunningTotal(at => at.Effects is { } effect ? effect.Pushes - effect.Pops : 0)
        select new Height(one.Row, (int)one.Before);

    [Rule]
    static Facts<Growth> GrowthOfBlocks(Table<byte> bytes) =>
        from at in bytes.Rows
        from block in at.InBlock
        from effect in at.Effects
        select new Growth(block, effect.Pushes - effect.Pops);

    [Rule]
    static Facts<Edge> JumpEdges(Table<Jumps> jumps) =>
        from jump in jumps
        from block in jump.From.InBlock
        from opcode in jump.From.Meaning
        select new Edge(block, opcode.Control == Control.Leave, jump.To);

    [Rule]
    static Facts<Edge> EdgesToNext(Table<byte> bytes) =>
        from at in bytes.Rows
        from block in at.InBlock
        from opcode in at.Meaning
        where opcode.Control is Control.Next or Control.Either
        from next in at.Following
        where next.Leader
        select new Edge(block, false, next);

    // Variables.

    [Rule]
    static Facts<Variable> Variables(Table<byte> bytes) =>
        from at in bytes.Rows
        where at.Imported
        from opcode in at.Meaning
        let number = opcode.Slot >= 0 ? opcode.Slot : at.Operand ?? 0
        where opcode.Special is Special.Load or Special.Store or Special.Address or Special.LoadArgument or Special.StoreArgument or Special.ArgumentAddress
        select new Variable(at, -1 - 2 * number - (opcode.Special is Special.Load or Special.Store or Special.Address ? 0 : 1));

    [Rule]
    static Facts<Exposed> WithAddress(Table<byte> bytes) =>
        from at in bytes.Rows
        from slot in at.Variable
        from opcode in at.Meaning
        where opcode.Special is Special.Address or Special.ArgumentAddress
        from body in at.Within
        select new Exposed(body, slot);

    [Rule]
    static Facts<Exposed> AcrossHandlers(Table<byte> bytes) =>
        from at in bytes.Rows
        from slot in at.Variable
        from block in at.InBlock
        from body in at.Within
        where body.Clauses.Count > 0
        group block by new { Body = body, Slot = slot } into uses
        where uses.Min(block => block) != uses.Max(block => block)
        select new Exposed(uses.Key.Body, uses.Key.Slot);

    // Reads and writes.

    [Rule]
    static Facts<Access> Pops(Table<byte> bytes) =>
        from at in bytes.Rows
        from block in at.InBlock
        from depth in block.Depth
        from effect in at.Effects
        from body in at.Within
        let bottom = depth + (at.Height ?? 0) - (block.Height ?? 0) - effect.Pops
        from number in body.Format.Numbers.Part(0, effect.Pops)
        select new Access(block, bottom + number.Value, at, false, number.Value);

    [Rule]
    static Facts<Access> Pushes(Table<byte> bytes) =>
        from at in bytes.Rows
        from block in at.InBlock
        from depth in block.Depth
        from effect in at.Effects
        from body in at.Within
        let bottom = depth + (at.Height ?? 0) - (block.Height ?? 0) - effect.Pops
        from number in body.Format.Numbers.Part(0, effect.Pushes)
        select new Access(block, bottom + number.Value, at, true, number.Value);

    [Rule]
    static Facts<Access> OfVariables(Table<byte> bytes) =>
        from at in bytes.Rows
        from slot in at.Variable
        from block in at.InBlock
        where block.Depth is not null
        from body in at.Within
        from opcode in at.Meaning
        where !body.Exposed.Contains(slot) && opcode.Special is Special.Load or Special.Store or Special.LoadArgument or Special.StoreArgument
        select new Access(block, slot, at, opcode.Special is Special.Store or Special.StoreArgument, 0);

    // Values.

    [Rule]
    static Facts<Value> Written(Table<Access> accesses) =>
        from access in accesses where access.IsWrite select new Value(access.At, false, access.Slot);

    [Rule]
    static Facts<Value> Parameters(Table<Needs> needs) =>
        from one in needs select new Value(one.Block, true, one.Slot);

    [Rule]
    static Facts<Writes> WritesOfBlocks(Table<Access> accesses) =>
        from access in accesses where access.IsWrite select new Writes(access.Block, access.Slot);

    [Rule]
    static Facts<LastWrite> LastWrites(Table<Access> accesses) =>
        from access in accesses where access.IsWrite select new LastWrite(access.Block, access.Slot, access.At);

    // An instruction reads before it writes, so the last write before a read is the one that so many writes come before.
    [Rule]
    static Facts<WritesBefore> InOrder(Table<Access> accesses) =>
        from one in (from access in accesses.Rows orderby access.Block, access.Slot, access.At, access.IsWrite, access.Index select access)
            .RunningTotal(access => access.IsWrite ? 1 : 0)
        select new WritesBefore(one.Row, (int)one.Before);

    [Rule]
    static Facts<Found> FoundInBlock(Table<Access> accesses) =>
        from read in accesses.Rows
        where !read.IsWrite
        join write in from access in accesses.Rows where access.IsWrite select access on (read.WritesBefore ?? 0) - 1 equals write.WritesBefore ?? 0
        where write.Block == read.Block && write.Slot == read.Slot
        select new Found(read, write);

    [Rule]
    static Facts<Taken> FromBlock(Table<Access> accesses, Table<Value> values) =>
        from read in accesses.Rows
        from write in read.Found
        join value in values.Rows on new { write.At, write.Slot, IsParameter = false } equals new { value.At, value.Slot, value.IsParameter }
        select new Taken(read, value);

    [Rule]
    static Facts<Taken> FromParameters(Table<Access> accesses, Table<Value> values) =>
        from read in accesses.Rows
        where !read.IsWrite && read.Found is null
        join value in values.Rows on new { At = read.Block, read.Slot, IsParameter = true } equals new { value.At, value.Slot, value.IsParameter }
        select new Taken(read, value);

    // Loads, stores and dup only pass on the one value that they read.
    [Rule]
    static Facts<CopyOf> Copies(Table<Value> values, Table<Access> accesses) =>
        from value in values.Rows
        where !value.IsParameter
        from opcode in value.At.Meaning
        where opcode.Special is Special.Copy or Special.Load or Special.Store or Special.LoadArgument or Special.StoreArgument
        join read in from access in accesses.Rows where !access.IsWrite select access on value.At equals read.At
        from of in read.Taken
        select new CopyOf(value, of);

    [Rule]
    static Facts<Root> Roots(Table<Value> values) =>
        from chain in values.Follow(value => value.CopyOf) select new Root(chain.Row, chain.End);

    [Rule]
    static Facts<Given> FromWrites(Table<Edge> edges, Table<Needs> needs, Table<LastWrite> writes, Table<Value> values) =>
        from edge in edges
        join need in needs on edge.To equals need.Block
        join last in writes on new { Block = edge.From, need.Slot } equals new { last.Block, last.Slot }
        join to in values.Rows on new { At = edge.To, need.Slot, IsParameter = true } equals new { to.At, to.Slot, to.IsParameter }
        join from_ in values.Rows on new { last.At, last.Slot, IsParameter = false } equals new { from_.At, from_.Slot, from_.IsParameter }
        select new Given(to, from_.Root ?? from_);

    [Rule]
    static Facts<Given> FromOwnParameters(Table<Edge> edges, Table<Needs> needs, Table<Value> values) =>
        from edge in edges
        join need in needs on edge.To equals need.Block
        where !edge.From.Writes.Contains(need.Slot)
        join to in values.Rows on new { At = edge.To, need.Slot, IsParameter = true } equals new { to.At, to.Slot, to.IsParameter }
        join from_ in values.Rows on new { At = edge.From, need.Slot, IsParameter = true } equals new { from_.At, from_.Slot, from_.IsParameter }
        select new Given(to, from_);

    // Results.

    // Looks through copies, and through parameters that always have the same value.
    [Rule]
    static Facts<Final> ThroughCopies(Table<Value> values) =>
        from value in values.Rows
        from root in value.Root
        where !root.IsParameter || root.Always.IsUnknown
        select new Final(value, root);

    [Rule]
    static Facts<Final> ThroughParameters(Table<Value> values) =>
        from value in values.Rows
        from root in value.Root
        where root.IsParameter && !root.Always.IsUnknown
        from one in root.Always
        select new Final(value, one);

    [Rule]
    static Facts<Argument> Arguments(Table<Access> accesses) =>
        from read in accesses.Rows
        where read.Slot >= 0
        from opcode in read.At.Meaning
        where opcode.Special is not (Special.Copy or Special.Store or Special.StoreArgument)
        from value in read.Taken
        from final in value.Final
        select new Argument(read.At, read.Index, final);

    [Rule]
    static Facts<Incoming> IntoParameters(Table<Given> given) =>
        from one in given
        where one.To.Always.IsUnknown
        from final in one.From.Final
        select new Incoming(one.To, final);
}

/// <summary>How much is on the stack where each block begins. Whatever leads there must leave the same.</summary>
[Repeat(BoundedBy = "the longest way through a method's blocks")]
static class Depths
{
    [Rule] static Facts<Depth> AtOpening(Table<byte> bytes) =>
        from at in bytes.Rows where at.Imported && at.Opening select new Depth(at, 0);

    [Rule] static Facts<Depth> AtHandler(Table<byte> bytes) =>
        from at in bytes.Rows from hasException in at.Handler select new Depth(at, hasException ? 1 : 0);

    [Rule] static Facts<Depth> Empty(Table<Edge> edges) =>
        from edge in edges where edge.IsEmpty from depth in edge.From.Depth select new Depth(edge.To, 0);

    [Rule] static Facts<Depth> After(Table<Edge> edges) =>
        from edge in edges where !edge.IsEmpty from depth in edge.From.Depth select new Depth(edge.To, depth + edge.From.Growth);
}

/// <summary>Which places each block needs from those before it: what it reads before it writes it, and what the next ones need.</summary>
[Repeat(BoundedBy = "the longest way through a method's blocks")]
static class Needing
{
    [Rule] static Facts<Needs> Read(Table<Access> accesses) =>
        from read in accesses.Rows where !read.IsWrite && read.Found is null select new Needs(read.Block, read.Slot);

    [Rule] static Facts<Needs> Later(Table<Needs> needs, Table<Edge> edges) =>
        from need in needs
        join edge in edges on need.Block equals edge.To
        where edge.From.Depth is not null && !edge.From.Writes.Contains(need.Slot)
        select new Needs(edge.From, need.Slot);
}

/// <summary>
/// Finds the parameters that always have one value, whichever way leads to them.
/// </summary>
[Repeat(BoundedBy = "the longest way through a method's blocks")]
static class Passing
{
    [Rule] static Facts<Always> FromValue(Table<Given> given) =>
        from one in given where !one.From.IsParameter select new Always(one.To, one.From);

    // What a method or a handler begins with is not given by any block.
    [Rule] static Facts<Always> FromCaller(Table<Value> values) =>
        from value in values.Rows where value.IsParameter && (value.At.Opening || value.At.Handler is not null) select new Always(value, value);

    [Rule] static Facts<Always> FromParameter(Table<Given> given) =>
        from one in given where one.From.IsParameter from value in one.From.Always select new Always(one.To, value);
}

/// <summary>What kind each value has. Where several come together it is the widest.</summary>
[Repeat(BoundedBy = "the longest chain of arithmetic")]
static class Kinds
{
    [Rule] static Facts<Kind> OfInstruction(Table<Value> values) =>
        from value in values.Rows
        where !value.IsParameter
        from opcode in value.At.Meaning
        where opcode.Result != StackKind.None
        select new Kind(value, opcode.Result);

    [Rule] static Facts<Kind> OfMember(Table<Value> values) =>
        from value in values.Rows
        where !value.IsParameter
        from opcode in value.At.Meaning
        where opcode.Special is Special.Call or Special.Member
        from token in value.At.Refers
        select new Kind(value, token.Kind);

    [Rule] static Facts<Kind> OfArithmetic(Table<Value> values, Table<Argument> arguments) =>
        from argument in arguments
        from opcode in argument.At.Meaning
        where opcode.Special == Special.Arithmetic
        join value in values.Rows on argument.At equals value.At
        where !value.IsParameter
        from kind in argument.Value.Kind
        select new Kind(value, kind);

    [Rule] static Facts<Kind> OfParameter(Table<Incoming> incoming) =>
        from one in incoming from kind in one.Value.Kind select new Kind(one.Parameter, kind);
}

/// <summary>Finds what every method that could run does: its values, what uses them, and how its blocks follow each other.</summary>
[Pipeline(
    Inputs = [
        typeof(byte), typeof(Opcode), typeof(Number), typeof(Format), typeof(Method), typeof(Replacement), typeof(Body), typeof(Clause), typeof(Token)],
    Stages = [typeof(Outline), typeof(Import)],
    Outputs = [typeof(Possible), typeof(Edge), typeof(Depth), typeof(Value), typeof(Argument), typeof(Incoming), typeof(Kind)])]
public static partial class FrontEnd;
