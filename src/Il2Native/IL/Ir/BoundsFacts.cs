#nullable enable
using System;
using System.Collections.Generic;
using Internal.TypeSystem;

namespace Il2Native.IL.Ir;

/// <summary>
/// Array accesses whose index is proven in range: an <c>ldelem</c>, <c>stelem</c> or
/// <c>ldelema</c> needs neither its null check nor its bounds check when
/// <list type="bullet">
/// <item>the access is reached only after a branch that says <c>index &lt; array.Length</c> (a for loop's condition, a
/// guard before the access, any dominating edge), the index is not negative (a constant, a loop counter that starts
/// at a constant and only counts up by one under such a branch, or an unsigned comparison that says both), and the
/// array is the same value as the one whose length was compared (an array's length never changes; the
/// <c>ldlen</c> that was compared has itself checked the array for null); or
/// <item>the array is a <c>newarr</c> of constant length and the index is a constant or is compared with a constant
/// that is within it.</item>
/// </list>
/// Nothing here can change what a program does: an access that can fail keeps its checks. IL2NATIVE_NO_BOUNDS_FACTS=1
/// turns it off. The facts are over SSA values, so they hold wherever the branch's edge dominates.
/// </summary>
public static class BoundsFacts
{
    public static readonly bool Off = Environment.GetEnvironmentVariable("IL2NATIVE_NO_BOUNDS_FACTS") == "1";
    /// <summary>IL2NATIVE_BOUNDS_FACTS_BREAK=1 (test switch, the rule broken): a constant index up to the constant length,
    /// the length included, is in range.</summary>
    static readonly bool s_break = Environment.GetEnvironmentVariable("IL2NATIVE_BOUNDS_FACTS_BREAK") == "1";

    /// <summary>x &lt; y (signed, or unsigned), or when Y is null: x is not negative.</summary>
    readonly record struct Fact(Node X, Node? Y, bool Unsigned);

    sealed class Chain(Fact f, Chain? next) { public readonly Fact F = f; public readonly Chain? Next = next; }

    /// <summary>The access nodes (LdElem, LdElemA, StElem) of the body that need no checks.</summary>
    public static HashSet<Node> InBounds(Body body)
    {
        var result = new HashSet<Node>();
        if (Off || body.Blocks.Count == 0) return result;
        bool any = false;
        foreach (var b in body.Blocks)
            foreach (var n in b.Code) if (n.Op is Opc.LdElem or Opc.StElem or Opc.LdElemA) { any = true; break; }
        if (!any) return result;
        new Analysis(body).Run(result);
        return result;
    }

    /// <summary>The array an <c>ldlen</c> reads, when the node is a length (an ldlen, perhaps narrowed to int).</summary>
    public static Node? LengthOf(Node y)
    {
        if (y.Op == Opc.Conv && y.A.Length == 1 && (VK)y.Sub == VK.I32 && y.A[0].Op == Opc.LdLen) y = y.A[0];
        return y.Op == Opc.LdLen ? y.A[0] : null;
    }

    /// <summary>The constant length of an array made by a <c>newarr</c> (resolved through trivial phis), or -1.</summary>
    public static int ConstLength(Node arr)
    {
        arr = Resolve(arr);
        return arr.Op == Opc.NewArr && arr.A.Length == 1 && arr.A[0].Op == Opc.Const && arr.A[0].Kind == VK.I32 && arr.A[0].I is >= 0 and <= 0x3fffffff ? (int)arr.A[0].I : -1;
    }

    /// <summary>A phi that merges one value (and itself) is that value.</summary>
    public static Node Resolve(Node n)
    {
        for (int guard = 0; n.Op == Opc.Phi && guard < 16; guard++)
        {
            Node? only = null;
            bool ok = true;
            foreach (var a in n.A)
            {
                if (a == n || a == only) continue;
                if (only != null) { ok = false; break; }
                only = a;
            }
            if (!ok || only == null) break;
            n = only;
        }
        return n;
    }

    sealed class Analysis(Body body)
    {
        readonly Dictionary<Block, int> _idx = new();
        Block[] _rpo = [];
        int[] _idom = [];
        Chain?[] _facts = [];
        readonly Dictionary<Node, bool> _nonNeg = new();

