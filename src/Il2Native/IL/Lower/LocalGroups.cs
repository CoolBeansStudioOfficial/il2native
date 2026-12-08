// Shift 2, arena 4b step 4: a store into a group no other thread can reach takes no lock, decided at compile time.
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using Il2Native.IL.Ir;
using Il2Native.IL.Memory;
using Il2Native.IL.Types;
using Il2Native.Wasm;
using Internal.TypeSystem;

namespace Il2Native.IL.Lower;

public sealed partial class IlCompiler
{
    /// <summary>IL2NATIVE_NO_STATIC_LOCAL_GROUPS=1: no store is lowered as local (today's lowering of the threaded build).</summary>
    internal static readonly bool NoStaticLocalGroups = Environment.GetEnvironmentVariable("IL2NATIVE_NO_STATIC_LOCAL_GROUPS") == "1";
    /// <summary>IL2NATIVE_NO_LOCAL_INLINE=1: a local store keeps the call (Rt.ArenaLinkLocal) without the unthreaded build's inline first question.</summary>
    internal static readonly bool NoLocalInline = Environment.GetEnvironmentVariable("IL2NATIVE_NO_LOCAL_INLINE") == "1";
    /// <summary>IL2NATIVE_STATIC_LOCAL_GROUPS_BREAK=1 (a negative check, never shipped): every component is local at compile time,
    /// shared ones too. The thread stress must fail with it: the classification is what keeps a local store safe.</summary>
    static readonly bool s_staticLocalBreak = Environment.GetEnvironmentVariable("IL2NATIVE_STATIC_LOCAL_GROUPS_BREAK") == "1";

    HashSet<int>? _staticLocalComponents;
    readonly ConcurrentDictionary<TypeDesc, bool> _staticLocalByType = new();

    /// <summary>The components (Rt.SccOf numbers) none of whose cycle-capable types (all of IGroupFacts.CycleTypes, not only the
    /// constructed ones the run-time table looks at) may be reached by two threads. Stricter than LocalGroupComponents, so a
    /// component local here is local in Rt.GroupLocalType's table too, whatever the late order of constructed types adds.
    /// Made once per round, from the round's solution (the group facts and the thread escape do not change during lowering).</summary>
    HashSet<int> StaticLocalComponents()
    {
        var made = _staticLocalComponents;
        if (made != null) return made;
        lock (_staticLocalByType)
        {
            if (_staticLocalComponents != null) return _staticLocalComponents;
            var local = new HashSet<int>();
            if (ThreadBuild && !NoStaticLocalGroups && !s_noLocalGroups && Solution is { } sol && Groups.Any)
            {
                var esc = sol.ThreadEscape;
                var shared = new HashSet<int>();
                foreach (var t in Groups.CycleTypes)
                    if (Groups.SccOf(t) is var n and > 0)
                    {
                        local.Add(n);
                        if (!s_staticLocalBreak && esc.MayShare(null, t)) shared.Add(n);
                    }
                local.ExceptWith(shared);
            }
            _staticLocalComponents = local;
            return local;
        }
    }

    /// <summary>A store's container of this static type is in a group no other thread can reach: every cycle-capable type the
    /// container can be is of a component of StaticLocalComponents. (One of a type that is no cycle-capable one is a plain object:
    /// its link returns at CanLink, as it does now.)</summary>
    internal bool StaticLocalContainer(TypeDesc? declared)
    {
        if (declared == null || !ThreadBuild || NoStaticLocalGroups) return false;
        return _staticLocalByType.GetOrAdd(declared, d =>
        {
            var local = StaticLocalComponents();
            if (local.Count == 0) return false;
            bool any = false;
            foreach (var t in Groups.CycleTypes)
                if (t.CanCastTo(d))
                {
                    if (!local.Contains(Groups.SccOf(t))) return false;
                    any = true;
                }
            return any;
        });
    }

    /// <summary>The run-time table agrees: every component StaticLocalComponents calls local is local in LocalGroupComponents'
    /// answer for the constructed cycle types (checked build, or IL2NATIVE_VERIFY_LOCAL_GROUPS=1). Called with that answer.</summary>
    void VerifyStaticLocal(HashSet<int> runtimeLocal, List<TypeDesc> cycle)
    {
        if (s_staticLocalBreak || _staticLocalComponents is not { Count: > 0 } st) return;
        if (!Ir.Constants.CheckedBuild && Environment.GetEnvironmentVariable("IL2NATIVE_VERIFY_LOCAL_GROUPS") != "1") return;
        foreach (var t in cycle)
            if (st.Contains(Groups.SccOf(t)) && !runtimeLocal.Contains(Groups.SccOf(t)))
                throw new InvalidOperationException($"local groups: {t}'s component is local at compile time but shared in the run-time table");
    }

    internal WasmFunction ArenaLinkLocalFn => ArenaRt("ArenaLinkLocal");
    internal WasmFunction ArenaUnlinkLocalFn => ArenaRt("ArenaUnlinkLocal");
    internal WasmFunction ArenaLinkFreshLocalFn => ArenaRt("ArenaLinkFreshLocal");
    internal WasmFunction ArenaUnlinkFreshLocalFn => ArenaRt("ArenaUnlinkFreshLocal");
}

sealed partial class FunctionLowering
{
    /// <summary>The store's container is in a group no other thread can reach (IlCompiler.StaticLocalContainer): its link and unlink
    /// take no lock (Rt.ArenaLinkLocal), and it has no store region. Not in a late method (its sites are the runtime's).</summary>
    partial void LocalGroupStore(Node site, StoreKind gk, ref bool local)
    {
        if (!IlCompiler.ThreadBuild || LateMethod) return;
        if (gk is not (StoreKind.Link or StoreKind.Fresh) || site.A.Length == 0) return;
        local = C.StaticLocalContainer(site.A[0].Type);
    }
}
