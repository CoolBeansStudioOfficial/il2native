#nullable enable
using System;
using System.Linq;
using Internal.TypeSystem;

namespace Il2Native.IL.Memory;

/// <summary>A saturated memory type set as the union of at most <see cref="WideCap"/> cones: the type ids (into the
/// solution's constructed types) of the cone roots, sorted (docs/design/SHIFT-5.md 2.2, 3.2). Exact, then wide, then Top:
/// a variable only goes up.</summary>
public sealed record WideSet(int[] Roots)
{
    public const int WideCap = 8;
    public bool Equals(WideSet? o) => o is not null && Roots.AsSpan().SequenceEqual(o.Roots);
    public override int GetHashCode() { var h = new HashCode(); foreach (int r in Roots) h.Add(r); return h.ToHashCode(); }
}

// STUB (shift 5 piece `wide` replaces the bodies, never the signatures): no set is ever wide, so HoldsTyped is HoldsIds.
public sealed partial class ProgramSolution
{
    /// <summary>A key's set: exact (Exact != null), wide (Wide != null) or Top (both null). <see cref="HoldsIds"/> is
    /// unchanged and still answers null (Top) for a wide set, so a consumer that does not ask for wide sets keeps today's
    /// behaviour.</summary>
    public (IdSet? Exact, WideSet? Wide) HoldsTyped(MemKey k) => (HoldsIds(k), null);

    /// <summary>The exact types a wide set admits under a declared type: the union of its cones, filtered by the declared
    /// type's cone. Stub: never called (no set is wide).</summary>
    public IdSet ExpandWide(WideSet w, TypeDesc declared) => throw new InvalidOperationException("WideSets stub: no set is wide yet");
}
