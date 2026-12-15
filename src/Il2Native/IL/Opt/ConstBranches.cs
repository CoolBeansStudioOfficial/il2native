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
/// A variable that holds one constant wherever it is read is that constant first (Graph.ConstLocals).
/// </summary>
public static class ConstBranches
{
    /// <summary>Returns whether the body changed.</summary>
    public static bool Run(Body body) => Run(body, out _);

    /// <summary>copies: whether the body as it came had a memory copy or fill (SmallBlocks' start; this pass makes none).</summary>
    public static bool Run(Body body, out bool copies)
    {
        // (a body with nothing any of the three could take, seen in one walk, is left as it is: the first round would change nothing)
        if (!Foldable(body, out copies)) return false;
        bool any = false;
        for (int round = 0; round < 4; round++)
        {
            bool changed = Graph.ConstLocals(body);
            changed |= Fold(body);
            changed |= Graph.FoldConstBranches(body);
            if (!changed) break;
            any = true;
            Graph.RemoveDead(body);
            Graph.Simplify(body);
        }
        return any;
    }

    /// <summary>Whether the body has what ConstLocals, Fold or FoldConstBranches start from: a store of a constant to a variable that is
    /// not a parameter, a select on a constant or an operation on constants, a branch or switch on a constant.</summary>
    /// <summary>(ConstLocals' start: a variable that is read, and stored only constants, one at least.)</summary>
    [ThreadStatic] static byte[]? t_vars;
    static bool Foldable(Body body, out bool copies)
    {
        copies = false;
        int np = body.Args.Length, nv = body.Vars.Count;
        if (t_vars == null || t_vars.Length < nv) t_vars = new byte[Math.Max(nv, 256)];
        var v = t_vars;
        // (each variable's bits: 1 a constant stored, 2 another value stored, 4 read)
        bool found = false;
        foreach (var b in body.Blocks)
        {
            foreach (var n in b.Code)
                switch (n.Op)
                {
                    case Opc.VarSt when n.I >= np && n.I < nv: v[n.I] |= (byte)(n.A[0] is { Op: Opc.Const, X: null } ? 1 : 2); break;
                    case Opc.VarLd when n.I >= np && n.I < nv: v[n.I] |= 4; break;
                    case Opc.VarSt or Opc.VarLd when n.I >= np: found = true; break;
                    case Opc.Select when Plain(n.A[2]): found = true; break;
                    case Opc.Lo when n.L is LOp.MemoryCopy or LOp.MemoryFill: copies = true; break;
                    case Opc.Lo when n.A.Length > 0 && Array.TrueForAll(n.A, Plain): found = true; break;
                    case Opc.BrIf or Opc.Switch when n.A[0] is { Op: Opc.Const, X: null }: found = true; break;
                }
            if (found && copies) break;
        }
        for (int i = np; i < nv; i++) { if (v[i] == 5) found = true; v[i] = 0; }
        return found;
    }

    internal static bool Plain(Node n) => n.Op == Opc.Const && n.X == null && n.Kind is VK.I32 or VK.I64;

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
                    (repl ??= [])[n] = n.A[2].I != 0 ? n.A[0] : n.A[1];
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
