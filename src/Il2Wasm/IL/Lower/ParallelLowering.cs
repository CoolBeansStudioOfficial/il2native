#nullable enable
using System;
using System.Collections.Generic;
using System.Reflection;
using Il2Wasm.IL.Cache;
using Il2Wasm.IL.Memory;
using Il2Wasm.Wasm;
using Internal.TypeSystem;
using Internal.TypeSystem.Ecma;
using WOp = Il2Wasm.Wasm.Op;

namespace Il2Wasm.IL.Lower;

// F2, shift 1's parallel lowering (docs/design/SHIFT-1.md 3.4; the inventory docs/design/shift-1-parallel/lowering-inventory.md).
//
// The lowering queue is drained in waves. A wave is the queue's longest prefix of methods lowered from the reach phase's body
// (no variant, no late import, no substitution, a body with no import error). For each, in queue order on the compiling
// thread, everything before FunctionLowering runs as CompileMethodCore runs it (Take, the facts' merge, the guarded
// devirtualization, the if-conversion, the plan). Then the wave's methods are lowered on the executor's threads, each with a
// buffering SymbolLog: every maker and note lowering reaches is routed to the log (IlCompiler.Wave), answered with the real
// object when it exists (a memo's hit, PeekFunction) or a stand-in. Then, in queue order on the compiling thread, each log is
// replayed to the compiler (ApplyTo: the calls the serial loop makes, in its order) and the body patched from stand-ins to the
// answers. So the module gets the functions, type ids, table slots, literals, positions, scopes and notes in the serial order.
//
// Fail-safe, not trusted: a maker no log routes throws on a wave thread (WasmModule.SerialOnly: an addition to the module, a
// data blob, a static block, a link or exception site, a diagnostic other than a warning, a preinitialization), and so does
// any other failure. That method is then lowered again serially in its place (re-imported and re-planned: import is
// deterministic), after the logs before it and before the logs after it. Each such case is counted (IL2WASM_WAVE_STATS=1).
//
// On only with IL2WASM_PARALLEL (more than one worker), on the dataflow engine's path (IL2WASM_NO_DATAFLOW=1 keeps the loop),
// and never in the measuring modes that read the emitting thread (IL2WASM_COUNT_RC, IL2WASM_STATS, the rcstats mode).
// IL2WASM_NO_PARALLEL_LOWERING=1: the serial loop. The test of the shift: every suite's module byte-identical with and
// without IL2WASM_PARALLEL (docs/STATUS.md's testing cases).
public sealed partial class IlCompiler
{
    /// <summary>The wave log of the calling thread, when it lowers a method of a parallel wave (null: the serial loop).</summary>
    static SymbolLog? Wave => WasmModule.Wave as SymbolLog;
    /// <summary>The calling thread lowers a method of a parallel wave.</summary>
    internal static bool InWave => WasmModule.Wave != null;
    /// <summary>A function a wave's log answered with a stand-in (its type is not known yet).</summary>
    internal bool IsWaveStandIn(WasmFunction f) => Wave?.IsStandIn(f) == true;
    /// <summary>A function lowering fills itself (a filter): added to the module, or in a wave at its place in queue order.</summary>
    internal WasmFunction OwnFunction(string name, FuncType type) => Wave is { } w ? w.OwnFunction(name, type) : Module.AddFunction(name, type);

    static readonly bool s_noParallelLowering = Environment.GetEnvironmentVariable("IL2WASM_NO_PARALLEL_LOWERING") == "1";
    static readonly bool s_waveStats = Environment.GetEnvironmentVariable("IL2WASM_WAVE_STATS") == "1";
    /// <summary>IL2WASM_WAVE_FORCE_FALLBACK=1 (a check of the fallback path): every wave method is lowered again serially.</summary>
    static readonly bool s_waveForceFallback = Environment.GetEnvironmentVariable("IL2WASM_WAVE_FORCE_FALLBACK") == "1";
    static readonly bool s_waveParallelPlans = Environment.GetEnvironmentVariable("IL2WASM_WAVE_PARALLEL_PLANS") == "1";
    /// <summary>A wave's plans are made one at a time in queue order (not IL2WASM_WAVE_PARALLEL_PLANS=1): a plan on a wave thread
    /// may then make what only the serial order may make (the inliner's prototypes, Ir/Inline.cs).</summary>
    internal static bool WavePlansInOrder => !s_waveParallelPlans;
    /// <summary>The most methods in one wave (a bound on the memory the plans of a wave hold at once).</summary>
    const int MaxWave = 256;

