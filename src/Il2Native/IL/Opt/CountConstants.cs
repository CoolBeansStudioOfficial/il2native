#nullable enable
using System;
using System.Collections.Generic;
using Il2Native.IL.Ir;

namespace Il2Native.IL.Opt;

/// <summary>
/// Counts of what is known when compiling (section 5): an immortal object (a string literal, a preallocated instance)
/// is never counted, so a retain of its address is that address and a release of it does nothing; a retain or a
/// release of null (a moved local's release, its variable cleared) is the same. The integer operations on constants
/// the passes since the constant branches made (an inlined size, an offset) are computed once more
/// (ConstBranches.Fold). IL2NATIVE_NO_COUNT_CONSTANTS=1: neither.
/// </summary>
public static class CountConstants
{
    public static readonly bool Off = Environment.GetEnvironmentVariable("IL2NATIVE_NO_COUNT_CONSTANTS") == "1";

    static bool IsRetain(LowFunction g) => g.Name is "rt.retain" or "rt.retain_plain" || g.Name.StartsWith("count Retain ", StringComparison.Ordinal);
    static bool IsRelease(LowFunction g) => g.Name is "rt.release" or "rt.release_plain" || g.Name.StartsWith("count Release ", StringComparison.Ordinal);

    /// <summary>An address that is never counted: an immortal symbol's, or null.</summary>
    static bool Uncounted(Node a) => a.Op == Opc.Const && a.Kind == VK.I32 && (a.X is IAddress { Immortal: true } || a.X == null && a.I == 0);

    /// <summary>Returns whether the body changed.</summary>
    public static bool Run(Body body)
    {
        if (Off) return false;
        Dictionary<Node, Node>? repl = null;
        foreach (var b in body.Blocks)
            for (int i = 0; i < b.Code.Count; i++)
            {
                var n = b.Code[i];
                if (n.Op != Opc.Call || n.X is not LowFunction g || n.A.Length != 1 || !Uncounted(n.A[0])) continue;
                bool retain = IsRetain(g);
                if (!retain && !IsRelease(g)) continue;
                if (retain && n.Kind != VK.Void) (repl ??= [])[n] = n.A[0];
                b.Code.RemoveAt(i--);
            }
        if (repl != null) Graph.ReplaceUses(body, repl);
        bool folded = ConstBranches.Off ? false : ConstBranches.Fold(body);
        if (folded) Graph.RemoveDead(body);
        return repl != null || folded;
    }
}
