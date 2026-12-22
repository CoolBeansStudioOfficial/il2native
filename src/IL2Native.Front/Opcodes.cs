using System.Reflection.Emit;
using Canopy;

namespace IL2Native.Front;

/// <summary>The table of all IL instructions, made from .NET's own.</summary>
public static class Opcodes
{
    /// <summary>The most values that one instruction takes or gives, and the most entries of a switch.</summary>
    public const int MostNumbers = 1 << 16;

    /// <summary>Adds the tables that every program shares.</summary>
    public static Ref<Format> Add(TableBuilder<Opcode> opcodes, TableBuilder<Number> numbers, TableBuilder<Format> formats)
    {
        var all = All();
        return formats.Add(new(opcodes.AddRange(all[..256]), opcodes.AddRange(all[256..]), numbers.AddRange([.. Enumerable.Range(0, MostNumbers).Select(i => new Number(i))])));
    }

    /// <summary>The instructions of one byte, and then those whose first byte is 0xFE. Codes that mean nothing have no size.</summary>
    public static Opcode[] All()
    {
        var known = typeof(OpCodes).GetFields().Select(f => (OpCode)f.GetValue(null)!).ToDictionary(o => (int)(ushort)o.Value, Describe);
        return [.. Enumerable.Range(0, 256).Concat(Enumerable.Range(0xFE00, 256)).Select(code => known.GetValueOrDefault(code))];
    }

    static Opcode Describe(OpCode code)
    {
        var name = code.Name!;
        var operand = code.OperandType switch
        {
            OperandType.InlineNone => OperandKind.None,
            OperandType.ShortInlineI or OperandType.ShortInlineVar => OperandKind.One,
            OperandType.InlineVar => OperandKind.Two,
            OperandType.InlineI or OperandType.ShortInlineR => OperandKind.Four,
            OperandType.InlineI8 or OperandType.InlineR => OperandKind.Eight,
            OperandType.ShortInlineBrTarget => OperandKind.NearTarget,
            OperandType.InlineBrTarget => OperandKind.FarTarget,
            OperandType.InlineSwitch => OperandKind.Targets,
            _ => OperandKind.Token,
        };
        var size = code.Size + operand switch
        {
            OperandKind.None => 0,
            OperandKind.One or OperandKind.NearTarget => 1,
            OperandKind.Two => 2,
            OperandKind.Eight => 8,
            _ => 4,
        };
        var control = code.FlowControl switch
        {
            FlowControl.Branch => name.StartsWith("leave", StringComparison.Ordinal) ? Control.Leave : Control.Jump,
            FlowControl.Cond_Branch => Control.Either,
            FlowControl.Return => name == "ret" ? Control.Return : Control.End,
            FlowControl.Throw => Control.End,
            _ => name == "jmp" ? Control.End : Control.Next,
        };
        var last = name.Split('.')[^1];
        var special = name.Split('.')[0] switch
        {
            "dup" => Special.Copy,
            "ldloc" => Special.Load,
            "stloc" => Special.Store,
            "ldloca" => Special.Address,
            "ldarg" => Special.LoadArgument,
            "starg" => Special.StoreArgument,
            "ldarga" => Special.ArgumentAddress,
            "call" or "callvirt" or "calli" => Special.Call,
            "newobj" => Special.Create,
            "add" or "sub" or "mul" or "div" or "rem" or "and" or "or" or "xor" or "shl" or "shr" or "neg" or "not" => Special.Arithmetic,
            "ldfld" or "ldsfld" or "ldobj" or "ldelem" or "unbox" when operand == OperandKind.Token && name != "unbox" => Special.Member,
            _ => Special.None,
        };
        return new(
            operand, control, special, Result(code, name), size, Count(code.StackBehaviourPop), Count(code.StackBehaviourPush),
            special is Special.Load or Special.Store or Special.LoadArgument or Special.StoreArgument && int.TryParse(last, out var slot) ? slot : -1);
    }

    static StackKind Result(OpCode code, string name) => code.StackBehaviourPush switch
    {
        StackBehaviour.Push0 or StackBehaviour.Varpush => StackKind.None,
        StackBehaviour.Pushi => name switch
        {
            "conv.i" or "conv.u" or "ldind.i" or "ldelem.i" or "ldlen" or "localloc" or "ldftn" or "ldvirtftn" => StackKind.Native,
            "ldloca" or "ldloca.s" or "ldarga" or "ldarga.s" or "ldflda" or "ldsflda" or "ldelema" or "unbox" or "refanyval" => StackKind.Reference,
            _ when name.StartsWith("conv.ovf.i", StringComparison.Ordinal) && name is "conv.ovf.i" or "conv.ovf.i.un" or "conv.ovf.u" or "conv.ovf.u.un" => StackKind.Native,
            _ => StackKind.Int32,
        },
        StackBehaviour.Pushi8 => StackKind.Int64,
        StackBehaviour.Pushr4 or StackBehaviour.Pushr8 => StackKind.Float,
        StackBehaviour.Pushref => StackKind.Object,
        _ => name is "ldtoken" or "mkrefany" or "ldobj" or "ldelem" or "unbox.any" ? StackKind.Struct : StackKind.None,
    };

    /// <summary>How many values a behaviour has. Its name has a part for each, except for those that vary.</summary>
    static int Count(StackBehaviour behaviour) => behaviour switch
    {
        StackBehaviour.Pop0 or StackBehaviour.Push0 or StackBehaviour.Varpop or StackBehaviour.Varpush => 0,
        _ => behaviour.ToString().Split('_').Length,
    };
}