    readonly LoweringWaves.Stats _waveStats = new();
    int _waveSerialOnly, _waveFailed;
    bool? _wavesOn;
    ParallelImportExecutor? _waveExecutor;

    /// <summary>Whether this round lowers in waves (read once per round: the switches are the compile's).</summary>
    bool WavesOn()
    {
        if (s_noParallelLowering || _flow == null || RcStats != null || Emitter.RcSites != null || Emitter.CountingRc) return false;
        int workers = CacheSettings.ParallelWorkers(Environment.GetEnvironmentVariable("IL2WASM_PARALLEL"));
        if (workers <= 1) return false;
        // (the per-key memos lowering reads are concurrent; the whole-program ones are made once here, before any wave)
        _ = Groups;
        if (Solution is { } sol)
        {
            sol.FreezeReads();
            _ = sol.Threaded;
            if (sol.Threaded) _ = sol.ThreadEscape;
        }
        _waveExecutor = new ParallelImportExecutor(workers) { ParallelFrom = 2 };
        return true;
    }

    /// <summary>The lowering queue drained: the serial loop, or waves (the module is the same).</summary>
    void DrainQueue()
    {
        if (!(_wavesOn ??= WavesOn()))
        {
            while (_queue.Count > 0) { var (m, f) = _queue.Dequeue(); CompileMethod(m, f); }
            return;
        }
        var wave = new List<WaveItem>();
        while (_queue.Count > 0)
        {
            wave.Clear();
            WaveItem? failedPrepare = null;
            while (_queue.Count > 0 && wave.Count < MaxWave)
            {
                var (m, f) = _queue.Peek();
                if (!Wavable(m, f)) break;
                _queue.Dequeue();
                var item = new WaveItem(m, f);
                if (!Prepare(item, plan: wave.Count == 0)) { failedPrepare = item; break; }
                wave.Add(item);
            }
            if (wave.Count > 0) RunWave(wave);
            if (failedPrepare is { } fp) { NotCompiled(fp.M, fp.F, fp.Failure!); continue; }
            // (a method that stays serial: CompileMethod as the loop does it)
            if (wave.Count == 0 && _queue.Count > 0) { var (m, f) = _queue.Dequeue(); CompileMethod(m, f); }
        }
    }

    /// <summary>Ends the round's waves (the executor's threads) and reports them.</summary>
    void EndWaves()
    {
        if (_waveExecutor == null) return;
        if (s_waveStats) Console.Error.WriteLine($"waves: round {_round}: {_waveStats}, lowered again serially {_waveSerialOnly} (unrouted requests) + {_waveFailed} (other failures)");
        _waveExecutor.Dispose();
        _waveExecutor = null;
        _wavesOn = null;
    }

    sealed class WaveItem(MethodDesc m, WasmFunction f)
    {
        public readonly MethodDesc M = m;
        public readonly WasmFunction F = f;
        public Il2Wasm.IL.Ir.Body? Body;
        /// <summary>The body as the reach phase held it (a copy made when it was taken), for <see cref="LowerAgain"/>.</summary>
        public Il2Wasm.IL.Ir.Body? Held;
        /// <summary>Not planned: an earlier method's plan ended the wave (RunWave runs it in the next).</summary>
        public bool Deferred;
        public MethodPlan? Plan;
        public Exception? Failure;
    }

