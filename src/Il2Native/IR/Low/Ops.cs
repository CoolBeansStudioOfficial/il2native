#nullable enable
using System;
using System.Collections.Generic;

namespace Il2Native.IL.Ir;

/// <summary>The low stage's machine operations (SPEC 2: the IR's final stage, the only interface to back ends). Each is a
/// typed operation on the low stage's value kinds (<see cref="VK.I32"/>, <see cref="VK.I64"/>, <see cref="VK.F32"/>,
/// <see cref="VK.F64"/>, <see cref="VK.V128"/>): integer and float arithmetic, comparisons, conversions, loads and stores
/// of a linear memory at an address and a constant offset, atomics, bulk memory and the few vector operations the text
/// scans use. A node of the low stage carries one in <see cref="Node.L"/> with <see cref="Opc.Lo"/>; calls, constants,
/// variables, phis, selects and the terminators keep the operations they have in every stage. Control flow is the
/// blocks' graph, exceptions are the regions: nothing here is structured, and nothing is a target's own encoding.</summary>
public enum LOp : ushort
{
    None,
    // ---- integer arithmetic (operands and result of the kind in the name) ----
    I32Add, I32Sub, I32Mul, I32DivS, I32DivU, I32RemS, I32RemU, I32And, I32Or, I32Xor, I32Shl, I32ShrS, I32ShrU, I32Rotl, I32Rotr,
    I64Add, I64Sub, I64Mul, I64DivS, I64DivU, I64RemS, I64RemU, I64And, I64Or, I64Xor, I64Shl, I64ShrS, I64ShrU, I64Rotl, I64Rotr,
    I32Clz, I32Ctz, I32Popcnt, I64Clz, I64Ctz, I64Popcnt,
    I32Extend8S, I32Extend16S, I64Extend8S, I64Extend16S, I64Extend32S,
    // ---- integer comparisons (an i32 0 or 1) ----
    I32Eqz, I32Eq, I32Ne, I32LtS, I32LtU, I32GtS, I32GtU, I32LeS, I32LeU, I32GeS, I32GeU,
    I64Eqz, I64Eq, I64Ne, I64LtS, I64LtU, I64GtS, I64GtU, I64LeS, I64LeU, I64GeS, I64GeU,
    // ---- floats ----
    F32Add, F32Sub, F32Mul, F32Div, F32Min, F32Max, F32Copysign,
    F64Add, F64Sub, F64Mul, F64Div, F64Min, F64Max, F64Copysign,
    F32Abs, F32Neg, F32Ceil, F32Floor, F32Trunc, F32Nearest, F32Sqrt,
    F64Abs, F64Neg, F64Ceil, F64Floor, F64Trunc, F64Nearest, F64Sqrt,
    F32Eq, F32Ne, F32Lt, F32Gt, F32Le, F32Ge,
    F64Eq, F64Ne, F64Lt, F64Gt, F64Le, F64Ge,
    // ---- conversions ----
    I32WrapI64, I64ExtendI32S, I64ExtendI32U,
    I32TruncF32S, I32TruncF32U, I32TruncF64S, I32TruncF64U, I64TruncF32S, I64TruncF32U, I64TruncF64S, I64TruncF64U,
    I32TruncSatF32S, I32TruncSatF32U, I32TruncSatF64S, I32TruncSatF64U, I64TruncSatF32S, I64TruncSatF32U, I64TruncSatF64S, I64TruncSatF64U,
    F32ConvertI32S, F32ConvertI32U, F32ConvertI64S, F32ConvertI64U, F32DemoteF64,
    F64ConvertI32S, F64ConvertI32U, F64ConvertI64S, F64ConvertI64U, F64PromoteF32,
    I32ReinterpretF32, I64ReinterpretF64, F32ReinterpretI32, F64ReinterpretI64,
    // ---- loads (address -> value; Node.I the constant offset, Node.Sub the alignment's log2) ----
    I32Load, I64Load, F32Load, F64Load, I32Load8S, I32Load8U, I32Load16S, I32Load16U,
    I64Load8S, I64Load8U, I64Load16S, I64Load16U, I64Load32S, I64Load32U, V128Load,
    // ---- stores (address, value) ----
    I32Store, I64Store, F32Store, F64Store, I32Store8, I32Store16, I64Store8, I64Store16, I64Store32, V128Store,
    // ---- atomics (sequentially consistent) ----
    I32AtomicLoad, I64AtomicLoad, I32AtomicStore, I64AtomicStore,
    I32AtomicRmwAdd, I64AtomicRmwAdd, I32AtomicRmwSub, I64AtomicRmwSub,
    I32AtomicRmwXchg, I64AtomicRmwXchg, I32AtomicRmw8XchgU, I32AtomicRmw16XchgU,
    I32AtomicRmwCmpxchg, I64AtomicRmwCmpxchg, I32AtomicRmw8CmpxchgU, I32AtomicRmw16CmpxchgU,
    /// <summary>(address, count) -> woken.</summary>
    AtomicNotify,
    /// <summary>(address, expected, timeout ns i64) -> 0 woken, 1 not equal, 2 timed out.</summary>
    AtomicWait32, AtomicWait64,
    AtomicFence,
    // ---- bulk memory and the memory's size ----
    /// <summary>(dst, src, n).</summary>
    MemoryCopy,
    /// <summary>(dst, byte, n).</summary>
    MemoryFill,
    /// <summary>(dst, offset in the passive segment, n): a passive data segment (Node.X, a <see cref="LowData"/>) copied in.</summary>
    MemoryInit,
    /// <summary>A passive data segment (Node.X) dropped.</summary>
    DataDrop,
    /// <summary>The memory's size in pages of 64 KiB.</summary>
    MemorySize,
    /// <summary>(pages) -> the old size in pages, or -1.</summary>
    MemoryGrow,
    // ---- globals (Node.X a LowGlobal) ----
    GlobalGet, GlobalSet,
    // ---- 128-bit vectors ----
    I16x8Splat, I16x8Eq, I16x8LtU, I16x8GtU, I16x8Add, I16x8Sub, I16x8Bitmask, V128And, V128Or,
    F64x2Splat, F64x2ExtractLane, F64x2Sqrt,
}

