#nullable enable
using System;
using Il2Wasm.IL.Ir;
using Il2Wasm.Wasm;
using WOp = Il2Wasm.Wasm.Op;

namespace Il2Wasm.IL.Lower;

// Division of a 32-bit number by a constant as a multiplication, after RyuJIT's MagicDivide (Hacker's Delight, ch. 10; Granlund and
// Montgomery). The engine's optimizing tier leaves `i32.div_u x 10` a division (digits of a number: 2.7x NativeAOT, whose LLVM writes
// the multiplication), 20 to 40 cycles where the multiply, the shift and the correction are 4. The high word of the 64-bit product is
// i64 arithmetic, which the engine has natively. The remainder is x - (x / d) * d.
sealed partial class FunctionLowering
{
    static readonly bool s_noMagicDiv = Environment.GetEnvironmentVariable("IL2WASM_NO_MAGIC_DIV") == "1";
    /// <summary>IL2WASM_MAGIC_DIV64=1: 64-bit divisions by constants too. Off: the engine already does them (digit loop of ulong / 10: 1.67 ms with the division, 1.61 with this; NativeAOT 1.63), so the multiplication gains nothing.</summary>
    static readonly bool s_magicDiv64 = Environment.GetEnvironmentVariable("IL2WASM_MAGIC_DIV64") == "1";

    /// <summary>Unsigned magic number of d (2 <= d, not a power of two): the multiplier, whether the product needs the add fix-up, the shift.</summary>
    internal static (uint M, bool Add, int S) MagicU(uint d)
    {
        bool a = false;
        uint nc = 0xFFFFFFFFu - (uint)((0x100000000UL - d) % d);
        int p = 31;
        uint q1 = 0x80000000u / nc, r1 = 0x80000000u - q1 * nc;
        uint q2 = 0x7FFFFFFFu / d, r2 = 0x7FFFFFFFu - q2 * d;
        uint delta;
        do
        {
            p++;
            if (r1 >= nc - r1) { q1 = 2 * q1 + 1; r1 = 2 * r1 - nc; } else { q1 = 2 * q1; r1 = 2 * r1; }
            if (r2 + 1 >= d - r2) { if (q2 >= 0x7FFFFFFFu) a = true; q2 = 2 * q2 + 1; r2 = 2 * r2 + 1 - d; }
            else { if (q2 >= 0x80000000u) a = true; q2 = 2 * q2; r2 = 2 * r2 + 1; }
            delta = d - 1 - r2;
        } while (p < 64 && (q1 < delta || (q1 == delta && r1 == 0)));
        return (q2 + 1, a, p - 32);
    }

    /// <summary>Signed magic number of d (|d| >= 2, not a power of two): the multiplier and the shift.</summary>
    internal static (int M, int S) MagicS(int d)
    {
        const uint two31 = 0x80000000u;
        uint ad = (uint)(d < 0 ? -(long)d : d);
        uint t = two31 + ((uint)d >> 31);
        uint anc = t - 1 - t % ad;
        int p = 31;
        uint q1 = two31 / anc, r1 = two31 - q1 * anc;
        uint q2 = two31 / ad, r2 = two31 - q2 * ad;
        uint delta;
        do
        {
            p++;
            q1 = 2 * q1; r1 = 2 * r1;
            if (r1 >= anc) { q1++; r1 -= anc; }
            q2 = 2 * q2; r2 = 2 * r2;
            if (r2 >= ad) { q2++; r2 -= ad; }
            delta = ad - r2;
        } while (q1 < delta || (q1 == delta && r1 == 0));
        int m = (int)(q2 + 1);
        if (d < 0) m = -m;
        return (m, p - 32);
    }

