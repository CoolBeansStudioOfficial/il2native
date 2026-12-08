#nullable enable
using System;
using System.Collections.Generic;
using Il2Native.IL.Ir;

namespace Il2Native.IL.Opt;

/// <summary>
/// Branches on a constant (section 5: simplifying branches), as the compiler leaves them where a condition becomes known
/// only once the whole program is (Rt.SingleThreaded), or once the passes before put constants in (a generic method's
/// Unsafe.SizeOf&lt;T&gt;, an inlined callee's argument): the integer operations on constants are computed, a select or a
/// branch on a constant takes its one side, and the code only the other side reached goes, with the calls only it made.
/// A variable that holds one constant wherever it is read is that constant first (Graph.ConstLocals). IL2NATIVE_NO_CONST_BRANCHES=1:
/// none of it (IL2NATIVE_NO_CONST_LOCALS=1: no variables made constants).
/// </summary>
public static class ConstBranches
{
    public static readonly bool Off = Environment.GetEnvironmentVariable("IL2NATIVE_NO_CONST_BRANCHES") == "1";
    static readonly bool s_noConstLocals = Environment.GetEnvironmentVariable("IL2NATIVE_NO_CONST_LOCALS") == "1";
    /// <summary>IL2NATIVE_CONST_BRANCHES_BREAK=1 (the break twin, f993): a select or a branch on a constant takes the other
    /// side.</summary>
    static readonly bool s_break = Environment.GetEnvironmentVariable("IL2NATIVE_CONST_BRANCHES_BREAK") == "1";

    /// <summary>Returns whether the body changed.</summary>
    public static bool Run(Body body)
    {
        if (Off) return false;
        bool any = false;
        for (int round = 0; round < 4; round++)
        {
            bool changed = !s_noConstLocals && Graph.ConstLocals(body);
            changed |= Fold(body);
            if (s_break)
                foreach (var b in body.Blocks)
                    if (b.Term is { Op: Opc.BrIf } t && t.A[0] is { Op: Opc.Const, X: null } c && b.Succs.Count == 2)
                        t.A[0] = new Node { Op = Opc.Const, Kind = c.Kind, I = c.I != 0 ? 0 : 1, Id = body.NextId(), Pos = -1 };
            changed |= Graph.FoldConstBranches(body);
            if (!changed) break;
            any = true;
            Graph.RemoveDead(body);
            Graph.Simplify(body);
        }
        return any;
    }

    static bool Plain(Node n) => n.Op == Opc.Const && n.X == null && n.Kind is VK.I32 or VK.I64;

    /// <summary>Each integer operation whose operands are constants (without a symbol) becomes its result; a select on a
    /// constant becomes the side it takes. Returns whether anything changed.</summary>
    public static bool Fold(Body body)
    {
        bool any = false;
        Dictionary<Node, Node>? repl = null;
        foreach (var b in body.Blocks)
            foreach (var n in b.Code)
            {
                for (int i = 0; i < n.A.Length; i++) if (repl != null && repl.TryGetValue(n.A[i], out var r)) n.A[i] = r;
                if (n.Op == Opc.Select && Plain(n.A[2]))
                {
                    (repl ??= [])[n] = (n.A[2].I != 0) != s_break ? n.A[0] : n.A[1];
                    any = true;
                    continue;
                }
                if (n.Op != Opc.Lo || n.A.Length == 0 || !Array.TrueForAll(n.A, Plain)) continue;
                if (Compute(n) is long v)
                {
                    n.Op = Opc.Const; n.I = n.Kind == VK.I32 ? (int)v : v; n.A = []; n.L = LOp.None; n.X = null; n.Sub = 0;
                    any = true;
                }
            }
        if (repl != null) Graph.ReplaceUses(body, repl);
        return any;
    }

    /// <summary>The value of a pure integer operation on constants, as the machine computes it (i32 wraps at 32 bits);
    /// null for one that may trap (a division) or is not folded.</summary>
    static long? Compute(Node n)
    {
        long a = n.A[0].I, c = n.A.Length > 1 ? n.A[1].I : 0;
        int x = (int)a, y = (int)c;
        uint ux = (uint)x, uy = (uint)y;
        ulong la = (ulong)a, lc = (ulong)c;
        static long B(bool v) => v ? 1 : 0;
        return n.L switch
        {
            LOp.I32Eqz => B(x == 0), LOp.I64Eqz => B(a == 0),
            LOp.I32Eq => B(x == y), LOp.I32Ne => B(x != y),
            LOp.I32LtS => B(x < y), LOp.I32LtU => B(ux < uy), LOp.I32GtS => B(x > y), LOp.I32GtU => B(ux > uy),
            LOp.I32LeS => B(x <= y), LOp.I32LeU => B(ux <= uy), LOp.I32GeS => B(x >= y), LOp.I32GeU => B(ux >= uy),
            LOp.I64Eq => B(a == c), LOp.I64Ne => B(a != c),
            LOp.I64LtS => B(a < c), LOp.I64LtU => B(la < lc), LOp.I64GtS => B(a > c), LOp.I64GtU => B(la > lc),
            LOp.I64LeS => B(a <= c), LOp.I64LeU => B(la <= lc), LOp.I64GeS => B(a >= c), LOp.I64GeU => B(la >= lc),
            LOp.I32Add => unchecked(x + y), LOp.I32Sub => unchecked(x - y), LOp.I32Mul => unchecked(x * y),
            LOp.I32And => x & y, LOp.I32Or => x | y, LOp.I32Xor => x ^ y,
            LOp.I32Shl => x << (y & 31), LOp.I32ShrS => x >> (y & 31), LOp.I32ShrU => (int)(ux >> (y & 31)),
            LOp.I64Add => unchecked(a + c), LOp.I64Sub => unchecked(a - c), LOp.I64Mul => unchecked(a * c),
            LOp.I64And => a & c, LOp.I64Or => a | c, LOp.I64Xor => a ^ c,
            LOp.I32WrapI64 => (int)a, LOp.I64ExtendI32S => (long)x, LOp.I64ExtendI32U => (long)ux,
            _ => null,
        };
    }
}
