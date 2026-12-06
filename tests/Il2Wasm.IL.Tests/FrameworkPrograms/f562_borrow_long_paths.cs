// Shift 2 piece 2 (SHIFT-2.md 2.1, 2.2): paths of four to six steps (`w.A.B.C.D.Tag`), borrowed where the alias test
// decides proof 1 (three steps, with the type test). Stores to the same keys of other objects along the chain, and to the
// same object through an alias, at each depth; a list inside the chain (`w.L._items[i].Tag`).
using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;

sealed class Box { public long V; public Box(long v) { V = v; } }
sealed class N4 { public Box Tag; public N4(long v) { Tag = new Box(v); } }
sealed class N3 { public N4 D; public N3(long v) { D = new N4(v); } }
sealed class N2 { public N3 C; public N2(long v) { C = new N3(v); } }
sealed class N1 { public N2 B; public N1(long v) { B = new N2(v); } }
sealed class W { public N1 A; public List<N4> L = new(); public W(long v) { A = new N1(v); for (int i = 0; i < 3; i++) L.Add(new N4(v * 10 + i)); } }

static class Program
{
    static Box[] s_keep = new Box[48];
    static void Churn(int k) { for (int i = 0; i < s_keep.Length; i++) s_keep[i] = new Box(k * 1000 + i); }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static long Five(W w, W other)
    {
        var t = w.A.B.C.D.Tag;
        other.A.B.C.D.Tag = new Box(-1);
        other.A.B.C = new N3(-2);
        Churn(1);
        return t.V;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static long FiveAlias(W w, N2 mid, int depth)
    {
        var t = w.A.B.C.D.Tag;
        if (depth == 0) mid.C.D.Tag = new Box(-3);
        else if (depth == 1) mid.C.D = new N4(-4);
        else mid.C = new N3(-5);
        Churn(2 + depth);
        return t.V;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static long InList(W w, W other, int i)
    {
        long s = 0;
        var t = w.L[i].Tag;
        other.L[i].Tag = new Box(-6);
        Churn(6);
        s += t.V;
        var u = w.L[i].Tag;
        w.L[i] = new N4(-7);
        Churn(7);
        return s * 1000 + u.V;
    }

    static int Main()
    {
        var w = new W(4); var o = new W(5);
        Console.WriteLine("five " + Five(w, o) + " " + o.A.B.C.D.Tag.V);
        for (int d = 0; d < 3; d++) { var x = new W(10 + d); Console.WriteLine("alias " + d + " " + FiveAlias(x, x.A.B, d) + " " + x.A.B.C.D.Tag.V); }
        Console.WriteLine("list " + InList(w, o, 1) + " " + InList(w, w, 2) + " " + w.L[1].Tag.V);
        Console.WriteLine("keep " + s_keep[47].V);
        return 0;
    }
}
