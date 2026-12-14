#nullable enable
using System;
using Il2Native.IL.Ir;

namespace Il2Native.IL.Lower;

// Division of a 32-bit number by a constant as a multiplication, after RyuJIT's MagicDivide (Hacker's Delight, ch. 10; Granlund and
// Montgomery). The engine's optimizing tier leaves `i32.div_u x 10` a division (digits of a number: 2.7x NativeAOT, whose LLVM writes
// the multiplication), 20 to 40 cycles where the multiply, the shift and the correction are 4. The high word of the 64-bit product is
// i64 arithmetic, which the engine has natively. The remainder is x - (x / d) * d. A 64-bit division stays a division: the engine
// already does it (digit loop of ulong / 10: 1.67 ms, 1.61 as a multiplication; NativeAOT 1.63), so the multiplication gained nothing.
sealed partial class FunctionLowering
{
    static readonly bool s_noMagicDiv = Environment.GetEnvironmentVariable("IL2NATIVE_NO_MAGIC_DIV") == "1";
    /// <summary>IL2NATIVE_MAGIC_DIV_BREAK=1 (SPEC 7 twin): the signed quotient misses its round-toward-zero fix-up, so a
    /// negative dividend's quotient is one too small (f73_const_div fails).</summary>
    static readonly bool s_magicDivBreak = Environment.GetEnvironmentVariable("IL2NATIVE_MAGIC_DIV_BREAK") == "1";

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
    /// the division (a 64-bit operation, a negative or minimal power of two, IL2NATIVE_NO_MAGIC_DIV=1).</summary>
    bool TryConstDivide(BinOp op, FNode a, int d)
    {
        if (s_noMagicDiv) return false;
        bool unsigned = op is BinOp.DivUn or BinOp.RemUn, rem = op is BinOp.Rem or BinOp.RemUn;
        int x = E.AddLocal(VK.I32);
        if (unsigned)
        {
            uint ud = (uint)d;
            if (ud == 1) { Get(a); if (rem) { E.Drop(); E.I32(0); } return true; }
            if ((ud & (ud - 1)) == 0)
            {
                int k = System.Numerics.BitOperations.TrailingZeroCount(ud);
                Get(a);
                if (rem) { E.I32((int)(ud - 1)); E.Op(LOp.I32And); } else { E.I32(k); E.Op(LOp.I32ShrU); }
                return true;
            }
            var (m, add, s) = MagicU(ud);
            Get(a); E.Set(x);
            if (rem) E.Get(x);
            // (the high word of x * m)
            E.Get(x); E.Op(LOp.I64ExtendI32U); E.I64((long)m); E.Op(LOp.I64Mul); E.I64(32); E.Op(LOp.I64ShrU); E.Op(LOp.I32WrapI64);
            if (add)
            {
                int t = E.AddLocal(VK.I32);
                E.Set(t);
                E.Get(x); E.Get(t); E.Op(LOp.I32Sub); E.I32(1); E.Op(LOp.I32ShrU); E.Get(t); E.Op(LOp.I32Add);
                if (s - 1 > 0) { E.I32(s - 1); E.Op(LOp.I32ShrU); }
            }
            else if (s > 0) { E.I32(s); E.Op(LOp.I32ShrU); }
            if (rem) { E.I32((int)ud); E.Op(LOp.I32Mul); E.Op(LOp.I32Sub); }
            return true;
        }
        // signed
        if (d == 1) { Get(a); if (rem) { E.Drop(); E.I32(0); } return true; }
        if (d == int.MinValue || d == -1) return false;
        uint ad = (uint)Math.Abs((long)d);
        if (d > 0 && (ad & (ad - 1)) == 0)
        {
            int k = System.Numerics.BitOperations.TrailingZeroCount(ad);
            Get(a); E.Set(x);
            if (rem) E.Get(x);
            // (rounds toward zero: a negative x gets d - 1 added before the shift)
            E.Get(x); E.Get(x); E.I32(31); E.Op(LOp.I32ShrS); E.I32(32 - k); E.Op(LOp.I32ShrU); E.Op(LOp.I32Add); E.I32(k); E.Op(LOp.I32ShrS);
            if (rem) { E.I32(d); E.Op(LOp.I32Mul); E.Op(LOp.I32Sub); }
            return true;
        }
        if ((ad & (ad - 1)) == 0) return false;
        var (sm, ss) = MagicS(d);
        Get(a); E.Set(x);
        if (rem) E.Get(x);
        E.Get(x); E.Op(LOp.I64ExtendI32S); E.I64((long)sm); E.Op(LOp.I64Mul); E.I64(32); E.Op(LOp.I64ShrS); E.Op(LOp.I32WrapI64);
        if (d > 0 && sm < 0) { E.Get(x); E.Op(LOp.I32Add); }
        else if (d < 0 && sm > 0) { E.Get(x); E.Op(LOp.I32Sub); }
        if (ss > 0) { E.I32(ss); E.Op(LOp.I32ShrS); }
        if (!s_magicDivBreak)
        {
            int q = E.AddLocal(VK.I32);
            E.Tee(q); E.Get(q); E.I32(31); E.Op(LOp.I32ShrU); E.Op(LOp.I32Add);
        }
        if (rem) { E.I32(d); E.Op(LOp.I32Mul); E.Op(LOp.I32Sub); }
        return true;
    }
}
