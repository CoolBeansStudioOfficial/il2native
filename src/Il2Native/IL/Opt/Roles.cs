#nullable enable
using System;
using Il2Native.IL.Ir;

namespace Il2Native.IL.Opt;

/// <summary>What the low passes look for in a callee by its name (a count's retain or release, a null check, the null exception's
/// helper, a type's initializer, an allocation), found once per function and kept on it (LowFunction.RoleBits): a function's name
/// does not change, and the passes asked it of every call they walked.</summary>
public static class Roles
{
    const int Known = 1;
    public const int Retain = 2, Release = 4, NonNull = 8, ThrowNull = 16, Init = 32, AllocName = 64;

    public static int Of(LowFunction g)
    {
        int r = g.RoleBits;
        if (r != 0) return r;
        string s = g.Name;
        r = Known;
        if (s is "rt.retain" or "rt.retain_plain" || s.StartsWith("count Retain ", StringComparison.Ordinal)) r |= Retain;
        if (s is "rt.release" or "rt.release_plain" || s.StartsWith("count Release ", StringComparison.Ordinal)) r |= Release;
        if (s == "rt.nonnull") r |= NonNull;
        if (s.EndsWith("Il2Native.Runtime.ThrowHelpers.NullReference()", StringComparison.Ordinal)) r |= ThrowNull;
        if (s.StartsWith("static init ", StringComparison.Ordinal)) r |= Init;
        if (s.EndsWith("]Il2Native.Runtime.Rt.AllocObject(int32,int32)", StringComparison.Ordinal)
            || s.EndsWith("]Il2Native.Runtime.Rt.AllocArray(int32,int32,int32)", StringComparison.Ordinal)
            || s.EndsWith("]Il2Native.Runtime.Rt.AllocString(int32)", StringComparison.Ordinal)) r |= AllocName;
        // (a race writes the same value)
        g.RoleBits = r;
        return r;
    }

    public static bool Is(LowFunction g, int role) => (Of(g) & role) != 0;
}
