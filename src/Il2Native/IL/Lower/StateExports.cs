#nullable enable
using System;

using Il2Native.IL.Ir;

namespace Il2Native.IL.Lower;

// Snapshot, restore and partial runs (SPEC 12.2). A module's whole state is its linear memory and its
// mutable globals (SPEC 11.1.3): every mutable global the module uses is exported under its name already (LowModule.cs),
// and the memory is the host's (env.memory). What a host also needs is how much of the memory to keep, and, with worker
// threads, a way to stop them where their state is whole. With StateExports (IL2NATIVE_STATE_EXPORTS=1, or a plugin
// asking: PluginContext.ExportState) the module also exports:
//
//   il2native_state_end() -> i32        the end of the memory in use: the data, the statics, the stack, the heap up to
//                                     its top. Bytes below it are the module's state; above it memory is zero.
//   il2native_park_request()            workers park at their next safe point (a flag in memory, so a snapshot carries it)
//   il2native_park_release()            the flag cleared and the parked workers woken
//   il2native_parked() -> i32           workers parked now
//   il2native_workers() -> i32          workers alive (the thread runtime counts them in with il2native.worker_enter/exit)
//   il2native_park_reset()              the three words zeroed: after a restore, an instance has no worker
//   il2native_safepoint()               the safe point itself: returns at once while no park is requested, else parks the
//                                     caller (counted in il2native_parked) until il2native_park_release
//
// Without StateExports none of it is emitted and the module is the same, byte for byte.
public sealed partial class IlCompiler
{
    /// <summary>Export what a host needs to keep and restore an instance (see above). IL2NATIVE_STATE_EXPORTS=1.</summary>
    public bool StateExports = Environment.GetEnvironmentVariable("IL2NATIVE_STATE_EXPORTS") == "1";

    IAddress ParkFlag => NamedStatic("il2native.park.flag", 4, 4);
    IAddress ParkedCount => NamedStatic("il2native.park.parked", 4, 4);
    IAddress WorkerCount => NamedStatic("il2native.park.workers", 4, 4);

    /// <summary>The thread runtime's calls: a worker starting, a worker ending (null until the exports are made).</summary>
    internal LowFunction? WorkerEnter, WorkerExit, SafePointFn;

    internal bool WantsState => StateExports || _pluginState is { StateExports: true };

    // Safe points in loops: a worker that never allocates a new page, waits or sleeps (a loop of arithmetic, a spin on a
    // flag) would never reach the safe points the runtime has (Rt.ParkHere), and a host's park would wait for it forever.
    // With state exports, each loop of a method a worker may run (ThreadEscape.WorkerRuns; every method when the analysis
    // could not tell) tests the park flag at its head and, when it is set, calls il2native.loop_safepoint, which parks as
    // Rt.ParkHere does: not the main thread, not while the runtime's lock is held. Without state exports nothing is
    // emitted.
    LowFunction? _loopSafePoint;

    /// <summary>Whether the loops of the method get a safe point (see above).</summary>
    internal bool LoopSafePoints(Internal.TypeSystem.MethodDesc m)
    {
        if (!WantsState || !ThreadBuild) return false;
        if (Solution is not { } sol || !sol.Threaded) return !(Solution is { Threaded: false });
        var esc = sol.ThreadEscape;
        return esc.All || esc.WorkerRuns(m) || esc.WorkerMethods == 0;
    }

    /// <summary>A loop head's safe point: the park flag's test inline, the parking out of line.</summary>
    internal void EmitLoopSafePoint(LowBuilder e)
    {
        e.I32Addr(ParkFlag); e.Load(LOp.I32AtomicLoad);
        e.If(); e.Call(LoopSafePointFn); e.End();
    }

    /// <summary>The out-of-line parking of a loop head's safe point (in a job: a stand-in, made at the join).</summary>
    LowFunction LoopSafePointFn
    {
        get
        {
            if (_loopSafePoint != null) return _loopSafePoint;
            if (InJob) return StandFn("il2native.loop_safepoint", "il2native.loop_safepoint", new LowSig([], []), () => LoopSafePointFn);
            StateFns();
            var f = Module.AddFunction("il2native.loop_safepoint", new LowSig([], []));
            var x = new LowBuilder(f);
            // (not the main thread, which the host itself runs; not with the runtime's lock held, which a parked worker would keep
            // from the threads still running: Rt.ParkHere's rule)
            x.GGet(ThreadIdGlobal); x.I32(1); x.Op(LOp.I32Ne);
            x.I32Addr(LockOwner); x.Load(LOp.I32AtomicLoad); x.GGet(ThreadIdGlobal); x.Op(LOp.I32Ne);
            x.Op(LOp.I32And);
            x.If(); x.Call(SafePointFn!); x.End();
            return _loopSafePoint = f;
        }
    }

