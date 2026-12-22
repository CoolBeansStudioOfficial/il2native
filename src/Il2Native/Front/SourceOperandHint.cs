using System.Collections.Immutable;
using Internal.IL;
using Internal.TypeSystem;

namespace Il2Native.IL.Types;

internal enum SourceOperandKind : byte { Reset, KeepVector, Integer, Text, NewVector, Call, Address }

/// <summary>Lexical candidates for literal call operands and constant-size array
/// initializers. A merge invalidates preceding candidates; deciding which
/// values describe a particular API is not part of this source reader.</summary>
internal readonly record struct SourceOperandHint(SourceOperandKind Kind, int Integer = 0, object? Symbol = null)
{
    internal static ImmutableArray<SourceOperandHint> Read(MethodIL method, MethodSourceShape shape)
    {
        var jumps = new HashSet<int>();
        foreach (var transfer in shape.Transfers)
            foreach (var target in shape.Targets(transfer)) jumps.Add(target);
        var reader = new ILReader(shape.Bytes.Span);
        var hints = ImmutableArray.CreateBuilder<SourceOperandHint>();
        void Boundary(SourceOperandKind kind)
        {
            if (hints.Count > 0 && hints[^1].Kind != kind && hints[^1].Kind != SourceOperandKind.Reset) hints.Add(new(kind));
        }
        while (reader.HasNext)
        {
            if (jumps.Contains(reader.Offset)) Boundary(SourceOperandKind.Reset);
            var op = reader.ReadILOpcode();
            if (op is >= ILOpcode.ldc_i4_m1 and <= ILOpcode.ldc_i4)
            {
                int value = op switch
                {
                    >= ILOpcode.ldc_i4_0 and <= ILOpcode.ldc_i4_8 => op - ILOpcode.ldc_i4_0,
                    ILOpcode.ldc_i4_m1 => -1,
                    ILOpcode.ldc_i4_s => (sbyte)reader.ReadILByte(),
                    _ => (int)reader.ReadILUInt32(),
                };
                hints.Add(new(SourceOperandKind.Integer, value));
            }
            else if (op == ILOpcode.ldstr)
                hints.Add(new(SourceOperandKind.Text, Symbol: method.GetObject(reader.ReadILToken(), NotFoundBehavior.ReturnNull) as string));
            else if (op == ILOpcode.newarr)
                hints.Add(new(SourceOperandKind.NewVector, Symbol: method.GetObject(reader.ReadILToken(), NotFoundBehavior.ReturnNull) as TypeDesc));
            else if (op is ILOpcode.call or ILOpcode.callvirt or ILOpcode.ldftn or ILOpcode.ldvirtftn or ILOpcode.newobj)
                hints.Add(new(op is ILOpcode.ldftn or ILOpcode.ldvirtftn ? SourceOperandKind.Address : SourceOperandKind.Call,
                    Symbol: method.GetObject(reader.ReadILToken(), NotFoundBehavior.ReturnNull) as MethodDesc));
            else
            {
                // These shapes can fill an array's existing elements without
                // changing its lexical length candidate.
                Boundary(op is ILOpcode.dup or ILOpcode.stelem_i4 or ILOpcode.ldtoken or ILOpcode.ldloc_0 or ILOpcode.ldloc_1
                    or ILOpcode.ldloc_2 or ILOpcode.ldloc_3 or ILOpcode.ldloc_s or ILOpcode.ldarg_0 or ILOpcode.ldarg_1
                    or ILOpcode.ldarg_2 or ILOpcode.ldarg_3 or ILOpcode.ldarg_s ? SourceOperandKind.KeepVector : SourceOperandKind.Reset);
                reader.Skip(op);
            }
        }
        return hints.ToImmutable();
    }
}
