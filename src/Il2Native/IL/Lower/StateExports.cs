#nullable enable
using System;
using Il2Native.Wasm;
using WOp = Il2Native.Wasm.Op;

namespace Il2Native.IL.Lower;

// Snapshot, restore and partial runs (SPEC 12.2). A module's whole state is its linear memory and its
// mutable globals (SPEC 11.1.3): every mutable global the module uses is exported under its name already (WasmModule.cs),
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
    internal WasmFunction? WorkerEnter, WorkerExit, SafePointFn;

    internal bool WantsState => StateExports || _pluginState is { StateExports: true };

    // Safe points in loops: a worker that never allocates a new page, waits or sleeps (a loop of arithmetic, a spin on a
    // flag) would never reach the safe points the runtime has (Rt.ParkHere), and a host's park would wait for it forever.
    // With state exports, each loop of a method a worker may run (ThreadEscape.WorkerRuns; every method when the analysis
    // could not tell) tests the park flag at its head and, when it is set, calls il2native.loop_safepoint, which parks as
    // Rt.ParkHere does: not the main thread, not while the runtime's lock is held. Without state exports nothing is
    // emitted. IL2NATIVE_NO_LOOP_SAFEPOINTS=1: none (a worker that only computes cannot be parked).
    static readonly bool s_noLoopSafePoints = Environment.GetEnvironmentVariable("IL2NATIVE_NO_LOOP_SAFEPOINTS") == "1";
    WasmFunction? _loopSafePoint;

    /// <summary>Whether the loops of the method get a safe point (see above).</summary>
    internal bool LoopSafePoints(Internal.TypeSystem.MethodDesc m)
    {
        if (!WantsState || s_noLoopSafePoints || !ThreadBuild) return false;
        if (Solution is not { } sol || !sol.Threaded) return !(Solution is { Threaded: false });
        var esc = sol.ThreadEscape;
        return esc.All || esc.WorkerRuns(m) || esc.WorkerMethods == 0;
    }

    /// <summary>A loop head's safe point: the park flag's test inline, the parking out of line.</summary>
    internal void EmitLoopSafePoint(Emitter e)
    {
        if (_loopSafePoint == null)
        {
            StateFns();
            var f = Module.AddFunction("il2native.loop_safepoint", new FuncType([], []));
            var x = new Emitter(f);
            // (not the main thread, which the host itself runs; not with the runtime's lock held, which a parked worker would keep
            // from the threads still running: Rt.ParkHere's rule)
            x.GGet(ThreadIdGlobal); x.I32(1); x.Op(WOp.I32Ne);
            x.I32Addr(LockOwner); x.Load(WOp.I32AtomicLoad); x.GGet(ThreadIdGlobal); x.Op(WOp.I32Ne);
            x.Op(WOp.I32And);
            x.If(); x.Call(SafePointFn!); x.End();
            _loopSafePoint = f;
        }
        e.I32Addr(ParkFlag); e.Load(WOp.I32AtomicLoad);
        e.If(); e.Call(_loopSafePoint); e.End();
    }

    void RootStateExports()
    {
        if (!WantsState) return;
        if (TryCoreMethod("Il2Native.Runtime", "Rt", "HeapUsed") is { } used) _solver!.Root(used);
    }

    void ExportStateParts()
    {
        if (!WantsState) return;
        // il2native_state_end: the heap's start plus what it has used (zero until it first allocates)
        var end = Module.AddFunction("il2native.state_end", new FuncType([], [ValType.I32]));
        end.Exports.Add("il2native_state_end");
        var e = new Emitter(end);
        e.I32Addr(new LateAddr(() => _heapBase));
        if (TryCoreMethod("Il2Native.Runtime", "Rt", "HeapUsed") is { } used) { e.Call(FunctionFor(used)); e.Op(WOp.I32WrapI64); e.Op(WOp.I32Add); }
        e.I32(15); e.Op(WOp.I32Add); e.I32(-16); e.Op(WOp.I32And);

        AddExport("il2native_park_request", [], [], x => { x.I32Addr(ParkFlag); x.I32(1); x.Store(WOp.I32AtomicStore); });
        AddExport("il2native_park_release", [], [], x =>
        {
            x.I32Addr(ParkFlag); x.I32(0); x.Store(WOp.I32AtomicStore);
            x.I32Addr(ParkFlag); x.I32(-1); x.Load(WOp.MemoryAtomicNotify); x.Op(WOp.Drop);
        });
        // (after a restore: the instance has no worker, whatever the state it was given says of the one it was taken from)
        AddExport("il2native_park_reset", [], [], x =>
        {
            x.I32Addr(ParkFlag); x.I32(0); x.Store(WOp.I32AtomicStore);
            x.I32Addr(ParkedCount); x.I32(0); x.Store(WOp.I32AtomicStore);
            x.I32Addr(WorkerCount); x.I32(0); x.Store(WOp.I32AtomicStore);
        });
        AddExport("il2native_parked", [], [ValType.I32], x => { x.I32Addr(ParkedCount); x.Load(WOp.I32AtomicLoad); });
        AddExport("il2native_workers", [], [ValType.I32], x => { x.I32Addr(WorkerCount); x.Load(WOp.I32AtomicLoad); });

        StateFns();
    }

    /// <summary>The thread runtime's three calls (made once, when first asked for or with the exports).</summary>
    internal void StateFns()
    {
        if (SafePointFn != null) return;
        WorkerEnter = Module.AddFunction("il2native.worker_enter", new FuncType([], []));
        { var x = new Emitter(WorkerEnter); x.I32Addr(WorkerCount); x.I32(1); x.Load(WOp.I32AtomicRmwAdd); x.Op(WOp.Drop); }
        WorkerExit = Module.AddFunction("il2native.worker_exit", new FuncType([], []));
        { var x = new Emitter(WorkerExit); x.I32Addr(WorkerCount); x.I32(-1); x.Load(WOp.I32AtomicRmwAdd); x.Op(WOp.Drop); }

        // the safe point: while a park is requested, count in, wait for the release, count out
        SafePointFn = Module.AddFunction("il2native.safepoint", new FuncType([], []));
        SafePointFn.Exports.Add("il2native_safepoint");
        var s = new Emitter(SafePointFn);
        s.I32Addr(ParkFlag); s.Load(WOp.I32AtomicLoad);
        s.If();
        s.I32Addr(ParkedCount); s.I32(1); s.Load(WOp.I32AtomicRmwAdd); s.Op(WOp.Drop);
        var loop = s.Loop();
        s.I32Addr(ParkFlag); s.Load(WOp.I32AtomicLoad);
        s.If();
        // (flag still set: sleep until it changes, woken by the release; a spurious wake loops back to the test)
        s.I32Addr(ParkFlag); s.I32(1); s.I64(-1); s.Load(WOp.MemoryAtomicWait32); s.Op(WOp.Drop);
        s.Br(loop);
        s.End();
        s.End();
        s.I32Addr(ParkedCount); s.I32(-1); s.Load(WOp.I32AtomicRmwAdd); s.Op(WOp.Drop);
        s.End();
    }

    void AddExport(string export, ValType[] ps, ValType[] rs, Action<Emitter> body)
    {
        var f = Module.AddFunction("il2native." + export, new FuncType(ps, rs));
        f.Exports.Add(export);
        body(new Emitter(f));
    }
}
