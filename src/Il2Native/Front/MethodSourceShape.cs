using System.Collections.Immutable;
using Internal.IL;

namespace Il2Native.IL.Types;

internal enum TransferKind : byte { Jump, WhenTrue, WhenFalse, Compare, Switch, Exit }

internal readonly record struct ControlTransfer(TransferKind Kind, int End, int Previous, int TargetStart, int TargetCount);

/// <summary>The lexical control transfers of a method, decoded without any build or reach facts.
/// Ordered by instruction end. Targets preserve the IL switch case order (including duplicates).
/// Exception boundaries and optimization decisions are not encoded as branches in this directory.</summary>
internal sealed class MethodSourceShape(ReadOnlyMemory<byte> bytes, ImmutableArray<ControlTransfer> transfers,
    ImmutableArray<int> targets)
{
    internal ReadOnlyMemory<byte> Bytes { get; } = bytes;
    internal ImmutableArray<ControlTransfer> Transfers { get; } = transfers;
    internal ReadOnlySpan<int> Targets(ControlTransfer row) => targets.AsSpan(row.TargetStart, row.TargetCount);

    internal static MethodSourceShape Read(MethodIL method) => Read(method.GetILBytes());

    internal static MethodSourceShape Read(ReadOnlyMemory<byte> bytes)
    {
        var reader = new ILReader(bytes.Span);
        var transfers = ImmutableArray.CreateBuilder<ControlTransfer>();
        ImmutableArray<int>.Builder? targets = null;
        int previous = -1;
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
                reader.Skip(op);
                if (op is not (ILOpcode.ret or ILOpcode.throw_ or ILOpcode.rethrow or ILOpcode.endfinally or ILOpcode.endfilter or ILOpcode.jmp))
                {
                    previous = offset;
                    continue;
                }
                kind = TransferKind.Exit;
            }

            transfers.Add(new(kind, reader.Offset, previous, start, (targets?.Count ?? 0) - start));
            previous = offset;
        }
        return new(bytes, transfers.ToImmutable(), targets?.ToImmutable() ?? []);
    }
}