        public void Run(HashSet<Node> result)
        {
            Order();
            Facts();
            foreach (var b in _rpo)
                foreach (var n in b.Code)
                {
                    if (n.Op is not (Opc.LdElem or Opc.StElem or Opc.LdElemA) || n.A.Length < 2 || n.A[1].Kind != VK.I32) continue;
                    if (Proven(n.A[0], n.A[1], _facts[_idx[b]])) result.Add(n);
                }
        }

        // reverse postorder from the entry, and the immediate dominators (Cooper, Harvey and Kennedy)
        void Order()
        {
            var seen = new HashSet<Block>();
            var post = new List<Block>();
            var stack = new Stack<(Block, int)>();
            var entry = body.Blocks[0];
            seen.Add(entry); stack.Push((entry, 0));
            while (stack.Count > 0)
            {
                var (b, i) = stack.Pop();
                if (i < b.Succs.Count)
                {
                    stack.Push((b, i + 1));
                    var s = b.Succs[i];
                    if (seen.Add(s)) stack.Push((s, 0));
                }
                else post.Add(b);
            }
            post.Reverse();
            _rpo = post.ToArray();
            for (int i = 0; i < _rpo.Length; i++) _idx[_rpo[i]] = i;
            _idom = new int[_rpo.Length];
            Array.Fill(_idom, -1);
            _idom[0] = 0;
            for (bool changed = true; changed;)
            {
                changed = false;
                for (int i = 1; i < _rpo.Length; i++)
                {
                    int nd = -1;
                    foreach (var p in _rpo[i].Preds)
                    {
                        if (!_idx.TryGetValue(p, out int pi) || _idom[pi] < 0) continue;
                        nd = nd < 0 ? pi : Intersect(pi, nd);
                    }
                    if (nd != _idom[i]) { _idom[i] = nd; changed = true; }
                }
            }
        }

        int Intersect(int a, int b)
        {
            while (a != b)
            {
                while (a > b) a = _idom[a];
                while (b > a) b = _idom[b];
            }
            return a;
        }

        // the facts that hold on entry to each block: those of its dominator, and those of the branch edge into it
        void Facts()
        {
            _facts = new Chain?[_rpo.Length];
            for (int i = 0; i < _rpo.Length; i++)
            {
                var b = _rpo[i];
                var f = i == 0 || _idom[i] < 0 ? null : _facts[_idom[i]];
                if (i > 0 && b.Preds.Count == 1 && _idx.ContainsKey(b.Preds[0]))
                {
                    var p = b.Preds[0];
                    if (p.Term is { Op: Opc.BrIf } t && t.A.Length == 1 && p.Succs.Count == 2 && p.Succs[0] != p.Succs[1])
                        f = Edge(t.A[0], p.Succs[0] == b, f);
                }
                _facts[i] = f;
            }
        }

        static Chain? Edge(Node c, bool taken, Chain? f)
        {
            if (c.Op != Opc.Cmp || c.A.Length != 2 || c.A[0].Kind != VK.I32 || c.A[1].Kind != VK.I32) return f;
            var a = c.A[0]; var b = c.A[1];
            var op = (CmpOp)c.Sub;
            // (a < b, as the edge says it: the true edge of a Lt, the false edge of a Ge)
            bool lessAB = taken ? op is CmpOp.Lt or CmpOp.LtUn : op is CmpOp.Ge or CmpOp.GeUn;
            bool lessBA = taken ? op is CmpOp.Gt or CmpOp.GtUn : op is CmpOp.Le or CmpOp.LeUn;
            bool uns = op is CmpOp.LtUn or CmpOp.GtUn or CmpOp.LeUn or CmpOp.GeUn;
            if (lessAB) f = new Chain(new Fact(a, b, uns), f);
            if (lessBA) f = new Chain(new Fact(b, a, uns), f);
            // (x >= c, or x > c, for a c that is not negative: x is not negative)
            if (!uns)
            {
                bool geAB = taken ? op is CmpOp.Ge : op is CmpOp.Lt;      // a >= b
                bool gtAB = taken ? op is CmpOp.Gt : op is CmpOp.Le;      // a > b
                if (b.Op == Opc.Const && (geAB && b.I >= 0 || gtAB && b.I >= -1)) f = new Chain(new Fact(a, null, false), f);
                bool geBA = taken ? op is CmpOp.Le : op is CmpOp.Gt;      // b >= a
                bool gtBA = taken ? op is CmpOp.Lt : op is CmpOp.Ge;      // b > a
                if (a.Op == Opc.Const && (geBA && a.I >= 0 || gtBA && a.I >= -1)) f = new Chain(new Fact(b, null, false), f);
            }
            return f;
        }