    /// <summary>A method CompileMethodCore lowers from the reach phase's body with nothing between (no variant, no late
    /// import, no substitution, no import error, a body); the others stay serial and end the wave before them.</summary>
    bool Wavable(MethodDesc m, WasmFunction f)
    {
        if (_variantOf.ContainsKey(f)) return false;
        if (s_why != null && m.ToString()!.Contains(s_why) || s_dump != null && m.ToString()!.Contains(s_dump)) return false;
        if (_solver?.Peek(m) is not { ErrorBeforeImport: false, Il: not null, Error: null }) return false;
        return Facts.Substitutions.Method(m) == null;
    }

    /// <summary>CompileMethodCore up to the lowering, on the compiling thread in queue order: false when it failed as the
    /// serial loop's catch takes it (then <see cref="NotCompiled"/> is its end, after the wave before it).</summary>
    bool Prepare(WaveItem item, bool plan)
    {
        var (m, f) = (item.M, item.F);
        _compiling = m;
        try
        {
            PhaseLog.Lowered++;
            // (the body is taken at the method's planning turn, not here: until then the reach phase holds it, as the serial loop
            // leaves it held until the method's turn (the inliner copies a held body, Ir/Inline.cs, and imports a taken one again))
            var u = _solver!.Peek(m)!;
            _askers.Remove(m, out _); _askers[m] = null;
            var typical = m.GetTypicalMethodDefinition() as EcmaMethod;
            if (typical?.IsAggressiveInlining == true) f.InlineHint = true;
            if (typical?.IsNoInlining == true) f.NoInline = true;
            try
            {
                // (the method's facts are merged at its planning turn (TakeShaped), as the serial loop merges them, between the plans before
                // it and its own, and its inlined callees' facts in its plan: the facts' sets then fill in the serial order (the reflectable
                // closure walks them, f16). With the plans made concurrently, here)
                if (u.Summary != null && s_waveParallelPlans) Facts.Merge(u.Summary);
                // (the wave's first method is planned here, after the waves before it were applied, as the serial loop plans it; the others on
                // their wave thread: a plan's own requests (a preinitialization's literals and type ids, the inlined callees' facts) then go to the
                // method's log or make it fall back, in queue order, instead of coming before the earlier methods' requests)
                if (plan) { item.Body = TakeShaped(item); item.Plan = PlanMethod(m, item.Body); }
                return true;
            }
            catch (Exception e) when (e is NotSupportedException or InvalidProgramException)
            {
                item.Failure = e;
                return false;
            }
        }
        finally { _compiling = null; }
    }

    /// <summary>A wave method's body, taken from the reach phase at its planning turn (in queue order), with what CompileMethodCore
    /// does to it before the plan.</summary>
    Il2Wasm.IL.Ir.Body TakeShaped(WaveItem item)
    {
        var u = _solver!.Take(item.M)!;
        if (u.Summary != null && !s_waveParallelPlans) Facts.Merge(u.Summary);
        var body = u.TakeBody()!;
        // (a copy of it as the reach phase held it: the method lowered again serially lowers that, as the serial loop would)
        item.Held = Il2Wasm.IL.Ir.BodyCopy.Of(body);
        Il2Wasm.IL.Ir.GuardedDevirt.Run(body, Solution);
        Il2Wasm.IL.Ir.IfConversion.Run(body);
        return body;
    }

    /// <summary>The serial loop's catch: a method that cannot be compiled (lenient: a trap and a warning).</summary>
    void NotCompiled(MethodDesc m, WasmFunction f, Exception e)
    {
        _compiling = m;
        try
        {
            BoxFromIdConstructed(m);
            if (!Lenient) throw new InvalidOperationException($"{m}: {e.Message}\n  reached from: {WhyReached(m)}", e);
            Warn(DiagnosticIds.NotCompiled, "not compiled: " + e.Message);
            f.Body.Clear(); f.Locals.Clear(); new Emitter(f).Op(WOp.Unreachable);
        }
        finally { _compiling = null; }
    }

