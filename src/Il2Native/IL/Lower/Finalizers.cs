#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using Internal.TypeSystem;

using Il2Native.IL.Ir;

namespace Il2Native.IL.Lower;

// Finalizers and weak references (SPEC 5.4), through the runtime the operation-tree front end drove
// (Boundary/ObjectMarks.cs, GC.Mono.cs, GCHandle.Mono.cs, DependentHandle.cs): the compiler's part is the destroy
// path. An object of a class with a finalizer, at its last release:
//   - ObjectMarks.OnFinalize clears the short weak handles to it (before the finalizer, as .NET clears them) and
//     says whether GC.SuppressFinalize skipped the finalizer;
//   - unless it was finalized before (Rt.FinalizedBit: an object its finalizer brought back is not finalized again
//     unless GC.ReRegisterForFinalize asks), the finalizer runs with a temporary count of 1; if the count is more
//     afterwards, the finalizer stored the object somewhere and it lives on (the temporary count goes like any);
//   - ObjectMarks.OnDestroy clears what is left (handles that track resurrection, a ConditionalWeakTable's entries);
//   - then its references are released and its memory freed.
// The marks are compiled in only when the program sets one (ObjectMarks.SetAt is reached); without them only the
// finalizer's part is there. In IL a C# destructor already calls its base class's (try { body } finally
// { base.Finalize(); }), so the most derived override is the one call (the operation-tree front end called the chain
// itself: Roslyn's operations leave the base call out).
// A finalizer runs as .NET's finalizer thread (SPEC 5.4): FinalizerThread.Enter before it and
// Leave after it (Boundary/FinalizerThread.cs) switch the thread statics, and so the current thread, its execution
// context and the owner Monitor records, to the finalizer thread's; an exception that escapes it is reported to the
// host and ends the instance (FinalizerThread.Escaped), as it ends the process under .NET. Only a destroy that runs a
// finalizer pays for it.
public sealed partial class IlCompiler
{
    readonly HashSet<TypeDesc> _finRequested = [];
    bool _marks;
    MethodDesc? _onDestroy, _onFinalize;
    LowFunction? _finEnter, _finLeave, _finEscaped;

    /// <summary>The finalizer an object of the type runs (the most derived override of Object.Finalize), or null.</summary>
    public static long PFin, PFinN;
    internal static MethodDesc? FinalizerOf(TypeDesc x)
    {
        long t0 = System.Diagnostics.Stopwatch.GetTimestamp();
        var r = x is DefType { IsValueType: false, IsInterface: false } && !x.IsArray && !x.IsString && !x.IsObject ? x.GetFinalizer() : null;
        System.Threading.Interlocked.Add(ref PFin, System.Diagnostics.Stopwatch.GetTimestamp() - t0); System.Threading.Interlocked.Increment(ref PFinN);
        return r;
    }

    /// <summary>Each constructed type's finalizer is compiled; the marks' destroy hooks once a mark can be set. True
    /// when anything new was queued (ResolveDispatch's fixed point).</summary>
    bool RequestFinalizers()
    {
        bool any = false;
        foreach (var x in _constructedOrder.ToList())
        {
            if (!_finRequested.Add(x)) continue;
            if (FinalizerOf(x) is { } fin && !_functions.ContainsKey(fin)) { FunctionFor(fin); any = true; }
            if (_finEnter == null && FinalizerOf(x) != null && TryCoreMethod("Il2Native.Runtime", "FinalizerThread", "Enter") is { } enter)
            {
                _finEnter = FunctionFor(enter);
                _finLeave = FunctionFor(CoreMethod("Il2Native.Runtime", "FinalizerThread", "Leave"));
                _finEscaped = FunctionFor(CoreMethod("Il2Native.Runtime", "FinalizerThread", "Escaped"));
                any = true;
            }
        }
        // (a mark can be set: with the fixed point, its method's node is live (the hooks are that node's rule, Dependencies.cs LoweringNeeds); lowering
        // reads the node, not the functions it has made so far)
        if (!_marks && TryCoreMethod("Il2Native.Runtime", "ObjectMarks", "SetAt") is { } set && (_flow != null ? _flow.IsLive(new Il2Native.IL.Reach.Dataflow.MethodNode(set)) : _functions.ContainsKey(set)))
        {
            _marks = true;
            _onDestroy = CoreMethod("Il2Native.Runtime", "ObjectMarks", "OnDestroy");
            _onFinalize = CoreMethod("Il2Native.Runtime", "ObjectMarks", "OnFinalize");
            FunctionFor(_onDestroy); FunctionFor(_onFinalize);
            // (a group that goes clears the weak handles to all its members first: Rt.WeakDyingAll, Lower/Groups.cs)
            if (Groups.Any) { FunctionFor(CoreMethod("Il2Native.Runtime", "ObjectMarks", "Any")); FunctionFor(CoreMethod("Il2Native.Runtime", "ObjectMarks", "WeakDying")); }
            any = true;
        }
        return any;
    }

