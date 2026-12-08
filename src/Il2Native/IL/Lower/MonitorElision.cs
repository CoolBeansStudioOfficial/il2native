#nullable enable
using System;
using Il2Native.IL.Ir;
using Internal.TypeSystem;

namespace Il2Native.IL.Lower;

/// <summary>Lock elision for Monitor. Monitor.Mono.cs asks <c>Rt.LocalLock(obj)</c> at every
/// public entry (Enter, TryEnter, Exit, IsEntered, Wait, Pulse, PulseAll); lowering folds it per call site, after
/// inlining, to whether the object is one only the calling thread ever reaches. Folded true, the call takes the thread's
/// own table with plain loads and stores (no atomic instruction); false, the shared table.
///
/// Soundness needs more than "this site's argument is Local": the two tables must never both hold one object. An object
/// whose token is Local may reach another Monitor site whose argument also holds a Shared token; that site takes the
/// shared table, and an Exit there of a lock entered at an elided site would throw SynchronizationLockException. So a
/// site is elided only when every token of its argument is Local and every Monitor site whose argument holds one of
/// those tokens holds only Local tokens (a whole-program condition over the sites, not a per-site one).
///
/// The whole-program condition is the thread escape's (IThreadFacts.MonitorLocal, Memory/Threads.cs): it sees every body, and an
/// inlined copy of a site answers as its origin does, so whether a call is inlined never splits an object between the tables.
/// It elides nothing yet:
///   - the escape is built after lowering took bodies, until Freeze builds it before lowering;
///   - the token solve is per method, so Monitor.Mono.cs's sites, which lock a parameter, see every object the program locks.
/// The call-site design (lock entries found by pattern through forwarders, a twin of each lowered with Rt.LocalLock true, the
/// fold made on the caller's argument set at each direct call) is a follow-up (t648 pins the soundness side).
/// IL2NATIVE_NO_MONITOR_LOCAL=1: false everywhere; IL2NATIVE_MONITOR_LOCAL_WHY=1: the monitor-local tokens and why others are not.
///
/// Finalizers (SPEC 5.4): a finalizer runs inline on the thread whose release freed its object, so it shares that thread's
/// local table, while the shared table records it as the finalizer thread (FinalizerThread.MonitorOwner). The local table
/// keeps no owner: a finalizer would re-enter a local lock the code it interrupted holds, where .NET's finalizer thread
/// would block. So no site inside a finalizer, or inside what one may call, is elided, unless the local table records the
/// MonitorOwner identity per entry.
///
/// IL2NATIVE_EXPERIMENT_MONITOR_LOCAL=1 (a measurement and the elided path's test, unsound in general): every site of the
/// program is elided, CoreLib's included, so only for a program whose every locked object stays on the thread that made it
/// (t638). Per method it would be unsound even there: a Monitor call that is not inlined (Wait) is a site of its own, and
/// eliding the Enter but not the Wait is exactly the split the rule above forbids.</summary>
static class MonitorElision
{
    static readonly bool s_experiment = Environment.GetEnvironmentVariable("IL2NATIVE_EXPERIMENT_MONITOR_LOCAL") == "1";
    /// <summary>IL2NATIVE_MONITOR_LOCAL_BREAK=1 (SPEC 7 twin, the rule broken): every lock is taken as one only its own thread
    /// sees, the same as the experiment above (t906 loses updates).</summary>
    static readonly bool s_break = Environment.GetEnvironmentVariable("IL2NATIVE_MONITOR_LOCAL_BREAK") == "1";

    /// <summary>Whether the object a Monitor call in the method gets is local to the calling thread at every Monitor site
    /// that may see it (the condition above).</summary>
    public static bool IsLocal(MethodDesc m, Node arg, bool lateMethod, Il2Native.IL.Memory.IThreadFacts? facts)
    {
        if (!IlCompiler.ThreadBuild) return true; // (no other thread: never asked, the old monitor is compiled)
        if (lateMethod) return false; // (a method the analysis did not see: everything is shared)
        if (s_experiment || s_break) return true;
        return facts?.MonitorLocal(m, arg) ?? false; // (the whole-program condition: Memory/Threads.cs)
    }
}

sealed partial class FunctionLowering
{
    /// <summary>Rt.LocalLock(o) at this site: the object (pushed) dropped, the site's constant pushed.</summary>
    internal void FoldLocalLock(LowBuilder e, Node n)
    {
        e.Drop();
        e.I32(MonitorElision.IsLocal(_body.Method, n.A[0], LateMethod, C.Solution?.ThreadEscape) ? 1 : 0);
    }
}

public sealed partial class IlCompiler
{
    /// <summary>The hook (IlCompiler.TryIntrinsic): Rt.LocalLock folds per site here.</summary>
    partial void ShiftIntrinsic(string key, LowBuilder e, Node n, FunctionLowering fl, ref bool done)
    {
        if (key == "Rt.LocalLock") { fl.FoldLocalLock(e, n); fl.SetResult(n); done = true; }
    }
}