        bool Proven(Node arrNode, Node idxNode, Chain? facts)
        {
            var arr = Resolve(arrNode);
            var idx = Resolve(idxNode);
            int len = ConstLength(arr);
            if (idx.Op == Opc.Const) return len >= 0 && idx.I >= 0 && (idx.I < len || s_break && idx.I == len);
            for (var c = facts; c != null; c = c.Next)
            {
                var f = c.F;
                if (f.Y == null || Resolve(f.X) != idx) continue;
                var y = f.Y;
                bool bound = false;
                if (LengthOf(y) is { } ya && Resolve(ya) == arr) bound = true;
                else if (len >= 0 && Resolve(y) is { Op: Opc.Const } yc && yc.I >= 0 && yc.I <= len) bound = true;
                if (!bound) continue;
                if (f.Unsigned || NonNeg(idx, facts)) return true;
            }
            return false;
        }

        bool Neg(Node n, Chain? facts)
        {
            // a fact says it
            for (var c = facts; c != null; c = c.Next) if (c.F.Y == null && Resolve(c.F.X) == n) return true;
            return false;
        }

        bool NonNeg(Node idx, Chain? facts)
        {
            if (Neg(idx, facts)) return true;
            if (_nonNeg.TryGetValue(idx, out var known)) return known;
            var assumed = new HashSet<Node>();
            bool ok = NonNegValue(idx, assumed);
            _nonNeg[idx] = ok;
            if (ok) foreach (var a in assumed) _nonNeg[a] = true;
            return ok;
        }

        bool NonNegValue(Node v, HashSet<Node> assumed)
        {
            v = Resolve(v);
            switch (v.Op)
            {
                case Opc.Const: return v.Kind == VK.I32 && v.I >= 0;
                case Opc.LdLen: return true;
                case Opc.Conv: return (VK)v.Sub == VK.I32 && v.A.Length == 1 && v.A[0].Op == Opc.LdLen;
                case Opc.Cmp: return true;
                case Opc.Bin when v.Kind == VK.I32 && v.A.Length == 2 && !v.Ovf:
                    switch ((BinOp)v.Sub)
                    {
                        case BinOp.And: return v.A[0].Op == Opc.Const && v.A[0].I >= 0 || v.A[1].Op == Opc.Const && v.A[1].I >= 0;
                        case BinOp.ShrUn: return v.A[1].Op == Opc.Const && (v.A[1].I & 31) >= 1;
                        case BinOp.RemUn: return v.A[1].Op == Opc.Const && v.A[1].I is > 0 and <= int.MaxValue;
                    }
                    return false;
                case Opc.Phi:
                    if (!assumed.Add(v)) return true;
                    if (v.Kind != VK.I32 || assumed.Count > 8) return false;
                    foreach (var a in v.A)
                    {
                        var r = Resolve(a);
                        if (r == v) continue;
                        // (a counter's step: x + 1 where x is below something under the branch the step is in, so no wrap)
                        if (r.Op == Opc.Bin && (BinOp)r.Sub == BinOp.Add && !r.Ovf && r.Kind == VK.I32 && r.A.Length == 2)
                        {
                            Node? x = r.A[1].Op == Opc.Const && r.A[1].I == 1 ? r.A[0] : r.A[0].Op == Opc.Const && r.A[0].I == 1 ? r.A[1] : null;
                            if (x != null && _idx.TryGetValue(r.Block, out int bi) && Below(x, _facts[bi]) && NonNegValue(x, assumed)) continue;
                            return false;
                        }
                        if (!NonNegValue(r, assumed)) return false;
                    }
                    return true;
                default: return false;
            }
        }

        /// <summary>x &lt; something, signed, holds here (so x + 1 does not wrap).</summary>
        bool Below(Node x, Chain? facts)
        {
            x = Resolve(x);
            for (var c = facts; c != null; c = c.Next) if (c.F.Y != null && !c.F.Unsigned && Resolve(c.F.X) == x) return true;
            return false;
        }
    }
}