    /// <summary>x / d, x % d for a 32-bit constant d that is no 0 and (signed) no -1, as shifts and multiplications; false when it is left to
    /// the division (a 64-bit operation, a negative or minimal power of two, IL2WASM_NO_MAGIC_DIV=1).</summary>
    bool TryConstDivide(BinOp op, Node a, int d)
    {
        if (s_noMagicDiv) return false;
        bool unsigned = op is BinOp.DivUn or BinOp.RemUn, rem = op is BinOp.Rem or BinOp.RemUn;
        int x = E.AddLocal(ValType.I32);
        if (unsigned)
        {
            uint ud = (uint)d;
            if (ud == 1) { Get(a); if (rem) { E.Op(WOp.Drop); E.I32(0); } return true; }
            if ((ud & (ud - 1)) == 0)
            {
                int k = System.Numerics.BitOperations.TrailingZeroCount(ud);
                Get(a);
                if (rem) { E.I32((int)(ud - 1)); E.Op(WOp.I32And); } else { E.I32(k); E.Op(WOp.I32ShrU); }
                return true;
            }
            var (m, add, s) = MagicU(ud);
            Get(a); E.Set(x);
            if (rem) E.Get(x);
            // (the high word of x * m)
            E.Get(x); E.Op(WOp.I64ExtendI32U); E.I64((long)m); E.Op(WOp.I64Mul); E.I64(32); E.Op(WOp.I64ShrU); E.Op(WOp.I32WrapI64);
            if (add)
            {
                int t = E.AddLocal(ValType.I32);
                E.Set(t);
                E.Get(x); E.Get(t); E.Op(WOp.I32Sub); E.I32(1); E.Op(WOp.I32ShrU); E.Get(t); E.Op(WOp.I32Add);
                if (s - 1 > 0) { E.I32(s - 1); E.Op(WOp.I32ShrU); }
            }
            else if (s > 0) { E.I32(s); E.Op(WOp.I32ShrU); }
            if (rem) { E.I32((int)ud); E.Op(WOp.I32Mul); E.Op(WOp.I32Sub); }
            return true;
        }
        // signed
        if (d == 1) { Get(a); if (rem) { E.Op(WOp.Drop); E.I32(0); } return true; }
        if (d == int.MinValue || d == -1) return false;
        uint ad = (uint)Math.Abs((long)d);
        if (d > 0 && (ad & (ad - 1)) == 0)
        {
            int k = System.Numerics.BitOperations.TrailingZeroCount(ad);
            Get(a); E.Set(x);
            if (rem) E.Get(x);
            // (rounds toward zero: a negative x gets d - 1 added before the shift)
            E.Get(x); E.Get(x); E.I32(31); E.Op(WOp.I32ShrS); E.I32(32 - k); E.Op(WOp.I32ShrU); E.Op(WOp.I32Add); E.I32(k); E.Op(WOp.I32ShrS);
            if (rem) { E.I32(d); E.Op(WOp.I32Mul); E.Op(WOp.I32Sub); }
            return true;
        }
        if ((ad & (ad - 1)) == 0) return false;
        var (sm, ss) = MagicS(d);
        Get(a); E.Set(x);
        if (rem) E.Get(x);
        E.Get(x); E.Op(WOp.I64ExtendI32S); E.I64((long)sm); E.Op(WOp.I64Mul); E.I64(32); E.Op(WOp.I64ShrS); E.Op(WOp.I32WrapI64);
        if (d > 0 && sm < 0) { E.Get(x); E.Op(WOp.I32Add); }
        else if (d < 0 && sm > 0) { E.Get(x); E.Op(WOp.I32Sub); }
        if (ss > 0) { E.I32(ss); E.Op(WOp.I32ShrS); }
        {
            int q = E.AddLocal(ValType.I32);
            E.Tee(q); E.Get(q); E.I32(31); E.Op(WOp.I32ShrU); E.Op(WOp.I32Add);
        }
        if (rem) { E.I32(d); E.Op(WOp.I32Mul); E.Op(WOp.I32Sub); }
        return true;
    }

