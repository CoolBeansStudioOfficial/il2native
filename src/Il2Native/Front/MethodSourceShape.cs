using System.Buffers.Binary;
using System.Collections.Immutable;
using Internal.IL;
using Internal.TypeSystem;
using Internal.TypeSystem.Ecma;

namespace Il2Native.IL.Types;

internal enum TransferKind : byte { Jump, WhenTrue, WhenFalse, Compare, Switch, Exit }

internal enum ConditionalInputKind : byte { None, Call, Box }

internal readonly record struct ControlTransfer(TransferKind Kind, ConditionalInputKind InputKind, int End, int Previous,
    int TargetStart, int TargetCount, int InputToken);

internal enum VariableUseKind : byte { ReadArgument, WriteArgument, AddressArgument, ReadLocal, WriteLocal, AddressLocal }

internal readonly record struct VariableUse(int Offset, ushort Index, VariableUseKind Kind)
{
    internal bool IsLocal => Kind >= VariableUseKind.ReadLocal;
    internal bool IsRead => Kind is VariableUseKind.ReadArgument or VariableUseKind.ReadLocal;
    internal bool IsAddress => Kind is VariableUseKind.AddressArgument or VariableUseKind.AddressLocal;
}

internal enum FinallyTailKind : byte { Other, EndFinally, CallThenEndFinally }
internal readonly record struct FinallyTail(FinallyTailKind Kind, bool HasConstraint, int ConstraintToken, int CallToken);

// Lexical cost and storage shape only. The planner owns guard and inlining decisions.
internal readonly record struct GuardCandidateSource(int ByteCount, bool AggressiveInlining, bool ReadsReadonlyStatic);
internal enum SimpleBodyKind : byte { Missing, WithRegions, ReturnOnly, Other }

