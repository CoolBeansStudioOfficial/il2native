// EXPECTED TO FAIL (on record): k3 leaves 7 live (.NET 0): OrderByDescending.GroupBy.SelectMany((n, owner)).ToDictionary with owner.Tag = the dictionary. The acyclic leaks (k2 and k4) were an InlineArray count bug, fixed on claude/speed (ba8c5db4, in this branch). Probe for c127 / c205 "linq".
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
class Node : Tracked { public object Tag; public Node Parent; public List<Node> Kids = new(); public Node(int k) : base(k) { } }

static class P
{
    [MethodImpl(MethodImplOptions.NoInlining)] static void A() { var owner = new Node(0); var d = new Dictionary<Node, Node>(); for (int i = 0; i < 4; i++) d[new Node(0)] = owner; owner.Tag = d; }
    [MethodImpl(MethodImplOptions.NoInlining)] static void B() { var items = Enumerable.Range(0, 6).Select(i => new Node(1) { Tag = i }).ToList(); var owner = new Node(1); var d = items.ToDictionary(n => n, n => owner); owner.Tag = d; }
    [MethodImpl(MethodImplOptions.NoInlining)] static void C() { var items = Enumerable.Range(0, 6).Select(i => new Node(2) { Tag = i }).ToList(); var owner = new Node(2); var p = items.Where(n => (int)n.Tag % 2 == 0).Select(n => (n, owner)).ToList(); owner.Tag = p; }
    [MethodImpl(MethodImplOptions.NoInlining)] static void D() { var items = Enumerable.Range(0, 6).Select(i => new Node(3) { Tag = i }).ToList(); var owner = new Node(3); var p = items.OrderByDescending(n => (int)n.Tag).GroupBy(n => (int)n.Tag % 3).SelectMany(g => g.Select(n => (n, owner))).ToDictionary(q => q.n, q => q.owner); owner.Tag = p; }
    [MethodImpl(MethodImplOptions.NoInlining)] static void E() { var items = Enumerable.Range(0, 6).Select(i => new Node(4) { Tag = i }).ToList(); var owner = new Node(4); var p = items.OrderByDescending(n => (int)n.Tag).GroupBy(n => (int)n.Tag % 3).SelectMany(g => g.Select(n => (n, owner))).ToList(); }
    [MethodImpl(MethodImplOptions.NoInlining)] static void F() { var items = new List<Node>(); for (int i = 0; i < 6; i++) items.Add(new Node(5) { Tag = i }); var owner = new Node(5); var d = new Dictionary<Node, Node>(); foreach (var n in items) d[n] = owner; owner.Tag = d; }
    [MethodImpl(MethodImplOptions.NoInlining)] static void G() { var owner = new Node(6); var p = new List<(Node, Node)>(); p.Add((new Node(6), owner)); p.Add((new Node(6), owner)); owner.Tag = p; }
    [MethodImpl(MethodImplOptions.NoInlining)] static void H() { var owner = new Node(7); var arr = new (Node, Node)[2]; arr[0] = (new Node(7), owner); arr[1] = (new Node(7), owner); owner.Tag = arr; }
    [MethodImpl(MethodImplOptions.NoInlining)] static void I() { var items = new List<Node> { new Node(8), new Node(8) }; var owner = new Node(8); var p = items.Select(n => (n, owner)).ToList(); owner.Tag = p; }
    [MethodImpl(MethodImplOptions.NoInlining)] static void J() { var items = new List<Node> { new Node(9), new Node(9) }; var owner = new Node(9); var p = items.OrderByDescending(n => n.Parent == null ? 1 : 0).ToList(); }
    [MethodImpl(MethodImplOptions.NoInlining)] static void K() { var items = new List<Node> { new Node(10), new Node(10) }; var g = items.GroupBy(n => n.Parent == null ? 1 : 0).ToList(); }
    [MethodImpl(MethodImplOptions.NoInlining)] static void L() { var items = new List<Node> { new Node(11), new Node(11) }; var owner = new Node(11); var q = items.GroupBy(n => n.Parent == null ? 1 : 0).SelectMany(g => g.Select(n => (n, owner))).ToList(); }
    static void Main()
    {
        A(); B(); C(); D(); E(); F(); G(); H(); I(); J(); K(); L();
        for (int i = 0; i < 3; i++) { GC.Collect(); GC.WaitForPendingFinalizers(); }
        for (int k = 0; k < 12; k++) Console.WriteLine("k" + k + " " + Tracked.Live[k]);
    }
}
