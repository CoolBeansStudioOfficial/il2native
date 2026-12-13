#nullable enable
using Il2Native.IL.Ir;

namespace Il2Native.IL.Reach;

/// <summary>Non-null return inference: a method that returns one of its
/// reference parameters, or this, after it dereferenced that parameter on every path to the return, returns a value that
/// is not null (the dereference would have thrown). `encoding.Preamble.Length == 0 ? encoding : new ConsoleEncoding(..)` is
/// non-null whatever its argument was, so `x ?? y` of its result keeps only x. A handler's entry assumes nothing (an
/// exception may leave the protected code before any of its dereferences).</summary>
public static class NonNullReturns
{
    /// <summary>The blocks each parameter is dereferenced before, by the parameter's node index (made at its first return).</summary>
    public sealed class Cache
    {
        internal readonly bool[]?[] Before;
        internal Cache(int nodes) { Before = new bool[]?[nodes]; }
    }

    /// <summary>The return's value is a parameter dereferenced on every path to it.</summary>
    public static bool Returns(FBody body, FNode ret, ref Cache? cache)
    {
        if (ret.ArgCount == 0) return false;
        var v = ret.Arg(0);
        while (v.Op == Opc.CastClass && v.ArgCount > 0) v = v.Arg(0);
        if (v.Op != Opc.Arg || v.Kind != VK.Ref) return false;
        cache ??= new Cache(body.NodeCount);
        var before = cache.Before[v.Ix] ??= BlocksDereferencing(body, v);
        // (the return's block: dereferenced before it begins, or by an operation of the block ahead of the return)
        var rb = ret.Block;
        if (before[rb.Ix]) return true;
        foreach (var n in rb.Code)
        {
            if (n == ret) break;
            if (Derefs(n, v)) return true;
        }
        return false;
    }

    /// <summary>An operation that throws when the reference is null.</summary>
    static bool Derefs(FNode n, FNode v)
    {
        if (n.ArgCount == 0 || n.Arg(0) != v) return false;
        switch (n.Op)
        {
            case Opc.LdFld: case Opc.StFld: case Opc.LdFldA: case Opc.LdLen: case Opc.LdElem: case Opc.StElem: case Opc.LdElemA:
                return true;
            // (a virtual or interface call dispatches on its receiver; a direct call checks it only as callvirt, Ovf)
            case Opc.Call: return (CallKind)n.Sub != CallKind.Direct || n.Ovf;
            default: return false;
        }
    }

    /// <summary>The blocks every path to which, from the entry, passes an operation that dereferences the parameter, by block index.</summary>
    static bool[] BlocksDereferencing(FBody body, FNode arg)
    {
        var blocks = body.Blocks;
        int nb = body.BlockCount;
        var gen = new bool[nb];
        foreach (var b in blocks) foreach (var n in b.Code) if (Derefs(n, arg)) { gen[b.Ix] = true; break; }
        // (the start of a block: all paths dereferenced; the entry and every handler's start: none known)
        var entry = blocks[0];
        var inSet = new bool[nb];
        foreach (var b in blocks) if (b != entry && b.Preds.Count > 0 && b.Region.Kind is RegionKind.Root or RegionKind.Try) inSet[b.Ix] = true;
        bool changed = true;
        while (changed)
        {
            changed = false;
            foreach (var b in blocks)
            {
                if (!inSet[b.Ix]) continue;
                bool all = true;
                foreach (int p in b.Preds.Ixs)
                    if (!(inSet[p] || gen[p])) { all = false; break; }
                if (!all) { inSet[b.Ix] = false; changed = true; }
            }
        }
        return inSet;
    }
}
