// An [InlineArray] struct of references counts every element, not the first only: the release and retain of a struct
// (rt.release_struct) went through the one declared field, so the other elements' objects were never freed. System.Linq's
// Where(...).ToList() and ToArray() keep their items in such a scratch buffer: one item leaked each. The live counts are
// .NET's (0 at the end). IL2WASM_NO_INLINE_ARRAY_COUNTS=1: as before.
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

    static int Main()
    {
        V0(); V1(); V2(); V3(); V4(); V5();
        for (int i = 0; i < 3; i++) { GC.Collect(); GC.WaitForPendingFinalizers(); }
        for (int k = 0; k < 6; k++) Console.WriteLine("v" + k + " " + Tracked.Live[k]);
        return 0;
    }
}
