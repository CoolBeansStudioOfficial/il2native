#nullable enable
using System.Collections.Generic;

namespace Il2Native.IL.Ir;

/// <summary>TEMPORARY (docs/MIDDLE-END-REARCH.md): the one boundary between the flat IR, which import, the engine's scan, the solve, the
/// plan and lowering read, and the Node form only the plugins' view of a method (PluginContext.BodyOf) and the importer's
/// test (ImporterChecks, Take) still read; no job reads it (PureCalls only advances the hash sequence past a body, Skip). It makes the Node
/// body the Node import made: the same blocks in the same order with the same ids, the same phis, code and edges in the same order,
/// regions, variables and arguments, and each node and block the hash the Node import's HashSeq gave it (its birth in the flat body
/// counted from the body's HashBase), so what downstream keys by them iterates as before.</summary>
public static class FlatToNodes
{
    /// <summary>The Node form of a flat body made by this thread's import (the hash sequence advanced past it), the flat body released.</summary>
    public static Body Take(FBody f)
    {
        try { return ToBody(f, advance: true); }
        finally { f.Release(); }
    }

    /// <summary>A flat body made by this thread's import whose Node form is never made: the thread's hash sequence advanced as making it
    /// would have advanced it, so the Node bodies made after it on the thread hash as they did.</summary>
    public static void Skip(FBody f) => HashSeq.Restore(f.HashBase + f.Births);

    /// <summary>The Node form of a flat body. <paramref name="advance"/>: the thread's hash sequence is left where the Node import would
    /// have left it (the import's own thread, in its seeded window).</summary>
    public static Body ToBody(FBody f, bool advance = false) => ToBody(f, out _, advance);

    /// <summary>The Node form of a flat body, and each flat node's Node by index (<paramref name="map"/>; null: a node no list reaches).</summary>
    static Body ToBody(FBody f, out Node?[] map, bool advance)
    {
        var body = new Body { Method = f.Method, UsesLocAlloc = f.UsesLocAlloc, FiltersOnePass = f.FiltersOnePass };
        body.SetNextId(f.ValueCount);
        body.SetVersion(f.Version);
        int hb = f.HashBase;
        var nodes = new Node?[f.NodeCount];
        var blocks = new Block?[f.BlockCount];
        var regions = new Region?[f.RegionCount];

        // (each block made, in the order made: those not in the body's list (a region's entry the import never filled) get their
        // lists here, as the Node import's objects kept theirs)
        var madeBlocks = new List<int>(f.BlockCount);
        Block BlockOf(FBlock b)
        {
            if (blocks[b.Ix] is { } x) return x;
            madeBlocks.Add(b.Ix);
            x = blocks[b.Ix] = new Block(HashSeq.At(hb + b.Birth + 1)) { Id = b.Id, ILStart = b.ILStart, NoBranchFact = b.NoBranchFact };
            return x;
        }
        Region? RegionOf(FRegion r) => r.IsNull ? null : regions[r.Ix] ??= new Region { Kind = r.Kind, Start = r.Start, End = r.End, CatchType = r.CatchType };

        // (rows first, in the order made, so operands made later find them; then the fields that name other rows, each node once)
        var made = new List<int>(f.NodeCount);
        Node? NodeOf(FNode n)
        {
            if (n.IsNull) return null;
            if (nodes[n.Ix] is { } x) return x;
            made.Add(n.Ix);
            return nodes[n.Ix] = new Node(HashSeq.At(hb + n.Birth + 1))
            {
                Op = n.Op, Kind = n.Kind, SType = n.SType, Type = n.Type, X = n.X, I = n.I, D = n.D, Sub = n.Sub, Small = n.Small,
                Ovf = n.Ovf, Unsigned = n.Unsigned, Volatile = n.Volatile, NonNullThis = n.NonNullThis, Id = n.Id, ILOffset = n.ILOffset, Inl = n.Inl,
                Moves = n.Moves,
            };
        }
        var listed = new bool[f.BlockCount];
        foreach (var b in f.Blocks)
        {
            listed[b.Ix] = true;
            BlockOf(b);
            foreach (var n in b.Phis) NodeOf(n);
            foreach (var n in b.Code) NodeOf(n);
        }
        foreach (var n in f.Args) NodeOf(n);

        foreach (var r in f.Regions) body.Regions.Add(RegionOf(r)!);
        for (int i = 0; i < f.RegionCount; i++)
        {
            if (regions[i] is not { } x) continue;
            var r = new FRegion(f, i);
            x.Parent = RegionOf(r.Parent);
            if (!r.Entry.IsNull) x.Entry = BlockOf(r.Entry);
            x.Try = RegionOf(r.Try);
            x.Filter = RegionOf(r.Filter);
            foreach (var h in r.Handlers) x.Handlers.Add(RegionOf(h)!);
            foreach (var c in r.Children) x.Children.Add(RegionOf(c)!);
            foreach (var b in r.Blocks) x.Blocks.Add(BlockOf(b));
        }
        body.Root = RegionOf(f.Root)!;

        // (the nodes' operands and blocks, and the lists of the blocks outside the body's list, until nothing new is made)
        for (int j = 0, k = 0; j < made.Count || k < madeBlocks.Count;)
        {
            if (j < made.Count)
            {
                int i = made[j++];
                var x = nodes[i]!;
                var n = f.Node(i);
                var a = n.A;
                var args = a.Count == 0 ? [] : new Node[a.Count];
                for (int q = 0; q < args.Length; q++) args[q] = NodeOf(a[q])!;
                x.A = args;
                if (n.HasBlock) x.Block = BlockOf(n.Block);
                continue;
            }
            int bi = madeBlocks[k++];
            if (listed[bi]) continue;
            var fb = f.Block(bi);
            var xb = blocks[bi]!;
            foreach (var n in fb.Phis) xb.Phis.Add(NodeOf(n)!);
            foreach (var n in fb.Code) xb.Code.Add(NodeOf(n)!);
            foreach (var s in fb.Succs) xb.Succs.Add(BlockOf(s));
            foreach (var p in fb.Preds) xb.Preds.Add(BlockOf(p));
        }

        foreach (var b in f.Blocks)
        {
            var x = BlockOf(b);
            x.Region = RegionOf(b.Region)!;
            foreach (var n in b.Phis) x.Phis.Add(nodes[n.Ix]!);
            foreach (var n in b.Code) x.Code.Add(nodes[n.Ix]!);
            foreach (var s in b.Succs) x.Succs.Add(BlockOf(s));
            foreach (var p in b.Preds) x.Preds.Add(BlockOf(p));
            body.Blocks.Add(x);
        }
        for (int i = 0; i < f.BlockCount; i++)
            if (blocks[i] is { Region: null } x && !f.Block(i).Region.IsNull) x.Region = RegionOf(f.Block(i).Region)!;

        var fa = f.Args;
        var argNodes = new Node[fa.Count];
        for (int k = 0; k < argNodes.Length; k++) argNodes[k] = NodeOf(fa[k])!;
        body.Args = argNodes;
        for (int i = 0; i < f.VarCount; i++)
        {
            var v = f.Var(i);
            body.Vars.Add(new Var { Kind = v.Kind, Type = v.Type, InFrame = v.InFrame, ArgIndex = v.ArgIndex, Offset = v.Offset });
        }
        if (advance) HashSeq.Restore(hb + f.Births);
        map = nodes;
        return body;
    }
}
