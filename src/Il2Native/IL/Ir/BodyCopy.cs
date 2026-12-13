#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Reflection;

namespace Il2Native.IL.Ir;

/// <summary>An exact copy of a body: every block, node, region and variable with its id and fields, the same graph: a reader that
/// changes a body it does not own (the inliner's callees, ME-B.1) takes one.
/// The copy names every field of the IR's classes; a field added to one and not here is a compile-time error of the first copy
/// (the field counts are checked once), not a silent difference.</summary>
public static class BodyCopy
{
    static bool s_checked;

    public static Body Of(Body src)
    {
        if (!s_checked) { Check(); s_checked = true; }
        var vmap = new Dictionary<Var, Var>(ReferenceEqualityComparer.Instance);
        var rmap = new Dictionary<Region, Region>(ReferenceEqualityComparer.Instance);
        var bmap = new Dictionary<Block, Block>(ReferenceEqualityComparer.Instance);
        var nmap = new Dictionary<Node, Node>(ReferenceEqualityComparer.Instance);
        // (a low body's function is its own: the copy is of a high body, as the reach phase holds it)
        if (src.Stage != Stage.High) throw new InvalidOperationException("BodyCopy: a low-stage body (" + src.Method + ")");
        var dst = new Body { Method = src.Method, Stage = src.Stage, Function = src.Function, UsesLocAlloc = src.UsesLocAlloc, FiltersOnePass = src.FiltersOnePass };
        foreach (var v in src.Vars) { var c = new Var { Kind = v.Kind, Type = v.Type, InFrame = v.InFrame, ArgIndex = v.ArgIndex, Offset = v.Offset }; vmap[v] = c; dst.Vars.Add(c); }
        Region R(Region r)
        {
            if (rmap.TryGetValue(r, out var c)) return c;
            rmap[r] = c = new Region { Kind = r.Kind, CatchType = r.CatchType, Start = r.Start, End = r.End, Tag = r.Tag, CatchRef = r.CatchRef };
            return c;
        }
        Region? RN(Region? r) => r == null ? null : R(r);
        // (every block and node a reference reaches is copied, also one no longer in Blocks (a region's entry or a node's block that
        // a pass left): copied lazily, their references filled from a work list)
        var blocks = new List<Block>();
        var nodes = new List<Node>();
        Block B(Block b)
        {
            if (bmap.TryGetValue(b, out var c)) return c;
            bmap[b] = c = new Block { Id = b.Id, ILStart = b.ILStart, NoBranchFact = b.NoBranchFact };
            blocks.Add(b);
            return c;
        }
        Node N(Node n)
        {
            if (nmap.TryGetValue(n, out var c)) return c;
            nmap[n] = c = NodeOf(n);
            nodes.Add(n);
            return c;
        }
        foreach (var r in src.Regions) R(r);
        R(src.Root);
        foreach (var b in src.Blocks) dst.Blocks.Add(B(b));
        var args = new Node[src.Args.Length];
        for (int i = 0; i < args.Length; i++) args[i] = N(src.Args[i]);
        dst.Args = args;
        for (int bi = 0, ni = 0, ri = 0; bi < blocks.Count || ni < nodes.Count || ri < rmap.Count;)
        {
            for (; bi < blocks.Count; bi++)
            {
                var b = blocks[bi]; var c = bmap[b];
                c.Region = b.Region == null ? null! : R(b.Region);
                foreach (var n in b.Phis) c.Phis.Add(N(n));
                foreach (var n in b.Code) c.Code.Add(N(n));
                foreach (var x in b.Succs) c.Succs.Add(B(x));
                foreach (var x in b.Preds) c.Preds.Add(B(x));
            }
            for (; ni < nodes.Count; ni++)
            {
                var o = nodes[ni]; var c = nmap[o];
                var a = new Node[o.A.Length];
                for (int i = 0; i < a.Length; i++) a[i] = N(o.A[i]);
                c.A = a;
                if (o.Block != null) c.Block = B(o.Block);
            }
            // (regions are made by R as they are named; each one's references filled once)
            var regions = new List<Region>(rmap.Keys);
            for (; ri < regions.Count; ri++)
            {
                var o = regions[ri]; var c = rmap[o];
                c.Parent = RN(o.Parent);
                if (o.Entry != null) c.Entry = B(o.Entry);
                foreach (var h in o.Handlers) c.Handlers.Add(R(h));
                c.Try = RN(o.Try);
                c.Filter = RN(o.Filter);
                foreach (var ch in o.Children) c.Children.Add(R(ch));
                foreach (var x in o.Blocks) c.Blocks.Add(B(x));
            }
        }
        dst.Root = R(src.Root);
        foreach (var r in src.Regions) dst.Regions.Add(R(r));
        dst.SetNextId(src.ValueCount);
        dst.SetVersion(src.Version);
        return dst;
    }

    static Node NodeOf(Node n) => new()
    {
        Op = n.Op, Kind = n.Kind, SType = n.SType, Type = n.Type, X = n.X, I = n.I, D = n.D, Sub = n.Sub, Ovf = n.Ovf, Unsigned = n.Unsigned,
        Small = n.Small, Volatile = n.Volatile, NonNullThis = n.NonNullThis, Id = n.Id, ILOffset = n.ILOffset, Inl = n.Inl, Moves = n.Moves,
        L = n.L, Pos = n.Pos, Scope = n.Scope, Cause = n.Cause, Probes = n.Probes,
    };

    /// <summary>The IR's classes have the fields this copy names (with the hash and, for Body, the id counter).</summary>
    static void Check()
    {
        // (ME-D.1: annotated, so the compiler compiled ahead of time keeps the metadata of every field of the classes counted; without it
        // NativeAOT keeps none for reflection, and the counts are wrong)
        static int Count([DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicFields | DynamicallyAccessedMemberTypes.NonPublicFields)] Type t) => t.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic).Length;
        // (Node: 24 named + the hash + Fx; Block: 8 + the hash + Fx; Region: 13; Var: 5; Body: 10 + the id counter + the edit count. Fx, the
        // flat row a node or block was made from (FlatToNodes), is not copied: a copy is made from no flat body, and nothing solves it)
        if (Count(typeof(Node)) != 26 || Count(typeof(Block)) != 10 || Count(typeof(Region)) != 13 || Count(typeof(Var)) != 5 || Count(typeof(Body)) != 12)
            throw new InvalidOperationException($"BodyCopy: the IR's fields changed (Node {Count(typeof(Node))}, Block {Count(typeof(Block))}, Region {Count(typeof(Region))}, Var {Count(typeof(Var))}, Body {Count(typeof(Body))}): copy the new ones");
    }
}