/// <summary>What a low operation reads and makes, and what else it does.</summary>
public readonly record struct LOpInfo(VK[] Operands, VK Result, LOpEffect Effect);

[Flags]
public enum LOpEffect : byte
{
    None = 0,
    /// <summary>Reads memory.</summary>
    Reads = 1,
    /// <summary>Writes memory (or a global).</summary>
    Writes = 2,
    /// <summary>May trap (a division by zero, a conversion out of range, an access out of bounds).</summary>
    Traps = 4,
    /// <summary>Orders with other threads (an atomic, a wait, a fence).</summary>
    Ordered = 8,
}

public static class LOps
{
    static readonly LOpInfo[] s_info = Build();

    public static LOpInfo Info(LOp op) => s_info[(int)op];

    public static bool IsLoad(LOp op) => op is >= LOp.I32Load and <= LOp.V128Load or LOp.I32AtomicLoad or LOp.I64AtomicLoad;
    public static bool IsStore(LOp op) => op is >= LOp.I32Store and <= LOp.V128Store or LOp.I32AtomicStore or LOp.I64AtomicStore;
    public static bool IsAtomicRmw(LOp op) => op is >= LOp.I32AtomicRmwAdd and <= LOp.I32AtomicRmw16CmpxchgU;
    /// <summary>An access with a constant offset and an alignment (Node.I, Node.Sub).</summary>
    public static bool HasOffset(LOp op) => IsLoad(op) || IsStore(op) || IsAtomicRmw(op) || op is LOp.AtomicNotify or LOp.AtomicWait32 or LOp.AtomicWait64;

