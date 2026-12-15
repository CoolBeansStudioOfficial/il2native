#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using Il2Native.IL.Ir;

namespace Il2Native.IL.Lower;

/// <summary>A node of one level's graph when a region's code is lowered: a block of the region, or a try region
/// nested in it with its handlers (a compound, whose successors are the targets its leaves go to).</summary>
abstract class SNode
{
    public readonly List<SNode> Succs = [];
    public readonly List<SNode> Preds = [];
    public int Rpo = -1;
}

sealed class BNode(FBlock b) : SNode { public readonly FBlock B = b; public override string ToString() => B.ToString(); }

sealed class TNode(FRegion t) : SNode
{
    public readonly FRegion Try = t;
    /// <summary>The blocks outside the try and its handlers that they leave to, in a fixed order.</summary>
    public readonly List<FBlock> Exits = [];
    public override string ToString() => "try@" + Try.Start.ToString("x");
}

/// <summary>A branch out of the level being structured (a leave of a try body or a handler).</summary>
sealed class XNode(FBlock target) : SNode { public readonly FBlock Target = target; public override string ToString() => "exit " + Target; }

/// <summary>One region's code as a graph: its blocks and the compounds of the try regions directly inside it.</summary>
sealed class Level
{
    public readonly FRegion Region;
    public readonly SNode Entry;
    public readonly List<SNode> Nodes = [];
    readonly Dictionary<FBlock, BNode> _blocks = new();
    readonly Dictionary<FRegion, TNode> _tries = new();
    readonly Dictionary<FBlock, XNode> _exits = new();

    /// <summary>The level of a region: its own blocks; for a try, its blocks and not its handlers (the compound holds them).</summary>
    public Level(FRegion region, FBlock entry)
    {
        Region = region;
        Entry = Map(entry);
        var work = new Stack<SNode>();
        var seen = new HashSet<SNode> { Entry };
        work.Push(Entry);
        while (work.Count > 0)
        {
            var n = work.Pop();
            if (n is XNode) continue;
            Nodes.Add(n);
            // (a target met again does nothing (its node is in Succs, and seen): no Distinct, and a block's successors by index)
            if (n is BNode bn)
            {
                var ss = bn.B.Succs;
                for (int q = 0; q < ss.Count; q++)
                {
                    var s = Map(ss[q]);
                    if (!n.Succs.Contains(s)) { n.Succs.Add(s); s.Preds.Add(n); }
                    if (seen.Add(s)) work.Push(s);
                }
            }
            else if (n is TNode tn)
                foreach (var tb in tn.Exits)
                {
                    var s = Map(tb);
                    if (!n.Succs.Contains(s)) { n.Succs.Add(s); s.Preds.Add(n); }
                    if (seen.Add(s)) work.Push(s);
                }
        }
        Order();
    }

    /// <summary>The level's node a branch to this block goes to.</summary>
    public SNode Map(FBlock t)
    {
        if (t.Region == Region) return _blocks.TryGetValue(t, out var bn) ? bn : _blocks[t] = new BNode(t);
        // the region directly inside this one that holds the target
        FRegion c = t.Region;
        while (!c.IsNull && c.Parent != Region) c = c.Parent;
        if (c.IsNull || !Region.Contains(t.Region)) return _exits.TryGetValue(t, out var x) ? x : _exits[t] = new XNode(t);
        if (c.Kind == RegionKind.Try)
        {
            if (_tries.TryGetValue(c, out var tn)) return tn;
            tn = new TNode(c);
            _tries[c] = tn;
            // each part's leaves: the try body's, and each handler's (a catch may leave back to its own try's start)
            var parts = new List<FRegion> { c };
            foreach (var h in c.Handlers) { if (!h.Filter.IsNull) parts.Add(h.Filter); parts.Add(h); }
            foreach (var part in parts)
            {
                var inside = Ownership.BlocksWithin(part).ToHashSet();
                foreach (var b in inside.OrderBy(b => b.Id))
                    foreach (var s in b.Succs)
                        if (!inside.Contains(s) && !tn.Exits.Contains(s)) tn.Exits.Add(s);
            }
            return tn;
        }
        // (a handler's code is reached only through its try)
        throw new InvalidProgramException($"a branch into the handler at IL_{c.Start:x4}");
    }

    void Order()
    {
        // reverse postorder
        var post = new List<SNode>();
        var seen = new HashSet<SNode>();
        void Dfs(SNode n)
        {
            seen.Add(n);
            foreach (var s in n.Succs) if (s is not XNode && !seen.Contains(s)) Dfs(s);
            post.Add(n);
        }
        Dfs(Entry);
        post.Reverse();
        Nodes.Clear();
        Nodes.AddRange(post);
        for (int i = 0; i < Nodes.Count; i++) Nodes[i].Rpo = i;
    }
}
