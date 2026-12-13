#nullable enable
using System;
using System.Collections.Generic;

namespace Il2Native.IL.Ir;

/// <summary>The immediate dominators of the blocks reachable from a body's entry (LowVerifier.Dominators: exception edges
/// included), in arrays by the blocks' places in the body's list, with each block's interval in the dominator tree, so that
/// whether one block dominates another is two comparisons and no lookup. Made for the body as it is: a block added since is
/// not in it (ContainsKey is false). A body whose list the arrays cannot number (a successor or a handler's entry not in
/// the list) has the dictionaries' answer instead (LowVerifier.DominatorsByDictionaries); the answers are the same, as the
/// immediate dominators of a graph are one tree whichever order they are found in.</summary>
public sealed class Dominance
{
    readonly Block[]? _blocks;
    readonly Dictionary<Block, int>? _slot;
    readonly int[]? _idom, _pre, _post;
    readonly Dictionary<Block, Block>? _dict;

    Dominance(Dictionary<Block, Block> dict) => _dict = dict;

    Dominance(Block[] blocks, Dictionary<Block, int>? slot, int[] idom, int[] pre, int[] post)
    {
        _blocks = blocks; _slot = slot; _idom = idom; _pre = pre; _post = post;
    }

    int Slot(Block b)
    {
        if (_slot != null) return _slot.TryGetValue(b, out int s) ? s : -1;
        return (uint)b.Id < (uint)_blocks!.Length && _blocks[b.Id] == b ? b.Id : -1;
    }

    /// <summary>The block is reached from the entry.</summary>
    public bool ContainsKey(Block b)
    {
        if (_dict != null) return _dict.ContainsKey(b);
        int s = Slot(b);
        return s >= 0 && _idom![s] >= 0;
    }

    /// <summary>The block's immediate dominator (the entry's: itself), or null when no path reaches it.</summary>
    public Block? Idom(Block b)
    {
        if (_dict != null) return _dict.GetValueOrDefault(b);
        int s = Slot(b);
        return s >= 0 && _idom![s] >= 0 ? _blocks![_idom[s]] : null;
    }

    /// <summary>The immediate dominator of a block a path reaches (as the dictionary's indexer: none, KeyNotFoundException).</summary>
    public Block this[Block b] => Idom(b) ?? throw new KeyNotFoundException($"{b} is not reached from the entry");

    /// <summary>Whether every path from the entry to b goes through a (a block dominates itself; nothing dominates a block no
    /// path reaches but itself).</summary>
    public bool Dominates(Block a, Block b)
    {
        if (a == b) return true;
        if (_dict != null)
        {
            for (var x = b; ;)
            {
                if (x == a) return true;
                if (!_dict.TryGetValue(x, out var d) || d == x) return false;
                x = d;
            }
        }
        int sb = Slot(b);
        if (sb < 0 || _idom![sb] < 0) return false;
        int sa = Slot(a);
        if (sa < 0 || _idom[sa] < 0) return false;
        return _pre![sa] <= _pre[sb] && _post![sb] <= _post[sa];
    }

    [ThreadStatic] static Scratch? t_scratch;

    sealed class Scratch
    {
        public int[] Head = new int[64], Next = new int[256], To = new int[256], Order = new int[64], Index = new int[64], Stack = new int[64], StackEdge = new int[64];
        public int[] PredHead = new int[64], PredNext = new int[256], PredFrom = new int[256];

        public void Ensure(int blocks, int edges)
        {
            if (Head.Length < blocks)
            {
                int n = Math.Max(blocks, Head.Length * 2);
                Head = new int[n]; Order = new int[n]; Index = new int[n]; Stack = new int[n]; StackEdge = new int[n]; PredHead = new int[n];
            }
            if (Next.Length < edges)
            {
                int n = Math.Max(edges, Next.Length * 2);
                Next = new int[n]; To = new int[n]; PredNext = new int[n]; PredFrom = new int[n];
            }
        }
    }