    /// <summary>The bytes an access moves (its natural alignment's size).</summary>
    public static int AccessSize(LOp op) => op switch
    {
        LOp.I32Load8S or LOp.I32Load8U or LOp.I64Load8S or LOp.I64Load8U or LOp.I32Store8 or LOp.I64Store8 or LOp.I32AtomicRmw8XchgU or LOp.I32AtomicRmw8CmpxchgU => 1,
        LOp.I32Load16S or LOp.I32Load16U or LOp.I64Load16S or LOp.I64Load16U or LOp.I32Store16 or LOp.I64Store16 or LOp.I32AtomicRmw16XchgU or LOp.I32AtomicRmw16CmpxchgU => 2,
        LOp.I64Load or LOp.F64Load or LOp.I64Store or LOp.F64Store or LOp.I64AtomicLoad or LOp.I64AtomicStore or LOp.I64AtomicRmwAdd or LOp.I64AtomicRmwSub
            or LOp.I64AtomicRmwXchg or LOp.I64AtomicRmwCmpxchg or LOp.AtomicWait64 => 8,
        LOp.V128Load or LOp.V128Store => 16,
        _ => 4,
    };

    /// <summary>The natural alignment's log2 (the alignment an access gets when none is given).</summary>
    public static int NaturalAlign(LOp op) => AccessSize(op) switch { 1 => 0, 2 => 1, 8 => 3, 16 => 4, _ => 2 };

