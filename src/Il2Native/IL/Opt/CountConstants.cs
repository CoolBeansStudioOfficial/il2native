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
/// (ConstBranches.Fold).
/// </summary>
public static class CountConstants
{
    static bool IsRetain(LowFunction g) => Roles.Is(g, Roles.Retain);
    static bool IsRelease(LowFunction g) => Roles.Is(g, Roles.Release);

    /// <summary>An address that is never counted: an immortal symbol's, or null.</summary>
    static bool Uncounted(FNode a) => a.Op == Opc.Const && a.Kind == VK.I32 && (a.X is IAddress { Immortal: true } || a.X == null && a.I == 0);

    /// <summary>Returns whether the body changed.</summary>
    public static bool Run(FBody body)
    {
        // (nothing to start from, read off the body's census: no call of one operand that is never counted, and nothing Fold takes; the
        // walk below would change nothing)
        var census = LowCensus.Of(body);
        if (!census.UncountedCall && !census.ConstOperands) return false;
        Dictionary<FNode, FNode>? repl = null;
        // (whether Fold has anything to start from, seen in the same walk: the releases and the retains with no value taken out change
        // no operand, so only a retain replaced by its address can give it more)
        bool foldable = false;
        foreach (var b in body.Blocks)
            for (int i = 0; i < b.Code.Count; i++)
            {
                var n = b.Code[i];
                if (!foldable && (n.Op == Opc.Select && ConstBranches.Plain(n.A[2]) || n.Op == Opc.Lo && n.A.Count > 0 && n.A.TrueForAll(ConstBranches.Plain))) foldable = true;
                if (n.Op != Opc.Call || n.X is not LowFunction g || n.A.Count != 1 || !Uncounted(n.A[0])) continue;
                bool retain = IsRetain(g);
                if (!retain && !IsRelease(g)) continue;
                if (retain && n.Kind != VK.Void) (repl ??= [])[n] = n.A[0];
                b.Code.RemoveAt(i--);
            }
        if (repl != null) Graph.ReplaceUses(body, repl);
        bool folded = (foldable || repl != null) && ConstBranches.Fold(body);
        if (folded) Graph.RemoveDead(body);
        return repl != null || folded;
    }
}