    public static Dominance Of(Body body)
    {
        var list = body.Blocks;
        int n = list.Count;
        var blocks = list.ToArray();
        Dictionary<Block, int>? slot = null;
        for (int i = 0; i < n; i++)
            if (blocks[i].Id != i)
            {
                slot = new Dictionary<Block, int>(n);
                for (int k = 0; k < n; k++) slot[blocks[k]] = k;
                break;
            }
        int SlotOf(Block b)
        {
            if (slot != null) return slot.TryGetValue(b, out int s) ? s : -1;
            return (uint)b.Id < (uint)n && blocks[b.Id] == b ? b.Id : -1;
        }
        // (each block's successors with the exception edges, in LowVerifier's order: a successor, then the handlers of the
        // tries it is in, innermost first; the entry's own tries' handlers last)
        int edges = 0;
        foreach (var b in blocks)
        {
            foreach (var s in b.Succs) { edges++; for (var r = s.Region; r != null; r = r.Parent) if (r.Kind == RegionKind.Try) edges += r.Handlers.Count; }
        }
        for (var r = blocks[0].Region; r != null; r = r.Parent) if (r.Kind == RegionKind.Try) edges += r.Handlers.Count;
        var sc = t_scratch ??= new Scratch();
        sc.Ensure(n, edges);
        var head = sc.Head; var next = sc.Next; var to = sc.To;
        int e = 0;
        bool ok = true;
        // (edges pushed in reverse so that each block's list reads in order)
        void Add(int from, Block t)
        {
            int s = SlotOf(t);
            if (s < 0) { ok = false; return; }
            to[e] = s; next[e] = head[from]; head[from] = e; e++;
        }
        var tmp = new List<Block>();
        for (int i = 0; i < n; i++)
        {
            head[i] = -1;
            var b = blocks[i];
            tmp.Clear();
            foreach (var s in b.Succs)
            {
                tmp.Add(s);
                for (var r = s.Region; r != null; r = r.Parent)
                    if (r.Kind == RegionKind.Try) foreach (var h in r.Handlers) tmp.Add(h.Entry);
            }
            if (i == 0)
                for (var r = b.Region; r != null; r = r.Parent)
                    if (r.Kind == RegionKind.Try) foreach (var h in r.Handlers) tmp.Add(h.Entry);
            for (int k = tmp.Count - 1; k >= 0 && ok; k--) Add(i, tmp[k]);
            if (!ok) break;
        }
        if (!ok || n == 0) return new Dominance(LowVerifier.DominatorsByDictionaries(body));
        // reverse post-order from the entry (depth first), and the predecessors along the edges walked
        var index = sc.Index; var stack = sc.Stack; var stackEdge = sc.StackEdge; var order = sc.Order;
        var predHead = sc.PredHead; var predNext = sc.PredNext; var predFrom = sc.PredFrom;
        for (int i = 0; i < n; i++) { index[i] = -1; predHead[i] = -1; }
        int pe = 0, post = 0, sp = 0;
        const int Seen = -2;
        index[0] = Seen; stack[sp] = 0; stackEdge[sp] = head[0]; sp++;
        while (sp > 0)
        {
            int b = stack[sp - 1], ed = stackEdge[sp - 1];
            if (ed >= 0)
            {
                stackEdge[sp - 1] = next[ed];
                int s = to[ed];
                predFrom[pe] = b; predNext[pe] = predHead[s]; predHead[s] = pe; pe++;
                if (index[s] == -1) { index[s] = Seen; stack[sp] = s; stackEdge[sp] = head[s]; sp++; }
            }
            else { sp--; order[post++] = b; }
        }
        // (order[] is post-order; rpo index = post - 1 - position)
        int count = post;
        var rpo = new int[count];
        for (int i = 0; i < count; i++) { rpo[i] = order[count - 1 - i]; index[rpo[i]] = i; }
        var idom = new int[n];
        Array.Fill(idom, -1);
        idom[0] = 0;
        for (bool changed = true; changed;)
        {
            changed = false;
            for (int i = 1; i < count; i++)
            {
                int b = rpo[i];
                int nd = -1;
                for (int p = predHead[b]; p >= 0; p = predNext[p])
                {
                    int x = predFrom[p];
                    if (idom[x] < 0) continue;
                    if (nd < 0) { nd = x; continue; }
                    int y = nd;
                    while (x != y)
                    {
                        while (index[x] > index[y]) x = idom[x];
                        while (index[y] > index[x]) y = idom[y];
                    }
                    nd = x;
                }
                if (nd >= 0 && idom[b] != nd) { idom[b] = nd; changed = true; }
            }
        }
        // the dominator tree's intervals (pre and post numbers of a depth-first walk of it)
        var childHead = new int[n]; var childNext = new int[n];
        Array.Fill(childHead, -1);
        for (int i = count - 1; i >= 1; i--) { int b = rpo[i]; if (idom[b] >= 0) { childNext[b] = childHead[idom[b]]; childHead[idom[b]] = b; } }
        var pre = new int[n]; var postN = new int[n];
        int clock = 0;
        sp = 0;
        stack[sp] = 0; stackEdge[sp] = childHead[0]; sp++; pre[0] = clock++;
        while (sp > 0)
        {
            int c = stackEdge[sp - 1];
            if (c >= 0) { stackEdge[sp - 1] = childNext[c]; pre[c] = clock++; stack[sp] = c; stackEdge[sp] = childHead[c]; sp++; }
            else { postN[stack[sp - 1]] = clock++; sp--; }
        }
        return new Dominance(blocks, slot, idom, pre, postN);
    }
}
