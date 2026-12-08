#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using Il2Native.IL.Ir;

namespace Il2Native.IL.Lower;

/// <summary>
/// Null checks the program has already made. A field or length access of an object reference is checked by the lowering
/// (rt.nonnull: a NullReferenceException for null), once for every access; `while (n != null) { n.Value; n.Name; n = n.Next; }`
/// checked `n` three more times in each round, as the JIT and NativeAOT's LLVM do not (they know it). A reference is known not
/// to be null where
///   - it is a new object, array, box or string literal;
///   - the branch that led here tested it (`v != null` taken, `v == null` not taken);
///   - an access of it, or a test, already came before on every path that reaches here (a successful access leaves it not null).
/// A forward flow over the blocks in reverse post-order: the set at a block is the intersection over its predecessors' (with the
/// facts of the edge); a block with a predecessor not yet seen (a loop's head) or in another exception region starts with none, so
/// every fact holds on all paths. The result: the access nodes whose operand needs no check. IL2NATIVE_NO_NULL_FACTS=1: none.
/// </summary>
static class NullFacts
{
    static readonly bool s_off = Environment.GetEnvironmentVariable("IL2NATIVE_NO_NULL_FACTS") == "1";
    /// <summary>IL2NATIVE_NULL_FACTS_BREAK=1 (SPEC 7 twin, the rule broken): the predecessors' facts united, not intersected
    /// (f1000 fails).</summary>
    static readonly bool s_break = Environment.GetEnvironmentVariable("IL2NATIVE_NULL_FACTS_BREAK") == "1";

    public static HashSet<Node> Compute(Body body)
    {
        var skip = new HashSet<Node>();
        if (s_off || body.Blocks.Count == 0) return skip;
        var order = ReversePostOrder(body);
        var rank = new Dictionary<Block, int>();
        for (int i = 0; i < order.Count; i++) rank[order[i]] = i;
        var outs = new Dictionary<Block, HashSet<Node>>();
        foreach (var b in order)
        {
            HashSet<Node> set;
            if (b == order[0] || b.Preds.Count == 0) set = [];
            else
            {
                set = new HashSet<Node>();
                bool first = true, none = false;
                foreach (var p in b.Preds)
                {
                    if (!outs.TryGetValue(p, out var po) || p.Region != b.Region || !rank.TryGetValue(p, out int rp) || rp >= rank[b]) { none = true; break; }
                    var facts = new HashSet<Node>(po);
                    if (EdgeFact(p, b) is { } ef) facts.Add(ef);
                    if (first) { set = facts; first = false; } else if (s_break) set.UnionWith(facts); else set.IntersectWith(facts);
                }
                if (none) set = [];
            }
            foreach (var n in b.Code)
            {
                switch (n.Op)
                {
                    case Opc.LdFld or Opc.StFld or Opc.LdFldA or Opc.LdLen when n.A.Length > 0 && n.A[0].Kind == VK.Ref:
                        if (set.Contains(n.A[0])) skip.Add(n);
                        set.Add(n.A[0]);
                        break;
                    case Opc.LdElem or Opc.StElem or Opc.LdElemA when n.A.Length > 0 && n.A[0].Kind == VK.Ref:
                        set.Add(n.A[0]);
                        break;
                    case Opc.NewObj or Opc.NewArr or Opc.Box or Opc.LdStr when n.Kind == VK.Ref && !(n.Op == Opc.Box && n.X is Internal.TypeSystem.TypeDesc bt && bt == bt.Context.UniversalCanonType):
                        set.Add(n);
                        break;
                }
            }
            outs[b] = set;
        }
        return skip;
    }

    /// <summary>The value the edge p → b proves not null, or null: p ends in the branch on a comparison of a reference with null.</summary>
    static Node? EdgeFact(Block p, Block b)
    {
        if (p.Term is not { Op: Opc.BrIf } t || p.Succs.Count != 2 || p.Succs[0] == p.Succs[1] || t.A.Length != 1) return null;
        var c = t.A[0];
        // (an exact type test that passed: the value is an object, not null; Ir/GuardedDevirt.cs)
        if (c.Op == Opc.TypeIs && c.A.Length == 1 && c.A[0].Kind == VK.Ref) return p.Succs[0] == b ? c.A[0] : null;
        if (c.Op != Opc.Cmp || c.A.Length != 2) return null;
        Node? v = c.A[1].Op == Opc.LdNull ? c.A[0] : c.A[0].Op == Opc.LdNull ? c.A[1] : null;
        if (v == null || v.Kind != VK.Ref) return null;
        var op = (CmpOp)c.Sub;
        // (taken is Succs[0]: the condition true)
        if (op is CmpOp.Ne or CmpOp.GtUn) return p.Succs[0] == b ? v : null;
        if (op == CmpOp.Eq) return p.Succs[1] == b ? v : null;
        return null;
    }

    static List<Block> ReversePostOrder(Body body)
    {
        var seen = new HashSet<Block>();
        var post = new List<Block>();
        var stack = new Stack<(Block b, int i)>();
        var entry = body.Blocks[0];
        seen.Add(entry);
        stack.Push((entry, 0));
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
        return post;
    }
}