    static LOpInfo[] Build()
    {
        var t = new LOpInfo[Enum.GetValues<LOp>().Length + 1];
        const VK I = VK.I32, L = VK.I64, F = VK.F32, D = VK.F64, V = VK.V128, N = VK.Void;
        void Set(LOpInfo info, params LOp[] ops) { foreach (var o in ops) t[(int)o] = info; }
        LOpInfo P(VK r, params VK[] a) => new(a, r, LOpEffect.None);
        LOpInfo T(VK r, params VK[] a) => new(a, r, LOpEffect.Traps);

        Set(P(I, I, I), LOp.I32Add, LOp.I32Sub, LOp.I32Mul, LOp.I32And, LOp.I32Or, LOp.I32Xor, LOp.I32Shl, LOp.I32ShrS, LOp.I32ShrU, LOp.I32Rotl, LOp.I32Rotr);
        Set(T(I, I, I), LOp.I32DivS, LOp.I32DivU, LOp.I32RemS, LOp.I32RemU);
        Set(P(L, L, L), LOp.I64Add, LOp.I64Sub, LOp.I64Mul, LOp.I64And, LOp.I64Or, LOp.I64Xor, LOp.I64Shl, LOp.I64ShrS, LOp.I64ShrU, LOp.I64Rotl, LOp.I64Rotr);
        Set(T(L, L, L), LOp.I64DivS, LOp.I64DivU, LOp.I64RemS, LOp.I64RemU);
        Set(P(I, I), LOp.I32Clz, LOp.I32Ctz, LOp.I32Popcnt, LOp.I32Extend8S, LOp.I32Extend16S, LOp.I32Eqz);
        Set(P(L, L), LOp.I64Clz, LOp.I64Ctz, LOp.I64Popcnt, LOp.I64Extend8S, LOp.I64Extend16S, LOp.I64Extend32S);
        Set(P(I, I, I), LOp.I32Eq, LOp.I32Ne, LOp.I32LtS, LOp.I32LtU, LOp.I32GtS, LOp.I32GtU, LOp.I32LeS, LOp.I32LeU, LOp.I32GeS, LOp.I32GeU);
        Set(P(I, L), LOp.I64Eqz);
        Set(P(I, L, L), LOp.I64Eq, LOp.I64Ne, LOp.I64LtS, LOp.I64LtU, LOp.I64GtS, LOp.I64GtU, LOp.I64LeS, LOp.I64LeU, LOp.I64GeS, LOp.I64GeU);
        Set(P(F, F, F), LOp.F32Add, LOp.F32Sub, LOp.F32Mul, LOp.F32Div, LOp.F32Min, LOp.F32Max, LOp.F32Copysign);
        Set(P(D, D, D), LOp.F64Add, LOp.F64Sub, LOp.F64Mul, LOp.F64Div, LOp.F64Min, LOp.F64Max, LOp.F64Copysign);
        Set(P(F, F), LOp.F32Abs, LOp.F32Neg, LOp.F32Ceil, LOp.F32Floor, LOp.F32Trunc, LOp.F32Nearest, LOp.F32Sqrt);
        Set(P(D, D), LOp.F64Abs, LOp.F64Neg, LOp.F64Ceil, LOp.F64Floor, LOp.F64Trunc, LOp.F64Nearest, LOp.F64Sqrt);
        Set(P(I, F, F), LOp.F32Eq, LOp.F32Ne, LOp.F32Lt, LOp.F32Gt, LOp.F32Le, LOp.F32Ge);
        Set(P(I, D, D), LOp.F64Eq, LOp.F64Ne, LOp.F64Lt, LOp.F64Gt, LOp.F64Le, LOp.F64Ge);
        Set(P(I, L), LOp.I32WrapI64);
        Set(P(L, I), LOp.I64ExtendI32S, LOp.I64ExtendI32U);
        Set(T(I, F), LOp.I32TruncF32S, LOp.I32TruncF32U); Set(T(I, D), LOp.I32TruncF64S, LOp.I32TruncF64U);
        Set(T(L, F), LOp.I64TruncF32S, LOp.I64TruncF32U); Set(T(L, D), LOp.I64TruncF64S, LOp.I64TruncF64U);
        Set(P(I, F), LOp.I32TruncSatF32S, LOp.I32TruncSatF32U); Set(P(I, D), LOp.I32TruncSatF64S, LOp.I32TruncSatF64U);
        Set(P(L, F), LOp.I64TruncSatF32S, LOp.I64TruncSatF32U); Set(P(L, D), LOp.I64TruncSatF64S, LOp.I64TruncSatF64U);
        Set(P(F, I), LOp.F32ConvertI32S, LOp.F32ConvertI32U); Set(P(F, L), LOp.F32ConvertI64S, LOp.F32ConvertI64U); Set(P(F, D), LOp.F32DemoteF64);
        Set(P(D, I), LOp.F64ConvertI32S, LOp.F64ConvertI32U); Set(P(D, L), LOp.F64ConvertI64S, LOp.F64ConvertI64U); Set(P(D, F), LOp.F64PromoteF32);
        Set(P(I, F), LOp.I32ReinterpretF32); Set(P(L, D), LOp.I64ReinterpretF64); Set(P(F, I), LOp.F32ReinterpretI32); Set(P(D, L), LOp.F64ReinterpretI64);

        LOpInfo Ld(VK r) => new([I], r, LOpEffect.Reads | LOpEffect.Traps);
        Set(Ld(I), LOp.I32Load, LOp.I32Load8S, LOp.I32Load8U, LOp.I32Load16S, LOp.I32Load16U);
        Set(Ld(L), LOp.I64Load, LOp.I64Load8S, LOp.I64Load8U, LOp.I64Load16S, LOp.I64Load16U, LOp.I64Load32S, LOp.I64Load32U);
        Set(Ld(F), LOp.F32Load); Set(Ld(D), LOp.F64Load); Set(Ld(V), LOp.V128Load);
        LOpInfo St(VK v) => new([I, v], N, LOpEffect.Writes | LOpEffect.Traps);
        Set(St(I), LOp.I32Store, LOp.I32Store8, LOp.I32Store16);
        Set(St(L), LOp.I64Store, LOp.I64Store8, LOp.I64Store16, LOp.I64Store32);
        Set(St(F), LOp.F32Store); Set(St(D), LOp.F64Store); Set(St(V), LOp.V128Store);

        const LOpEffect A = LOpEffect.Reads | LOpEffect.Writes | LOpEffect.Traps | LOpEffect.Ordered;
        Set(new([I], I, A), LOp.I32AtomicLoad); Set(new([I], L, A), LOp.I64AtomicLoad);
        Set(new([I, I], N, A), LOp.I32AtomicStore); Set(new([I, L], N, A), LOp.I64AtomicStore);
        Set(new([I, I], I, A), LOp.I32AtomicRmwAdd, LOp.I32AtomicRmwSub, LOp.I32AtomicRmwXchg, LOp.I32AtomicRmw8XchgU, LOp.I32AtomicRmw16XchgU);
        Set(new([I, L], L, A), LOp.I64AtomicRmwAdd, LOp.I64AtomicRmwSub, LOp.I64AtomicRmwXchg);
        Set(new([I, I, I], I, A), LOp.I32AtomicRmwCmpxchg, LOp.I32AtomicRmw8CmpxchgU, LOp.I32AtomicRmw16CmpxchgU);
        Set(new([I, L, L], L, A), LOp.I64AtomicRmwCmpxchg);
        Set(new([I, I], I, A), LOp.AtomicNotify);
        Set(new([I, I, L], I, A), LOp.AtomicWait32);
        Set(new([I, L, L], I, A), LOp.AtomicWait64);
        Set(new([], N, LOpEffect.Ordered | LOpEffect.Reads | LOpEffect.Writes), LOp.AtomicFence);

        Set(new([I, I, I], N, LOpEffect.Reads | LOpEffect.Writes | LOpEffect.Traps), LOp.MemoryCopy);
        Set(new([I, I, I], N, LOpEffect.Writes | LOpEffect.Traps), LOp.MemoryFill);
        Set(new([I, I, I], N, LOpEffect.Writes | LOpEffect.Traps), LOp.MemoryInit);
        Set(new([], N, LOpEffect.Writes), LOp.DataDrop);
        Set(new([], I, LOpEffect.Reads), LOp.MemorySize);
        Set(new([I], I, LOpEffect.Reads | LOpEffect.Writes), LOp.MemoryGrow);
        // (a global's kind is its own: the verifier reads it from the LowGlobal)
        Set(new([], N, LOpEffect.Reads), LOp.GlobalGet);
        Set(new([N], N, LOpEffect.Writes), LOp.GlobalSet);

        Set(P(V, I), LOp.I16x8Splat); Set(P(V, V, V), LOp.I16x8Eq, LOp.I16x8LtU, LOp.I16x8GtU, LOp.I16x8Add, LOp.I16x8Sub, LOp.V128And, LOp.V128Or);
        Set(P(I, V), LOp.I16x8Bitmask);
        Set(P(V, D), LOp.F64x2Splat); Set(P(D, V), LOp.F64x2ExtractLane); Set(P(V, V), LOp.F64x2Sqrt);
        Set(new([], N, LOpEffect.None), LOp.None);
        foreach (var o in Enum.GetValues<LOp>())
            if (t[(int)o].Operands == null) throw new InvalidOperationException("low operation without its signature: " + o);
        return t;
    }

    /// <summary>The kinds the low stage holds values in.</summary>
    public static bool IsLowKind(VK k) => k is VK.Void or VK.I32 or VK.I64 or VK.F32 or VK.F64 or VK.V128 or VK.Exn;

    static readonly Dictionary<string, LOp> s_byName = Names();
    static Dictionary<string, LOp> Names()
    {
        var d = new Dictionary<string, LOp>(StringComparer.Ordinal);
        foreach (var o in Enum.GetValues<LOp>()) d[o.ToString()] = o;
        return d;
    }
    public static bool TryParse(string s, out LOp op) => s_byName.TryGetValue(s, out op);
}