    void ExportStateParts()
    {
        if (!WantsState) return;
        // il2native_state_end: the heap's start plus what it has used (zero until it first allocates)
        var end = Module.AddFunction("il2native.state_end", new LowSig([], [VK.I32]));
        end.Exports.Add("il2native_state_end");
        var e = new LowBuilder(end);
        e.I32Addr(new LateAddr(() => _heapBase));
        if (TryCoreMethod("Il2Native.Runtime", "Rt", "HeapUsed") is { } used) { e.Call(FunctionFor(used)); e.Op(LOp.I32WrapI64); e.Op(LOp.I32Add); }
        e.I32(15); e.Op(LOp.I32Add); e.I32(-16); e.Op(LOp.I32And);

        AddExport("il2native_park_request", [], [], x => { x.I32Addr(ParkFlag); x.I32(1); x.Store(LOp.I32AtomicStore); });
        AddExport("il2native_park_release", [], [], x =>
        {
            x.I32Addr(ParkFlag); x.I32(0); x.Store(LOp.I32AtomicStore);
            x.I32Addr(ParkFlag); x.I32(-1); x.Load(LOp.AtomicNotify); x.Drop();
        });
        // (after a restore: the instance has no worker, whatever the state it was given says of the one it was taken from)
        AddExport("il2native_park_reset", [], [], x =>
        {
            x.I32Addr(ParkFlag); x.I32(0); x.Store(LOp.I32AtomicStore);
            x.I32Addr(ParkedCount); x.I32(0); x.Store(LOp.I32AtomicStore);
            x.I32Addr(WorkerCount); x.I32(0); x.Store(LOp.I32AtomicStore);
        });
        AddExport("il2native_parked", [], [VK.I32], x => { x.I32Addr(ParkedCount); x.Load(LOp.I32AtomicLoad); });
        AddExport("il2native_workers", [], [VK.I32], x => { x.I32Addr(WorkerCount); x.Load(LOp.I32AtomicLoad); });

        StateFns();
    }

    /// <summary>The thread runtime's three calls (made once, when first asked for or with the exports).</summary>
    internal void StateFns()
    {
        if (SafePointFn != null) return;
        AssertNotInJob("state functions"); // (made before the jobs when the build wants them: PreCreate)
        WorkerEnter = Module.AddFunction("il2native.worker_enter", new LowSig([], []));
        { var x = new LowBuilder(WorkerEnter); x.I32Addr(WorkerCount); x.I32(1); x.Load(LOp.I32AtomicRmwAdd); x.Drop(); }
        WorkerExit = Module.AddFunction("il2native.worker_exit", new LowSig([], []));
        { var x = new LowBuilder(WorkerExit); x.I32Addr(WorkerCount); x.I32(-1); x.Load(LOp.I32AtomicRmwAdd); x.Drop(); }

        // the safe point: while a park is requested, count in, wait for the release, count out
        SafePointFn = Module.AddFunction("il2native.safepoint", new LowSig([], []));
        SafePointFn.Exports.Add("il2native_safepoint");
        var s = new LowBuilder(SafePointFn);
        s.I32Addr(ParkFlag); s.Load(LOp.I32AtomicLoad);
        s.If();
        s.I32Addr(ParkedCount); s.I32(1); s.Load(LOp.I32AtomicRmwAdd); s.Drop();
        var loop = s.Loop();
        s.I32Addr(ParkFlag); s.Load(LOp.I32AtomicLoad);
        s.If();
        // (flag still set: sleep until it changes, woken by the release; a spurious wake loops back to the test)
        s.I32Addr(ParkFlag); s.I32(1); s.I64(-1); s.Load(LOp.AtomicWait32); s.Drop();
        s.Br(loop);
        s.End();
        s.End();
        s.I32Addr(ParkedCount); s.I32(-1); s.Load(LOp.I32AtomicRmwAdd); s.Drop();
        s.End();
    }

    void AddExport(string export, VK[] ps, VK[] rs, Action<LowBuilder> body)
    {
        var f = Module.AddFunction("il2native." + export, new LowSig(ps, rs));
        f.Exports.Add(export);
        body(new LowBuilder(f));
    }
}