/// <summary>Lexical control transfers, exception regions and storage-use facts decoded without build or reach facts.
/// Targets preserve switch case order and duplicates. Storage uses are in IL order; reads are needed for filters.</summary>
internal sealed class MethodSourceShape(ReadOnlyMemory<byte> bytes, ImmutableArray<ControlTransfer> transfers,
    ImmutableArray<int> targets, ImmutableArray<VariableUse> variableUses, ImmutableArray<ILExceptionRegion> exceptionRegions,
    ImmutableArray<FinallyTail> finallyTails, bool hasFilters)
{
    internal ReadOnlyMemory<byte> Bytes { get; } = bytes;
    internal ImmutableArray<ControlTransfer> Transfers { get; } = transfers;
    internal ImmutableArray<VariableUse> VariableUses { get; } = variableUses;
    internal ImmutableArray<ILExceptionRegion> ExceptionRegions { get; } = exceptionRegions;
    internal bool HasFilters { get; } = hasFilters;
    internal FinallyTail FinallyAt(int region) => finallyTails.IsDefaultOrEmpty ? default : finallyTails[region];
    internal ReadOnlySpan<int> Targets(ControlTransfer row) => targets.AsSpan(row.TargetStart, row.TargetCount);

    // This describes the exact lexical body only; a call may still
    // require type initialization or have other semantic obligations.
    internal static int? ReadSimpleIntReturn(EcmaMethod method) =>
        EcmaMethodIL.Create(method) is { } body ? ReadSimpleIntReturn(body.GetILBytes()) : null;

    internal static int? ReadSimpleIntReturn(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length == 2 && bytes[1] == (byte)ILOpcode.ret &&
            bytes[0] is >= (byte)ILOpcode.ldc_i4_m1 and <= (byte)ILOpcode.ldc_i4_8)
            return bytes[0] - (byte)ILOpcode.ldc_i4_0;
        if (bytes.Length == 3 && bytes[0] == (byte)ILOpcode.ldc_i4_s && bytes[2] == (byte)ILOpcode.ret)
            return (sbyte)bytes[1];
        return null;
    }

    internal GuardCandidateSource? GuardCandidate(MethodIL body)
    {
        var source = body is InstantiatedMethodIL bound ? bound.GetMethodILDefinition() : body;
        if (source is not EcmaMethodIL definition) return null;

        var bytes = Bytes.Span;
        bool readsReadonlyStatic = false;
        if (definition.OwningMethod.Signature.IsStatic &&
            definition.OwningMethod.GetName().StartsWith("get_", StringComparison.Ordinal) &&
            ExceptionRegions.IsEmpty &&
            bytes is [(byte)ILOpcode.ldsfld, _, _, _, _, (byte)ILOpcode.ret])
        {
            var token = BinaryPrimitives.ReadInt32LittleEndian(bytes[1..]);
            readsReadonlyStatic = definition.GetObject(token) is FieldDesc { IsInitOnly: true, IsThreadStatic: false };
        }
        return new(bytes.Length, definition.OwningMethod.IsAggressiveInlining, readsReadonlyStatic);
    }

    internal static MethodSourceShape Read(MethodIL method) => Read(method.GetILBytes(), [.. method.GetExceptionRegions()]);

    internal static MethodSourceShape Read(ReadOnlyMemory<byte> bytes, ImmutableArray<ILExceptionRegion> regions = default)
    {
        if (regions.IsDefault) regions = [];
        bool hasFilters = regions.Any(static region => region.Kind == ILExceptionRegionKind.Filter);
        var reader = new ILReader(bytes.Span);
        var transfers = ImmutableArray.CreateBuilder<ControlTransfer>();
        ImmutableArray<int>.Builder? targets = null;
        ImmutableArray<VariableUse>.Builder? uses = null;
        int previous = -1;
        ILOpcode previousOpcode = default;
        while (reader.HasNext)
        {
            int offset = reader.Offset;
            var op = reader.ReadILOpcode();
            int start = targets?.Count ?? 0;
            TransferKind kind;
            if (op is >= ILOpcode.br_s and <= ILOpcode.blt_un or ILOpcode.leave or ILOpcode.leave_s)
            {
                (targets ??= ImmutableArray.CreateBuilder<int>()).Add(reader.ReadBranchDestination(op));
                kind = op switch
                {
                    ILOpcode.br or ILOpcode.br_s or ILOpcode.leave or ILOpcode.leave_s => TransferKind.Jump,
                    ILOpcode.brtrue or ILOpcode.brtrue_s => TransferKind.WhenTrue,
                    ILOpcode.brfalse or ILOpcode.brfalse_s => TransferKind.WhenFalse,
                    _ => TransferKind.Compare,
                };
            }
            else if (op == ILOpcode.switch_)
            {
                uint count = reader.ReadILUInt32();
                if (count > (uint)((reader.Size - reader.Offset) / sizeof(int)))
                    throw new InvalidProgramException($"truncated switch at IL_{offset:x4}");
                int next = reader.Offset + (int)count * sizeof(int);
                if (count > 0)
                {
                    targets ??= ImmutableArray.CreateBuilder<int>();
                    for (uint n = 0; n < count; n++) targets.Add(next + (int)reader.ReadILUInt32());
                }
                kind = TransferKind.Switch;
            }
            else
            {
                // Keep common non-storage opcodes on the decoder's fast path.
                if (op is >= ILOpcode.ldarg_0 and <= ILOpcode.stloc_s or >= ILOpcode.ldarg and <= ILOpcode.stloc)
                {
                    var use = ReadVariableUse(op, offset, ref reader);
                    if (hasFilters || !use.IsRead) (uses ??= ImmutableArray.CreateBuilder<VariableUse>()).Add(use);
                }
                else reader.Skip(op);
                if (op is not (ILOpcode.ret or ILOpcode.throw_ or ILOpcode.rethrow or ILOpcode.endfinally or ILOpcode.endfilter or ILOpcode.jmp))
                {
                    previous = offset;
                    previousOpcode = op;
                    continue;
                }
                kind = TransferKind.Exit;
            }

            var input = kind is TransferKind.WhenTrue or TransferKind.WhenFalse
                ? previousOpcode switch { ILOpcode.call => ConditionalInputKind.Call, ILOpcode.box => ConditionalInputKind.Box, _ => ConditionalInputKind.None }
                : ConditionalInputKind.None;
            // Both candidate opcodes have one opcode byte and a four-byte metadata token.
            // Later analysis binds that token and decides whether the branch can fold.
            int token = input == ConditionalInputKind.None ? 0 : BinaryPrimitives.ReadInt32LittleEndian(bytes.Span[(previous + 1)..]);
            transfers.Add(new(kind, input, reader.Offset, previous, start, (targets?.Count ?? 0) - start, token));
            previous = offset;
            previousOpcode = op;
        }
        return new(bytes, transfers.ToImmutable(), targets?.ToImmutable() ?? [], uses?.ToImmutable() ?? [], regions,
            ReadFinallyTails(bytes.Span, regions), hasFilters);
    }

    /// <summary>A lexical summary, not a decision to omit the method or its call.</summary>
    internal static SimpleBodyKind ClassifySimpleBody(EcmaMethod method)
    {
        var body = EcmaMethodIL.Create(method);
        if (body is null) return SimpleBodyKind.Missing;
        if (body.GetExceptionRegions().Length != 0) return SimpleBodyKind.WithRegions;
        return body.GetILBytes() is [(byte)ILOpcode.ret] ? SimpleBodyKind.ReturnOnly : SimpleBodyKind.Other;
    }

    static ImmutableArray<FinallyTail> ReadFinallyTails(ReadOnlySpan<byte> bytes, ImmutableArray<ILExceptionRegion> regions)
    {
        ImmutableArray<FinallyTail>.Builder? tails = null;
        for (int i = 0; i < regions.Length; i++)
        {
            var r = regions[i];
            if (r.Kind != ILExceptionRegionKind.Finally) continue;
            if ((uint)r.HandlerOffset > (uint)bytes.Length || (uint)r.HandlerLength > (uint)(bytes.Length - r.HandlerOffset))
                continue;
            var tail = ReadFinallyTail(bytes.Slice(r.HandlerOffset, r.HandlerLength));
            if (tail.Kind == FinallyTailKind.Other) continue;
            if (tails is null) tails = ImmutableArray.CreateBuilder<FinallyTail>(regions.Length);
            if (tails.Count == 0) tails.Count = regions.Length;
            tails[i] = tail;
        }
        return tails?.MoveToImmutable() ?? [];
    }

    static FinallyTail ReadFinallyTail(ReadOnlySpan<byte> handler)
    {
        var reader = new ILReader(handler);
        if (!ReadOpcode(handler, ref reader, out var op)) return default;
        if (op == ILOpcode.endfinally) return !reader.HasNext ? new(FinallyTailKind.EndFinally, false, 0, 0) : default;
        if (op is not (ILOpcode.ldloca_s or ILOpcode.ldloca)) return default;
        reader.Skip(op);
        if (!ReadOpcode(handler, ref reader, out op)) return default;
        bool constrained = op == ILOpcode.constrained;
        int constraint = 0;
        if (constrained)
        {
            if (reader.Size - reader.Offset < sizeof(int)) return default;
            constraint = reader.ReadILToken();
            if (!ReadOpcode(handler, ref reader, out op)) return default;
        }
        if (op != ILOpcode.call && !(op == ILOpcode.callvirt && constrained)) return default;
        if (reader.Size - reader.Offset < sizeof(int)) return default;
        int call = reader.ReadILToken();
        return ReadOpcode(handler, ref reader, out op) && op == ILOpcode.endfinally && !reader.HasNext
            ? new(FinallyTailKind.CallThenEndFinally, constrained, constraint, call) : default;

        static bool ReadOpcode(ReadOnlySpan<byte> bytes, ref ILReader r, out ILOpcode opcode)
        {
            if (!r.HasNext || (bytes[r.Offset] == (byte)ILOpcode.prefix1 && r.Size - r.Offset < 2))
            {
                opcode = default;
                return false;
            }
            opcode = r.ReadILOpcode();
            return true;
        }
    }

    static VariableUse ReadVariableUse(ILOpcode op, int offset, ref ILReader reader)
    {
        ushort index;
        VariableUseKind kind;
        switch (op)
        {
            case >= ILOpcode.ldarg_0 and <= ILOpcode.ldarg_3:
                index = (ushort)(op - ILOpcode.ldarg_0); kind = VariableUseKind.ReadArgument; break;
            case >= ILOpcode.ldloc_0 and <= ILOpcode.ldloc_3:
                index = (ushort)(op - ILOpcode.ldloc_0); kind = VariableUseKind.ReadLocal; break;
            case >= ILOpcode.stloc_0 and <= ILOpcode.stloc_3:
                index = (ushort)(op - ILOpcode.stloc_0); kind = VariableUseKind.WriteLocal; break;
            case ILOpcode.ldarg_s or ILOpcode.ldarg:
                index = op == ILOpcode.ldarg_s ? reader.ReadILByte() : reader.ReadILUInt16(); kind = VariableUseKind.ReadArgument; break;
            case ILOpcode.starg_s or ILOpcode.starg:
                index = op == ILOpcode.starg_s ? reader.ReadILByte() : reader.ReadILUInt16(); kind = VariableUseKind.WriteArgument; break;
            case ILOpcode.ldarga_s or ILOpcode.ldarga:
                index = op == ILOpcode.ldarga_s ? reader.ReadILByte() : reader.ReadILUInt16(); kind = VariableUseKind.AddressArgument; break;
            case ILOpcode.ldloc_s or ILOpcode.ldloc:
                index = op == ILOpcode.ldloc_s ? reader.ReadILByte() : reader.ReadILUInt16(); kind = VariableUseKind.ReadLocal; break;
            case ILOpcode.stloc_s or ILOpcode.stloc:
                index = op == ILOpcode.stloc_s ? reader.ReadILByte() : reader.ReadILUInt16(); kind = VariableUseKind.WriteLocal; break;
            case ILOpcode.ldloca_s or ILOpcode.ldloca:
                index = op == ILOpcode.ldloca_s ? reader.ReadILByte() : reader.ReadILUInt16(); kind = VariableUseKind.AddressLocal; break;
            default:
                throw new InvalidProgramException($"unexpected variable opcode at IL_{offset:x4}");
        }
        return new(offset, index, kind);
    }
}