    FieldDesc? _marksCount;
    /// <summary>ObjectMarks.OnDestroy(local 0), its result dropped, called only when some object has a mark (its own first test, ObjectMarks.s_count == 0,
    /// returns at once: a call for every object that dies, in a program that never marks one).</summary>
    void EmitOnDestroy(LowBuilder e)
    {
        var t = _ctx.SystemModule.GetType(System.Text.Encoding.UTF8.GetBytes("Il2Native.Runtime"), System.Text.Encoding.UTF8.GetBytes("ObjectMarks"), throwIfNotFound: true);
        _marksCount ??= t.GetFields().FirstOrDefault(f => f.IsStatic && f.GetName() == "s_count");
        if (_marksCount != null) { EmitStaticAddr(e, _marksCount); e.Load(LOp.I32Load); e.If(); }
        e.Get(0); e.Call(FunctionFor(_onDestroy!)); e.Drop();
        if (_marksCount != null) e.End();
    }
    /// <summary>The finalizer of the object in local 0, run as the finalizer thread: FinalizerThread.Enter, the call in a
    /// try_table whose catch reports the exception and ends the instance (FinalizerThread.Escaped), FinalizerThread.Leave.</summary>
    void EmitFinalizerCall(LowBuilder e, MethodDesc fin)
    {
        if (_finEnter == null) { e.Get(0); e.Call(FunctionFor(fin)); return; }
        e.Call(_finEnter);
        var done = e.Block();
        var caught = e.Block(VK.I32);
        e.TryTable(null, (0, ExceptionTag, caught));
        e.Get(0); e.Call(FunctionFor(fin));
        e.End();
        e.Br(done);
        e.End();
        e.Call(_finEscaped!); e.Unreachable();
        e.End();
        e.Call(_finLeave!);
    }

    LowFunction? _finSwap;
    /// <summary>Rt.FinSwap (FinalizerThread.Enter and Leave): its body is written once every block of thread statics is known (EmitFinSwapLate).</summary>
    internal LowFunction FinSwapFn => _finSwap ?? StandFn("rt.fin_swap", "rt.fin_swap", new LowSig([], []), () => _finSwap ??= Module.AddFunction("rt.fin_swap", new LowSig([], []))); // (in a job: at the join)