    /// <summary>The 64-bit twin of MagicU: multiplier, add fix-up, shift (2 <= d, not a power of two).</summary>
    internal static (ulong M, bool Add, int S) MagicU64(ulong d)
    {
        bool a = false;
        ulong nc = ulong.MaxValue - (0UL - d) % d;
        int p = 63;
        ulong q1 = 0x8000000000000000UL / nc, r1 = 0x8000000000000000UL - q1 * nc;
        ulong q2 = 0x7FFFFFFFFFFFFFFFUL / d, r2 = 0x7FFFFFFFFFFFFFFFUL - q2 * d;
        ulong delta;
        do
        {
            p++;
            if (r1 >= nc - r1) { q1 = 2 * q1 + 1; r1 = 2 * r1 - nc; } else { q1 = 2 * q1; r1 = 2 * r1; }
            if (r2 + 1 >= d - r2) { if (q2 >= 0x7FFFFFFFFFFFFFFFUL) a = true; q2 = 2 * q2 + 1; r2 = 2 * r2 + 1 - d; }
            else { if (q2 >= 0x8000000000000000UL) a = true; q2 = 2 * q2; r2 = 2 * r2 + 1; }
            delta = d - 1 - r2;
        } while (p < 128 && (q1 < delta || (q1 == delta && r1 == 0)));
        return (q2 + 1, a, p - 64);
    }

    /// <summary>The 64-bit twin of MagicS (|d| >= 2, not a power of two).</summary>
    internal static (long M, int S) MagicS64(long d)
    {
        const ulong two63 = 0x8000000000000000UL;
        ulong ad = d < 0 ? (ulong)(-(d + 1)) + 1 : (ulong)d;
        ulong t = two63 + ((ulong)d >> 63);
        ulong anc = t - 1 - t % ad;
        int p = 63;
        ulong q1 = two63 / anc, r1 = two63 - q1 * anc;
        ulong q2 = two63 / ad, r2 = two63 - q2 * ad;
        ulong delta;
        do
        {
            p++;
            q1 = 2 * q1; r1 = 2 * r1;
            if (r1 >= anc) { q1++; r1 -= anc; }
            q2 = 2 * q2; r2 = 2 * r2;
            if (r2 >= ad) { q2++; r2 -= ad; }
            delta = ad - r2;
        } while (q1 < delta || (q1 == delta && r1 == 0));
        long m = (long)(q2 + 1);
        if (d < 0) m = -m;
        return (m, p - 64);
    }

    /// <summary>The high 64 bits of local x (unsigned) times the constant m, from four 32 by 32 products (Hacker's Delight mulhu); on the stack.</summary>
    void MulHighU64(int x, ulong m)
    {
        int u0 = E.AddLocal(ValType.I64), u1 = E.AddLocal(ValType.I64), t = E.AddLocal(ValType.I64), w1 = E.AddLocal(ValType.I64);
        long m0 = (long)(m & 0xFFFFFFFFUL), m1 = (long)(m >> 32);
        E.Get(x); E.I64(0xFFFFFFFFL); E.Op(WOp.I64And); E.Set(u0);
        E.Get(x); E.I64(32); E.Op(WOp.I64ShrU); E.Set(u1);
        E.Get(u0); E.I64(m0); E.Op(WOp.I64Mul); E.I64(32); E.Op(WOp.I64ShrU);
        E.Get(u1); E.I64(m0); E.Op(WOp.I64Mul); E.Op(WOp.I64Add); E.Set(t);
        E.Get(u0); E.I64(m1); E.Op(WOp.I64Mul); E.Get(t); E.I64(0xFFFFFFFFL); E.Op(WOp.I64And); E.Op(WOp.I64Add); E.Set(w1);
        E.Get(u1); E.I64(m1); E.Op(WOp.I64Mul); E.Get(t); E.I64(32); E.Op(WOp.I64ShrU); E.Op(WOp.I64Add);
        E.Get(w1); E.I64(32); E.Op(WOp.I64ShrU); E.Op(WOp.I64Add);
    }