    /// <summary>B11d's box-from-id site's constructed types (CompileMethodCore's first request).</summary>
    void BoxFromIdConstructed(MethodDesc m)
    {
        if (_solver != null && Solver.IsBoxFromIdSite(m)) foreach (var bt in _solver.BoxFromIdTypes) Constructed(bt);
    }

    void RunWave(List<WaveItem> wave)
    {
        int n = wave.Count;
        _waveStats.Waves++;
        _waveStats.Methods += n;
        var canon = CurrentCanonState;
        // (the fixed point's fact view lowering reads, Dependencies.cs's FinalView: read only, set on each wave thread as on this one)
        var view = Il2Wasm.IL.Reach.RoundFacts.Current;
        var logs = new SymbolLog[n];
        var snaps = new FunctionSnapshot[n];
        var index = new int[n];
        for (int i = 0; i < n; i++)
        {
            logs[i] = new SymbolLog(new CompilerSymbols(this, wave[i].M), buffer: true) { PeekFunction = PeekFunction, PeekVariant = PeekVariant };
            snaps[i] = FunctionSnapshot.Of(wave[i].F);
            index[i] = i;
        }
        if (n < 2) _waveStats.SerialWaves++;
        // (the plans are made one at a time in queue order: a plan reads and fills the memory analysis's whole-program memos
        // (ProgramBorrows' effects, the solution's key ids and set pool), which are neither concurrent nor, made in another
        // order, the serial loop's; the cache job's parallel mode: a corrupted Dictionary in DestroyEffects, and modules
        // differing from the serial loop's. The executor hands items out in index order, so a thread waiting for its turn
        // waits only on items already running. IL2WASM_WAVE_PARALLEL_PLANS=1: planned concurrently)
        int turn = 0;
        var gate = new object();
        // (a plan that cannot be made on a wave thread (a request only the serial order may make) ends the wave after its method: that
        // method is lowered again serially in its place, and must be planned before the plans after it, as the serial loop plans it (its
        // inlined callees' facts, f16). The methods after it not planned yet are planned in a wave of their own after this one's)
        int stop = n;
        _waveExecutor!.Run(index, i =>
        {
            var item = wave[i];
            var log = logs[i];
            var old = WasmModule.Wave;
            var oldView = Il2Wasm.IL.Reach.RoundFacts.Current;
            WasmModule.Wave = log;
            Il2Wasm.IL.Reach.RoundFacts.Current = view;
            bool myTurn = false;
            try
            {
                using var cs = EnterCanonState(canon);
                using var rn = RouteCanonNotes((set, key) => log.Note(NoteKind.CanonSpec, key, null, set));
                if (!s_waveParallelPlans) { lock (gate) { while (turn != i) System.Threading.Monitor.Wait(gate); } myTurn = true; }
                try
                {
                    if (myTurn && i >= stop) { item.Deferred = true; return; }
                    try
                    {
                        item.Body ??= TakeShaped(item);
                        if (s_waveForceFallback) throw new WaveSerialOnlyException("IL2WASM_WAVE_FORCE_FALLBACK");
                        BoxFromIdConstructed(item.M);
                        item.Plan ??= PlanMethod(item.M, item.Body);
                    }
                    catch when (myTurn) { stop = i + 1; throw; }
                }
                finally { if (myTurn) lock (gate) { turn++; System.Threading.Monitor.PulseAll(gate); } }
                new FunctionLowering(this, item.Body!, item.Plan, item.F).Run();
            }
            catch (Exception e) { item.Failure = e; }
            finally { WasmModule.Wave = old; Il2Wasm.IL.Reach.RoundFacts.Current = oldView; }
        });
        // (in queue order: each log replayed and its body patched, or the method lowered again serially in its place)
        List<WaveItem>? deferred = null;
        for (int i = 0; i < n; i++)
        {
            var item = wave[i];
            if (item.Deferred) { item.Deferred = false; (deferred ??= []).Add(item); continue; }
            item.Body = null; item.Plan = null;
            if (item.Failure == null) item.Held = null;
            if (item.Failure == null)
            {
                _compiling = item.M;
                try
                {
                    logs[i].ApplyTo(new CompilerSymbols(this, item.M));
                    logs[i].Patch(item.F);
                }
                finally { _compiling = null; }
                continue;
            }
            if (item.Failure is WaveSerialOnlyException) _waveSerialOnly++; else _waveFailed++;
            if (s_waveStats) Console.Error.WriteLine($"waves: {item.M} lowered again serially: {item.Failure.Message}");
            snaps[i].Restore(item.F);
            item.Failure = null;
            LowerAgain(item.M, item.F, item.Held);
            item.Held = null;
        }
        if (deferred != null) RunWave(deferred);
    }