    /// <summary>GenerateLate's end: rt.fin_swap exchanges each block of thread statics of a type outside Il2Native.Runtime (the
    /// runtime's own stay the real thread's: the code the finalizer interrupted is still under way there) with its place
    /// in the finalizer thread's block, a static of its own (so what the finalizer thread's statics hold is reachable
    /// from the statics, as a thread's are). In the threaded build the blocks are the current thread's (at __tls_base);
    /// without threads a thread static is a static of its own block. The thread statics of instances made at run time (DynTypes'
    /// thread blocks) are exchanged by their list's head.</summary>
    void EmitFinSwapLate()
    {
        if (_finSwap == null) return;
        static bool RuntimeOwned(TypeDesc t)
        {
            for (var x = t as MetadataType; x != null; x = x.ContainingType)
                if (x.ContainingType == null) return x.GetNamespace() == "Il2Native.Runtime";
            return false;
        }
        var blocks = new List<(Func<LowBuilder, int> cur, int size)>();
        if (ThreadBuild)
        {
            foreach (var ((owner, kind), i) in _tlsBlockAt.OrderBy(kv => _tlsBlockKeys[kv.Value], StringComparer.Ordinal).ThenBy(kv => kv.Value))
            {
                if (kind is not (2 or 3) || RuntimeOwned(owner) || _tlsBlocks[i].size <= 0) continue;
                int j = i;
                blocks.Add((em => { em.GGet(TlsBaseGlobal); em.I32Addr(new LateAddr(() => TlsOffsets()[j])); em.Op(LOp.I32Add); return 0; }, _tlsBlocks[i].size));
            }
        }
        else
        {
            foreach (var ((owner, kind), i) in _staticBlockAt.OrderBy(kv => _staticBlockKeys[kv.Value], StringComparer.Ordinal).ThenBy(kv => kv.Value))
            {
                if (kind is not (2 or 3) || RuntimeOwned(owner) || _staticBlocks[i].size <= 0) continue;
                int j = i;
                blocks.Add((em => { em.I32Addr(new LateAddr(() => _blockOffsets[j])); return 0; }, _staticBlocks[i].size));
            }
        }
        int total = 0;
        var at = new int[blocks.Count];
        for (int k = 0; k < blocks.Count; k++) { at[k] = total; total += (blocks[k].size + 7) & ~7; }
        var save = NamedStatic("rt.fin.statics", Math.Max(8, total), 8);
        // rt.swap_bytes(a, b, n): n bytes at a and at b exchanged (words, then the bytes left)
        var swap = Module.AddFunction("rt.swap_bytes", new LowSig([VK.I32, VK.I32, VK.I32], []));
        {
            var w = new LowBuilder(swap);
            int t = w.AddLocal(VK.I32);
            var exit = w.Block(); var top = w.Loop();
            w.Get(2); w.I32(4); w.Op(LOp.I32LtU); w.BrIf(exit);
            w.Get(0); w.Load(LOp.I32Load); w.Set(t);
            w.Get(0); w.Get(1); w.Load(LOp.I32Load); w.Store(LOp.I32Store);
            w.Get(1); w.Get(t); w.Store(LOp.I32Store);
            w.Get(0); w.I32(4); w.Op(LOp.I32Add); w.Set(0);
            w.Get(1); w.I32(4); w.Op(LOp.I32Add); w.Set(1);
            w.Get(2); w.I32(4); w.Op(LOp.I32Sub); w.Set(2);
            w.Br(top); w.End(); w.End();
            var exit2 = w.Block(); var top2 = w.Loop();
            w.Get(2); w.Op(LOp.I32Eqz); w.BrIf(exit2);
            w.Get(0); w.Load(LOp.I32Load8U); w.Set(t);
            w.Get(0); w.Get(1); w.Load(LOp.I32Load8U); w.Store(LOp.I32Store8);
            w.Get(1); w.Get(t); w.Store(LOp.I32Store8);
            w.Get(0); w.I32(1); w.Op(LOp.I32Add); w.Set(0);
            w.Get(1); w.I32(1); w.Op(LOp.I32Add); w.Set(1);
            w.Get(2); w.I32(1); w.Op(LOp.I32Sub); w.Set(2);
            w.Br(top2); w.End(); w.End();
        }
        var e = new LowBuilder(_finSwap);
        for (int k = 0; k < blocks.Count; k++)
        {
            blocks[k].cur(e);
            e.I32Addr(save, at[k]);
            e.I32(blocks[k].size);
            e.Call(swap);
        }
        // (the thread statics of instances made at run time (MakeGenericType over shared code) are blocks DynTypes.ThreadStaticBase
        // makes per thread, listed from DynTypes.s_threadBlocks, a runtime thread static: the list's head is exchanged with the
        // finalizer thread's, so the finalizer makes and keeps blocks of its own and the code it interrupted keeps its own (f666).
        if (_releaseDynThread != null
            && _ctx.SystemModule.GetType("Il2Native.Runtime"u8, "DynTypes"u8, throwIfNotFound: false) is MetadataType dyn && dyn.GetField("s_threadBlocks"u8) is { IsThreadStatic: true } head)
        {
            var saveHead = NamedStatic("rt.fin.made_tls", 4, 4);
            EmitStaticAddr(e, head);
            e.I32Addr(saveHead, 0);
            e.I32(4);
            e.Call(swap);
        }
    }
    /// <summary>In a destroy function (the object in local 0): the finalizer and the weak handles, before the object's
    /// references are released. Leaves the destruction (EmitDestroyLeave) when the finalizer brought the object back.</summary>
    void EmitFinalizeStep(LowBuilder e, TypeDesc x)
    {
        var fin = FinalizerOf(x);
        if (fin == null)
        {
            if (_marks) EmitOnDestroy(e);
            return;
        }
        const int finalizedBit = 0x20000000;
        if (_marks) { e.Get(0); e.Call(FunctionFor(_onFinalize!)); } else e.I32(1);
        e.If();
        e.Get(0); e.Load(LOp.I32Load, 8); e.I32(finalizedBit); e.Op(LOp.I32And); e.Op(LOp.I32Eqz);
        e.If();
        e.Get(0); e.Get(0); e.Load(LOp.I32Load, 8); e.I32(finalizedBit); e.Op(LOp.I32Or); e.Store(LOp.I32Store, 8);
        // (the finalizer runs with a temporary count: its own uses of the object count on it as on any)
        e.Get(0); e.I32(1); e.Store(LOp.I32Store);
        EmitFinalizerCall(e, fin);
        // (brought back: it lives on, and the temporary count goes like any other)
        // (threads: the temporary count taken back in one step, as another thread the finalizer handed the object to
        // may count it meanwhile: Threads.cs)
        if (ThreadBuild) { e.Get(0); e.I32(1); e.I32(0); e.Load(LOp.I32AtomicRmwCmpxchg); e.I32(1); e.Op(LOp.I32Ne); }
        else { e.Get(0); e.Load(LOp.I32Load); e.I32(1); e.Op(LOp.I32Ne); }
        e.If(); e.Get(0); e.Call(Rt.Release); EmitDestroyLeave(e); e.End();
        if (!ThreadBuild) { e.Get(0); e.I32(0); e.Store(LOp.I32Store); }
        e.End();
        e.End();
        if (_marks) EmitOnDestroy(e);
    }
}