    /// <summary>x / d, x % d for a 64-bit constant d (no 0, signed no -1) as multiplications and shifts; false when left to the division.</summary>
    bool TryConstDivide64(BinOp op, Node a, long d)
    {
        if (s_noMagicDiv || !s_magicDiv64) return false;
        bool unsigned = op is BinOp.DivUn or BinOp.RemUn, rem = op is BinOp.Rem or BinOp.RemUn;
        int x = E.AddLocal(ValType.I64);
        if (unsigned)
        {
            ulong ud = (ulong)d;
            if (ud == 1) { Get(a); if (rem) { E.Op(WOp.Drop); E.I64(0); } return true; }
            if ((ud & (ud - 1)) == 0)
            {
                Get(a);
                if (rem) { E.I64((long)(ud - 1)); E.Op(WOp.I64And); } else { E.I64(System.Numerics.BitOperations.TrailingZeroCount(ud)); E.Op(WOp.I64ShrU); }
                return true;
            }
            var (m, add, s) = MagicU64(ud);
            Get(a); E.Set(x);
            if (rem) E.Get(x);
            MulHighU64(x, m);
            if (add)
            {
                int t = E.AddLocal(ValType.I64);
                E.Set(t);
                E.Get(x); E.Get(t); E.Op(WOp.I64Sub); E.I64(1); E.Op(WOp.I64ShrU); E.Get(t); E.Op(WOp.I64Add);
                if (s - 1 > 0) { E.I64(s - 1); E.Op(WOp.I64ShrU); }
            }
            else if (s > 0) { E.I64(s); E.Op(WOp.I64ShrU); }
            if (rem) { E.I64((long)ud); E.Op(WOp.I64Mul); E.Op(WOp.I64Sub); }
            return true;
        }
        if (d == 1) { Get(a); if (rem) { E.Op(WOp.Drop); E.I64(0); } return true; }
        if (d == long.MinValue || d == -1) return false;
        ulong ad = d < 0 ? (ulong)(-d) : (ulong)d;
        if ((ad & (ad - 1)) == 0)
        {
            if (d < 0) return false;
            int k = System.Numerics.BitOperations.TrailingZeroCount(ad);
            Get(a); E.Set(x);
            if (rem) E.Get(x);
            E.Get(x); E.Get(x); E.I64(63); E.Op(WOp.I64ShrS); E.I64(64 - k); E.Op(WOp.I64ShrU); E.Op(WOp.I64Add); E.I64(k); E.Op(WOp.I64ShrS);
            if (rem) { E.I64(d); E.Op(WOp.I64Mul); E.Op(WOp.I64Sub); }
            return true;
        }
        var (sm, ss) = MagicS64(d);
        Get(a); E.Set(x);
        if (rem) E.Get(x);
        // (the signed high product from the unsigned one: minus x where the multiplier is negative, minus the multiplier where x is)
        MulHighU64(x, (ulong)sm);
        E.Get(x); E.I64(63); E.Op(WOp.I64ShrS); E.I64(sm); E.Op(WOp.I64And); E.Op(WOp.I64Sub);
        if (sm < 0) { E.Get(x); E.Op(WOp.I64Sub); }
        if (d > 0 && sm < 0) { E.Get(x); E.Op(WOp.I64Add); }
        else if (d < 0 && sm > 0) { E.Get(x); E.Op(WOp.I64Sub); }
        if (ss > 0) { E.I64(ss); E.Op(WOp.I64ShrS); }
        {
            int q = E.AddLocal(ValType.I64);
            E.Tee(q); E.Get(q); E.I64(63); E.Op(WOp.I64ShrU); E.Op(WOp.I64Add);
        }
        if (rem) { E.I64(d); E.Op(WOp.I64Mul); E.Op(WOp.I64Sub); }
        return true;
    }
}