    /// <summary>A wave's method lowered serially in its place: the body the reach phase held (a copy: the wave's lowering may have
    /// changed the body), or imported afresh when it was never taken, planned again, then lowered as CompileMethodCore lowers it,
    /// with its catch.</summary>
    void LowerAgain(MethodDesc m, WasmFunction f, Il2Wasm.IL.Ir.Body? held)
    {
        _compiling = m;
        try
        {
            BoxFromIdConstructed(m);
            try
            {
                Il2Wasm.IL.Ir.Body body;
                if (held != null) body = held;
                else
                {
                    var u = ImportMethod(m);
                    u.Error?.Throw();
                    body = u.TakeBody()!;
                }
                Il2Wasm.IL.Ir.GuardedDevirt.Run(body, Solution);
                Il2Wasm.IL.Ir.IfConversion.Run(body);
                var plan = PlanMethod(m, body);
                new FunctionLowering(this, body, plan, f).Run();
            }
            catch (Exception e) when (e is NotSupportedException or InvalidProgramException)
            {
                if (!Lenient) throw new InvalidOperationException($"{m}: {e.Message}\n  reached from: {WhyReached(m)}", e);
                Warn(DiagnosticIds.NotCompiled, "not compiled: " + e.Message);
                f.Body.Clear(); f.Locals.Clear(); new Emitter(f).Op(WOp.Unreachable);
            }
        }
        finally { _compiling = null; }
    }

    /// <summary>The function a Function request is answered with, when it exists (read only: no thread writes the table while a
    /// wave lowers).</summary>
    WasmFunction? PeekFunction(MethodDesc m) => _functions.TryGetValue(m, out var f) ? f : null;
    WasmFunction? PeekVariant(MethodDesc m, Variant v) =>
        v.Kind == VariantKind.Entry ? PeekFunction(m) : _variantFns.TryGetValue((m, v), out var f) ? f : null;

    /// <summary>A function's fields before a wave lowered into it: a method lowered again serially starts from them.</summary>
    sealed class FunctionSnapshot
    {
        static readonly FieldInfo[] s_fields = typeof(WasmFunction).GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
        readonly object?[] _values = new object?[s_fields.Length];
        List<ValType> _locals = [];
        List<Instr> _body = [];

        public static FunctionSnapshot Of(WasmFunction f)
        {
            var s = new FunctionSnapshot();
            for (int i = 0; i < s_fields.Length; i++) s._values[i] = s_fields[i].GetValue(f);
            s._locals = [.. f.Locals]; s._body = [.. f.Body];
            return s;
        }

        // (not the table's fields: a log replayed before this method's may have put the function in the table; not the lists,
        // restored by content below)
        static bool Kept(FieldInfo fi) => fi.IsInitOnly || fi.Name is nameof(WasmFunction.InTable) or nameof(WasmFunction.TableIndex) or nameof(WasmFunction.TableRoot)
            or nameof(WasmFunction.Locals) or nameof(WasmFunction.Body) or nameof(WasmFunction.Exports);

        public void Restore(WasmFunction f)
        {
            for (int i = 0; i < s_fields.Length; i++) if (!Kept(s_fields[i])) s_fields[i].SetValue(f, _values[i]);
            f.Locals.Clear(); f.Locals.AddRange(_locals);
            f.Body.Clear(); f.Body.AddRange(_body);
        }
    }

