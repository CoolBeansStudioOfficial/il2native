// An [InlineArray] struct of references counts every element, not the first only: the release and retain of a struct
// (rt.release_struct) went through the one declared field, so the other elements' objects were never freed. System.Linq's
// Where(...).ToList() and ToArray() keep their items in such a scratch buffer: one item leaked each. The live counts are
// .NET's (0 at the end). IL2NATIVE_NO_INLINE_ARRAY_COUNTS=1: as before.
// IL2NATIVE_INLINE_ARRAY_COUNTS_BREAK=1 is the same as the NO_ switch (off is unsound): items leak.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;

class Tracked
{
    public static readonly int[] Live = new int[16];
    readonly int _k;
    public Tracked(int k) { _k = k; Live[k]++; }
    ~Tracked() { Live[_k]--; }
}
class Node : Tracked { public Node Parent; public Node(int k) : base(k) { } }

[InlineArray(4)] struct Buf { public Node _e0; }

ref struct Builder
{
    Span<Node> _cur; int _n;
    public Builder(Span<Node> s) { _cur = s; _n = 0; }
    public void Add(Node x) { _cur[_n++] = x; }
    public List<Node> ToList() { var l = new List<Node>(); for (int i = 0; i < _n; i++) l.Add(_cur[i]); return l; }
}

static class Program
{
    [MethodImpl(MethodImplOptions.NoInlining)] static void V0() { Buf scratch = default; var b = new Builder(scratch); b.Add(new Node(0)); b.Add(new Node(0)); var l = b.ToList(); }
    [MethodImpl(MethodImplOptions.NoInlining)] static void V1() { Buf scratch = default; Span<Node> s = scratch; s[0] = new Node(1); s[1] = new Node(1); s[3] = new Node(1); }
    [MethodImpl(MethodImplOptions.NoInlining)] static void V2() { Buf scratch = default; scratch[0] = new Node(2); scratch[1] = new Node(2); }
    [MethodImpl(MethodImplOptions.NoInlining)] static void V3() { var items = new List<Node> { new Node(3), new Node(3) }; var q = items.Where(n => n.Parent == null).ToList(); }
    [MethodImpl(MethodImplOptions.NoInlining)] static void V4() { var items = new List<Node> { new Node(4), new Node(4) }; var owner = new Node(4); var q = items.Where(n => n != owner).ToArray(); }
    [MethodImpl(MethodImplOptions.NoInlining)] static void V5() { var items = new List<Node> { new Node(5), new Node(5) }; var owner = new Node(5); var q = items.GroupBy(n => n.Parent == null ? 1 : 0).SelectMany(g => g.Select(n => (n, owner))).ToList(); }

    // (every place that counts a struct's references: a copy, an overwrite, a clear, a box, a field of an object, an array of them)
    sealed class Holder { public Buf B; public int X; }
    [MethodImpl(MethodImplOptions.NoInlining)] static void V6() { Buf a = default; a[0] = new Node(6); a[2] = new Node(6); a[3] = new Node(6); Buf b = a; b[1] = new Node(6); a = default; }
    [MethodImpl(MethodImplOptions.NoInlining)] static void V7() { Buf a = default; a[1] = new Node(7); a[3] = new Node(7); Buf b = default; b[0] = new Node(7); b = a; }
    [MethodImpl(MethodImplOptions.NoInlining)] static void V8() { var h = new Holder(); h.B[0] = new Node(8); h.B[1] = new Node(8); h.B[3] = new Node(8); }
    [MethodImpl(MethodImplOptions.NoInlining)] static void V9() { Buf a = default; a[0] = new Node(9); a[2] = new Node(9); object o = a; a = default; var c = (Buf)o; }
    [MethodImpl(MethodImplOptions.NoInlining)] static void V10() { var arr = new Buf[3]; for (int i = 0; i < 3; i++) { arr[i][0] = new Node(10); arr[i][2] = new Node(10); } arr[1] = default; }
    [MethodImpl(MethodImplOptions.NoInlining)] static void V11() { var l = new List<Buf>(); for (int i = 0; i < 3; i++) { Buf b = default; b[1] = new Node(11); b[3] = new Node(11); l.Add(b); } l.RemoveAt(0); }
    [MethodImpl(MethodImplOptions.NoInlining)] static Buf Make(int k) { Buf b = default; b[0] = new Node(k); b[3] = new Node(k); return b; }
    [MethodImpl(MethodImplOptions.NoInlining)] static void V12() { var x = Make(12); var y = Make(12); x = y; }
    [MethodImpl(MethodImplOptions.NoInlining)] static void V13() { var h = new Holder(); h.B = Make(13); h.B = Make(13); var h2 = new Holder { B = h.B }; }

    static int Main()
    {
        V0(); V1(); V2(); V3(); V4(); V5(); V6(); V7(); V8(); V9(); V10(); V11(); V12(); V13();
        for (int i = 0; i < 3; i++) { GC.Collect(); GC.WaitForPendingFinalizers(); }
        for (int k = 0; k < 14; k++) Console.WriteLine("v" + k + " " + Tracked.Live[k]);
        return 0;
    }
}
