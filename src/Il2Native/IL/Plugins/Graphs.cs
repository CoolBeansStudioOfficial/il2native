#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using Il2Native.IL.Ir;

namespace Il2Native.IL.Plugins;

/// <summary>A natural loop of a method's control-flow graph: a back edge's header and the blocks that reach the back
/// edge's source without passing through the header.</summary>
public sealed class Loop
{
    public Block Header = null!;
    public readonly HashSet<Block> Blocks = [];
    /// <summary>The blocks with a back edge to the header.</summary>
    public readonly List<Block> Latches = [];
    public Loop? Parent;
    public bool Contains(Node n) => Blocks.Contains(n.Block);
    public override string ToString() => "loop@" + Header;
}

/// <summary>(Version 8.) A method's control-flow graph over its IR blocks (exception handlers are entered from no
/// block: each handler's entry is a root of its own): reverse post-order, dominators, post-dominators (to a virtual
/// exit that every block without successors, and every block that cannot reach one, goes to), control dependence, and
/// natural loops.</summary>
public sealed class ControlFlow
{
    public readonly Body Body;
    /// <summary>The blocks reachable from the entry and the handlers' entries, in reverse post-order.</summary>
    public readonly IReadOnlyList<Block> Order;
    readonly Dictionary<Block, int> _rpo = new();
    readonly Dictionary<Block, Block?> _idom = new();
    readonly Dictionary<Block, Block?> _ipdom = new();
    readonly Dictionary<Block, List<(Block From, int Edge)>> _cd = new();
    public readonly IReadOnlyList<Loop> Loops;

    internal ControlFlow(Body body)
    {
        Body = body;
        var roots = new List<Block> { body.Blocks[0] };
        foreach (var r in body.Regions) if (r.IsHandler || r.Kind == RegionKind.Filter) roots.Add(r.Entry);
        foreach (var b in body.Blocks) if (b.Preds.Count == 0 && !roots.Contains(b)) roots.Add(b);
        var post = new List<Block>();
        var seen = new HashSet<Block>();
        foreach (var root in roots) Dfs(root, b => b.Succs, seen, post);
        post.Reverse();
        Order = post;
        for (int i = 0; i < post.Count; i++) _rpo[post[i]] = i;
        Dominators(post, roots, b => b.Preds, _idom, _rpo);
        PostDominators();
        ControlDependence();
        Loops = FindLoops();
    }

    static void Dfs(Block root, Func<Block, IEnumerable<Block>> next, HashSet<Block> seen, List<Block> post)
    {
        if (!seen.Add(root)) return;
        var stack = new Stack<(Block, IEnumerator<Block>)>();
        stack.Push((root, next(root).GetEnumerator()));
        while (stack.Count > 0)
        {
            var (b, it) = stack.Peek();
            if (it.MoveNext()) { if (seen.Add(it.Current)) stack.Push((it.Current, next(it.Current).GetEnumerator())); }
            else { stack.Pop(); post.Add(b); }
        }
    }

    /// <summary>Cooper, Harvey and Kennedy's iterative dominators over an order (roots first: their idom is null).</summary>
    static void Dominators(List<Block> order, List<Block> roots, Func<Block, IEnumerable<Block>> preds, Dictionary<Block, Block?> idom, Dictionary<Block, int> index)
    {
        var rootSet = roots.ToHashSet();
        foreach (var b in order) idom[b] = null;
        var done = new HashSet<Block>(roots.Where(index.ContainsKey));
        for (bool changed = true; changed;)
        {
            changed = false;
            foreach (var b in order)
            {
                if (rootSet.Contains(b)) continue;
                Block? d = null;
                foreach (var p in preds(b))
                {
                    if (!index.ContainsKey(p) || !done.Contains(p)) continue;
                    d = d == null ? p : Intersect(p, d, idom, index);
                }
                if (d != null && idom[b] != d) { idom[b] = d; done.Add(b); changed = true; }
            }
        }
    }

    static Block Intersect(Block a, Block b, Dictionary<Block, Block?> idom, Dictionary<Block, int> index)
    {
        while (a != b)
        {
            while (index[a] > index[b]) { var n = idom[a]; if (n == null) return b; a = n; }
            while (index[b] > index[a]) { var n = idom[b]; if (n == null) return a; b = n; }
        }
        return a;
    }

    static readonly Block s_exit = new() { Id = -1 };