    /// <summary>The compiler's own symbols for one method's requests, as a wave's log replays them (on the compiling thread, in
    /// queue order, with _compiling the method). Only what the makers route reaches it.</summary>
    sealed class CompilerSymbols(IlCompiler c, MethodDesc at) : ISymbols, SymbolLog.IStaticFields
    {
        public IAddress StaticField(FieldDesc f) => c.StaticAddress(f);
        public MethodDesc? At => at;
        public WasmFunction Function(MethodDesc m) => c.FunctionFor(m);
        public WasmFunction Variant(MethodDesc m, Variant v) => c.VariantFor(m, v);
        public WasmFunction Dispatch(MethodDesc slot) => c.DispatchFor(slot);
        public WasmFunction GuardFallback(MethodDesc slot, TypeDesc[] tested) => c.GuardFallback(slot, tested);
        public WasmFunction Generated(SymbolKey key) => throw Unrouted("Generated");
        public WasmFunction OwnFunction(string name, FuncType type) => c.Module.AddFunction(name, type);
        public int TypeId(TypeDesc t) => c.TypeId(t);
        public void Constructed(TypeDesc t) => c.Constructed(t);
        public IAddress Literal(string s) => c.StringLiteral(s);
        public IAddress StaticAddress(TypeDesc owner, int block) => throw Unrouted("StaticAddress");
        public IAddress? Data(SymbolKey key) => null;
        public WasmGlobal Global(SymbolKey key) => throw Unrouted("Global");
        public int TableSlot(WasmFunction f) => c.Module.TableSlot(f);
        public IAddress LinkSite(string description) => throw Unrouted("LinkSite");
        public IAddress EhSite(IReadOnlyList<(TypeDesc? Type, WasmFunction? Filter, bool OnePass)> clauses) => throw Unrouted("EhSite");
        public int Position(MethodDesc m, int ilOffset) => c.PositionOf(m, ilOffset);
        public int InlineScope(Il2Wasm.IL.Ir.InlineFrame? frame, MethodDesc bodyMethod) => c.InlineScopeOf(frame, bodyMethod);
        public void Warn(string id, string message, MethodDesc? where, int ilOffset) => c.Warn(id, message, where, ilOffset);

        public void Note(NoteKind kind, object? a = null, object? b = null, int i = 0)
        {
            switch (kind)
            {
                case NoteKind.Boxed: c.Boxed((TypeDesc)a!); break;
                case NoteKind.BlockingWait: c.NoteBlockingWait((MethodDesc)a!, (MethodDesc)b!, i); break;
                case NoteKind.CanonStructArray: c.NoteCanonStructArray((ArrayType)a!); break;
                case NoteKind.DynThreadStatics: c.NoteDynThreadStatics(); break;
                case NoteKind.Token: c.NoteToken(a!); break;
                case NoteKind.TypeOf: c.NoteTypeOf((TypeDesc)a!); break;
                case NoteKind.Reflectable: c.Reflectable((TypeDesc)a!); break;
                case NoteKind.StableStatic:
                {
                    var (fn, f, slot) = ((WasmFunction, FieldDesc, IAddress))a!;
                    c.NoteStableStatic(fn, at, f, slot);
                    break;
                }
                case NoteKind.CanonSpec: ApplyCanonNote(i, a!); break;
                case NoteKind.IlLiteral: c._ilLiterals.Add((string)a!); break;
                case NoteKind.CoreIndirect: c.CoreIndirect((MethodDesc)a!); break;
                case NoteKind.RtEntry: c.RtEntry((TypeDesc)a!); break;
                case NoteKind.UnivArena: c.RequestUniversalArena(); break;
                case NoteKind.InlinedFacts:
                {
                    var su = (MethodSummary)a!;
                    c.Facts.Merge(su); c.Facts.AddDirectCallees(at, su.Direct);
                    break;
                }
                default: throw Unrouted("note " + kind);
            }
        }

        static InvalidOperationException Unrouted(string what) => new($"a wave's log holds a request no maker routes: {what}");
    }
}
