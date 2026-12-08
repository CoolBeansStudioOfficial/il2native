#nullable enable
using System;
using System.Collections.Generic;
using Il2Native.IL.Ir;

namespace Il2Native.IL.Reach;

/// <summary>Non-null return inference: a method that returns one of its
/// reference parameters, or this, after it dereferenced that parameter on every path to the return, returns a value that
/// is not null (the dereference would have thrown). `encoding.Preamble.Length == 0 ? encoding : new ConsoleEncoding(..)` is
/// non-null whatever its argument was, so `x ?? y` of its result keeps only x. A handler's entry assumes nothing (an
/// exception may leave the protected code before any of its dereferences). IL2NATIVE_NO_NONNULL_RETURNS=1: off.</summary>
public static class NonNullReturns
{
    public static readonly bool Off = Environment.GetEnvironmentVariable("IL2NATIVE_NO_NONNULL_RETURNS") == "1";
    /// <summary>IL2NATIVE_NONNULL_RETURNS_BREAK=1 (test switch, the rule broken): a dereference on any path, not every
    /// path, to the return makes it not null.</summary>
    static readonly bool s_break = Environment.GetEnvironmentVariable("IL2NATIVE_NONNULL_RETURNS_BREAK") == "1";

    /// <summary>The return's value, or null when it is not a parameter dereferenced on every path to it.</summary>
    public static bool Returns(Body body, Node ret, Dictionary<Node, HashSet<Block>> cache)
    {
        if (Off || ret.A.Length == 0) return false;
        var v = ret.A[0];
        while (v.Op == Opc.CastClass && v.A.Length > 0) v = v.A[0];
        if (v.Op != Opc.Arg || v.Kind != VK.Ref) return false;
        if (!cache.TryGetValue(v, out var before)) cache[v] = before = BlocksDereferencing(body, v);
        // (the return's block: dereferenced before it begins, or by an operation of the block ahead of the return)
        if (before.Contains(ret.Block)) return true;
        if (s_break) foreach (var b in body.Blocks) foreach (var n in b.Code) if (Derefs(n, v)) return true;
        foreach (var n in ret.Block.Code)
        {
            if (n == ret) break;
            if (Derefs(n, v)) return true;
        }
        return false;
    }

    /// <summary>An operation that throws when the reference is null.</summary>
    static bool Derefs(Node n, Node v)
    {
        if (n.A.Length == 0 || n.A[0] != v) return false;
        switch (n.Op)
        {
            case Opc.LdFld: case Opc.StFld: case Opc.LdFldA: case Opc.LdLen: case Opc.LdElem: case Opc.StElem: case Opc.LdElemA:
                return true;
            // (a virtual or interface call dispatches on its receiver; a direct call checks it only as callvirt, Ovf)
            case Opc.Call: return (CallKind)n.Sub != CallKind.Direct || n.Ovf;
            default: return false;
        }
    }

    /// <summary>The blocks every path to which, from the entry, passes an operation that dereferences the parameter.</summary>
    static HashSet<Block> BlocksDereferencing(Body body, Node arg)
    {
        var blocks = body.Blocks;
        var gen = new HashSet<Block>();
        foreach (var b in blocks) foreach (var n in b.Code) if (Derefs(n, arg)) { gen.Add(b); break; }
        // (the start of a block: all paths dereferenced; the entry and every handler's start: none known)
        var entry = blocks[0];
        var inSet = new HashSet<Block>();
        foreach (var b in blocks) if (b != entry && b.Preds.Count > 0 && b.Region.Kind is RegionKind.Root or RegionKind.Try) inSet.Add(b);
        bool changed = true;
        while (changed)
        {
            changed = false;
            foreach (var b in blocks)
            {
                if (!inSet.Contains(b)) continue;
                bool all = true;
                foreach (var p in b.Preds)
                    if (!(inSet.Contains(p) || gen.Contains(p))) { all = false; break; }
                if (!all) { inSet.Remove(b); changed = true; }
            }
        }
        return inSet;
    }
}