    void PostDominators()
    {
        // (the reverse graph from a virtual exit: blocks without successors, and those that reach none, go to it)
        var canExit = new HashSet<Block>();
        var work = new Stack<Block>();
        foreach (var b in Order) if (b.Succs.Count == 0) { canExit.Add(b); work.Push(b); }
        while (work.Count > 0) foreach (var p in work.Pop().Preds) if (_rpo.ContainsKey(p) && canExit.Add(p)) work.Push(p);
        var exits = Order.Where(b => b.Succs.Count == 0 || !canExit.Contains(b) && b.Succs.All(s => !canExit.Contains(s))).ToList();
        IEnumerable<Block> RSucc(Block b) => b == s_exit ? exits : b.Preds.Where(_rpo.ContainsKey);
        IEnumerable<Block> RPred(Block b) => exits.Contains(b) ? b.Succs.Where(_rpo.ContainsKey).Append(s_exit) : b.Succs.Where(_rpo.ContainsKey);
        var post = new List<Block>();
        Dfs(s_exit, RSucc, new HashSet<Block>(), post);
        // (a block the reverse walk did not reach: in a loop with no exit edge that the rule above missed)
        foreach (var b in Order) if (!post.Contains(b)) post.Insert(0, b);
        post.Reverse();
        var index = new Dictionary<Block, int>();
        for (int i = 0; i < post.Count; i++) index[post[i]] = i;
        var ipdom = new Dictionary<Block, Block?>();
        Dominators(post, [s_exit], RPred, ipdom, index);
        foreach (var b in Order) _ipdom[b] = ipdom.GetValueOrDefault(b) is { } d && d != s_exit ? d : null;
    }

    void ControlDependence()
    {
        foreach (var x in Order)
        {
            if (x.Term is not { Op: Opc.BrIf or Opc.Switch }) continue;
            var stop = _ipdom[x];
            for (int e = 0; e < x.Succs.Count; e++)
            {
                var s = x.Succs[e];
                if (x.Succs.IndexOf(s) != e) continue; // (the same successor twice: no decision)
                for (var y = s; y != null && y != stop; y = _ipdom.GetValueOrDefault(y))
                {
                    if (!_cd.TryGetValue(y, out var l)) _cd[y] = l = [];
                    if (!l.Contains((x, e))) l.Add((x, e));
                    if (y == x) break;
                }
            }
        }
    }

    List<Loop> FindLoops()
    {
        var loops = new Dictionary<Block, Loop>();
        foreach (var b in Order)
            foreach (var s in b.Succs)
                if (Dominates(s, b))
                {
                    if (!loops.TryGetValue(s, out var l)) loops[s] = l = new Loop { Header = s };
                    l.Latches.Add(b);
                    l.Blocks.Add(s);
                    var work = new Stack<Block>();
                    if (l.Blocks.Add(b)) work.Push(b);
                    while (work.Count > 0) foreach (var p in work.Pop().Preds) if (_rpo.ContainsKey(p) && l.Blocks.Add(p)) work.Push(p);
                }
        var all = loops.Values.OrderBy(l => l.Blocks.Count).ToList();
        foreach (var l in all) l.Parent = all.FirstOrDefault(o => o != l && o.Blocks.Count >= l.Blocks.Count && o.Blocks.Contains(l.Header) && o.Blocks.IsSupersetOf(l.Blocks));
        return all.OrderBy(l => _rpo[l.Header]).ToList();
    }

    public bool IsReachable(Block b) => _rpo.ContainsKey(b);
    /// <summary>The immediate dominator (null for a root).</summary>
    public Block? ImmediateDominator(Block b) => _idom.GetValueOrDefault(b);
    /// <summary>The immediate post-dominator (null when it is the virtual exit).</summary>
    public Block? ImmediatePostDominator(Block b) => _ipdom.GetValueOrDefault(b);
    public bool Dominates(Block a, Block b)
    {
        for (Block? x = b; x != null; x = _idom.GetValueOrDefault(x)) if (x == a) return true;
        return false;
    }
    public bool PostDominates(Block a, Block b)
    {
        for (Block? x = b; x != null; x = _ipdom.GetValueOrDefault(x)) if (x == a) return true;
        return false;
    }
    /// <summary>The branches a block is control dependent on: (the branching block, the index of its successor taken).</summary>
    public IReadOnlyList<(Block From, int Edge)> ControlDependences(Block b) => _cd.TryGetValue(b, out var l) ? l : [];
    /// <summary>The innermost loop a block is in, or null.</summary>
    public Loop? LoopOf(Block b) => Loops.Where(l => l.Blocks.Contains(b)).OrderBy(l => l.Blocks.Count).FirstOrDefault();

    /// <summary>The conditions a block runs under in its method, outermost first: the transitive control dependences,
    /// each a branch's test and the way taken (several for a block reached under either of two branches).</summary>
    public IReadOnlyList<BranchCondition> ConditionsOf(Block b)
    {
        var r = new List<BranchCondition>();
        var seen = new HashSet<(Block, int)>();
        var work = new Queue<Block>();
        var visited = new HashSet<Block> { b };
        work.Enqueue(b);
        while (work.Count > 0)
        {
            var y = work.Dequeue();
            foreach (var (x, e) in ControlDependences(y))
            {
                if (!seen.Add((x, e))) continue;
                var t = x.Term!;
                r.Add(t.Op == Opc.BrIf ? new BranchCondition(t, t.A[0], e == 0) : new BranchCondition(t, t.A[0], true, e == x.Succs.Count - 1 ? -1 : e));
                if (visited.Add(x)) work.Enqueue(x);
            }
        }
        // (outermost first: by the branch's place in the order)
        return r.OrderBy(c => _rpo[c.Branch.Block]).ToList();
    }
}

/// <summary>The stores (VarSt) and address-takings (LocA) of a body's variables, as resolving a collection reads them (over either form).</summary>
interface ISlotUses<T>
{
    int AddressCount(int variable);
    IEnumerable<T> StoresOf(int variable);
}

/// <summary>(Version 8.) Def-use over a method's IR. SSA values are their own definitions (a node's operands are the
/// values it uses); the uses of each value; and for the IL locals and arguments that are variables (Body.Vars: written
/// in a protected region, or whose address is taken) their stores (VarSt), loads (VarLd) and address-takings (LocA).</summary>
public sealed class DefUse : ISlotUses<Node>
{
    int ISlotUses<Node>.AddressCount(int variable) => AddressesOf(variable).Count;
    IEnumerable<Node> ISlotUses<Node>.StoresOf(int variable) => StoresOf(variable);

    readonly Dictionary<Node, List<Node>> _uses = new();
    readonly Dictionary<long, List<Node>> _stores = new(), _loads = new(), _addresses = new();
    public readonly Body Body;

    internal DefUse(Body body)
    {
        Body = body;
        foreach (var b in body.Blocks)
            foreach (var n in b.Phis.Concat(b.Code))
            {
                foreach (var a in n.A) { if (!_uses.TryGetValue(a, out var l)) _uses[a] = l = []; if (!l.Contains(n)) l.Add(n); }
                var d = n.Op switch { Opc.VarSt => _stores, Opc.VarLd => _loads, Opc.LocA => _addresses, _ => null };
                if (d != null) { if (!d.TryGetValue(n.I, out var l)) d[n.I] = l = []; l.Add(n); }
            }
    }

    /// <summary>The operations that use a value as an operand (phis included).</summary>
    public IReadOnlyList<Node> UsesOf(Node value) => _uses.TryGetValue(value, out var l) ? l : [];
    /// <summary>The stores of a variable (its value operand is A[0]); a store at the entry is the argument's value.</summary>
    public IReadOnlyList<Node> StoresOf(int variable) => _stores.TryGetValue(variable, out var l) ? l : [];
    public IReadOnlyList<Node> LoadsOf(int variable) => _loads.TryGetValue(variable, out var l) ? l : [];
    /// <summary>The places a variable's address is taken (an out or ref argument writes through it).</summary>
    public IReadOnlyList<Node> AddressesOf(int variable) => _addresses.TryGetValue(variable, out var l) ? l : [];
    /// <summary>The definitions a value may come from through phis (the phi's incoming values, transitively; a non-phi
    /// value is its own).</summary>
    public IReadOnlyList<Node> Sources(Node value)
    {
        var r = new List<Node>();
        var seen = new HashSet<Node>();
        var work = new Stack<Node>();
        work.Push(value);
        while (work.Count > 0)
        {
            var n = work.Pop();
            if (!seen.Add(n)) continue;
            if (n.IsPhi) foreach (var a in n.A) work.Push(a);
            else r.Add(n);
        }
        return r;
    }
}
