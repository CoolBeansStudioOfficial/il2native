#nullable enable
using System.Collections.Generic;
using System.Linq;
using Il2Native.IL.Ir;
using Internal.TypeSystem;

namespace Il2Native.IL.Lower;

// Exception filters, two-pass (SPEC 3): a filter runs before the finally blocks of the frames it would unwind, as the
// operation-tree front end did it (Compiler/Filters.cs), on IL:
//   - every try with catch clauses pushes a record [site, frame base] on a stack of its own (rt.eh.records) while its
//     body runs, and takes it off when the body is left either way (rt.eh_push / rt.eh_pop);
//   - a throw (and a rethrow) first walks the records from the top (rt.first_pass): each site's test (rt.eh_test)
//     says, without unwinding, which clause would take the exception: the type tests in order, and a filter's own
//     function, which runs on the method's frame (what a filter uses is a frame variable: Ir/FilterSlots.cs); the
//     deciding record and clause are noted (__eh_record, __eh_clause);
//   - then WASM's unwinding runs the finally blocks, and a try with a filter takes the exception only if it is the
//     decided record (rt.eh_decide), the clause decided; a decision for another record, stale or none (an exception
//     that came another way: the first pass of a later throw inside a finally) is taken again from that record.
//   - a filter's own function is a boundary (what escapes a filter is swallowed, the filter is false), and so is a
//     static constructor's wrapper (an exception out of a .cctor is the runtime's to wrap).
// A program without filters keeps no record: the functions are empty and the back end inlines them away.
// Threads: the IL front end compiles one thread today; the records then need a stack per thread.
public sealed partial class IlCompiler
{
    sealed record EhClauseInfo(TypeDesc? Type, LowFunction? Filter, bool OnePassFilter);
    readonly List<List<EhClauseInfo>> _ehSites = [[]]; // (site 0: a boundary, it takes everything)
    bool _anyFilter;
    LowGlobal? _ehTop, _ehRecord, _ehClause;
    LowFunction? _ehPush, _ehPop, _firstPass, _firstPassFrom, _ehDecide, _ehTest, _throwHook;
    const int EhRecordsSize = 1 << 17;

    LowGlobal EhGlobal(ref LowGlobal? g, string name) { if (g == null) { g = new LowGlobal(name, VK.I32, true, 0); Module.Globals.Add(g); } return g; }
    static readonly VK I = VK.I32;

    internal LowFunction EhPush => _ehPush ?? StandFn("rt.eh_push", "rt.eh_push", new LowSig([I, I], [I]), () => _ehPush ??= Module.AddFunction("rt.eh_push", new LowSig([I, I], [I])));
    internal LowFunction EhPop => _ehPop ?? StandFn("rt.eh_pop", "rt.eh_pop", new LowSig([I], []), () => _ehPop ??= Module.AddFunction("rt.eh_pop", new LowSig([I], [])));
    internal LowFunction FirstPass => _firstPass ?? StandFn("rt.first_pass", "rt.first_pass", new LowSig([I], []), () => _firstPass ??= Module.AddFunction("rt.first_pass", new LowSig([I], [])));
    internal LowFunction EhDecide => _ehDecide ?? StandFn("rt.eh_decide", "rt.eh_decide", new LowSig([I, I], [I]), () => _ehDecide ??= Module.AddFunction("rt.eh_decide", new LowSig([I, I], [I])));
    // (a finally block that runs during an unwind keeps the first pass's decision for the exception in flight: what is thrown and caught
    // inside it decides for itself, and the decision comes back when the block ends and the unwind goes on)
    LowFunction? _ehSaveRecord, _ehSaveClause, _ehRestore;
    internal LowFunction EhSaveRecord => _ehSaveRecord ?? StandFn("rt.eh_save_record", "rt.eh_save_record", new LowSig([], [I]), () => _ehSaveRecord ??= Module.AddFunction("rt.eh_save_record", new LowSig([], [I])));
    internal LowFunction EhSaveClause => _ehSaveClause ?? StandFn("rt.eh_save_clause", "rt.eh_save_clause", new LowSig([], [I]), () => _ehSaveClause ??= Module.AddFunction("rt.eh_save_clause", new LowSig([], [I])));
    internal LowFunction EhRestore => _ehRestore ?? StandFn("rt.eh_restore", "rt.eh_restore", new LowSig([I, I], []), () => _ehRestore ??= Module.AddFunction("rt.eh_restore", new LowSig([I, I], [])));
    /// <summary>(ex): before a throw, the exception's trace and the first pass.</summary>
    internal LowFunction ThrowHook
    {
        get
        {
            if (_throwHook != null) return _throwHook;
            if (InJob) return StandFn("rt.throw_hook", "rt.throw_hook", new LowSig([I], []), () => ThrowHook); // (at the join)
            _throwHook = Module.AddFunction("rt.throw_hook", new LowSig([I], []));
            // (the trace: DebugInfo.cs)
            if (TryCoreMethod("Il2Native.Runtime", "Rt", "OnThrow") is { } ot) _onThrow = FunctionFor(ot);
            return _throwHook;
        }
    }
    LowFunction? _onThrow;
    /// <summary>Rt.RaiseFirstChance (ex), for a rethrow when the program can add a first-chance handler (Ir.Constants.FirstChance).</summary>
    internal LowFunction? RaiseFirstChanceFn => _raiseFirstChance ?? (TryCoreMethod("Il2Native.Runtime", "Rt", "RaiseFirstChance") is { } m0
        ? (InJob ? FunctionFor(m0) : _raiseFirstChance ??= FunctionFor(m0)) : null); // (in a job: PreCreate's function, the field set off the jobs)
    LowFunction? _raiseFirstChance;

    internal int NewEhSite(List<(TypeDesc? type, LowFunction? filter, bool onePass)> clauses)
    {
        // (in a job: a stand-in number, the site numbered at the join in the job's order, its filters' stand-ins replaced)
        if (InJob) return StandInt(new object(), () => NewEhSite(clauses.Select(c => (c.type, c.filter == null ? null : R(c.filter), c.onePass)).ToList()));
        _ehSites.Add(clauses.Select(c => new EhClauseInfo(c.type, c.filter, c.onePass)).ToList());
        if (clauses.Any(c => c.filter != null || c.onePass)) _anyFilter = true;
        return _ehSites.Count - 1;
    }

    /// <summary>The bodies, once the program is known (before the type tests are written: eh_test makes some).</summary>
    void EmitEhSupport()
    {
        if (!_anyFilter)
        {
            if (_ehPush != null) new LowBuilder(_ehPush).I32(0);
            if (_ehDecide != null) new LowBuilder(_ehDecide).I32(0);
            if (_ehSaveRecord != null) new LowBuilder(_ehSaveRecord).I32(0);
            if (_ehSaveClause != null) new LowBuilder(_ehSaveClause).I32(0);
            if (_ehRestore != null) { var er = new LowBuilder(_ehRestore); }
            if (_throwHook != null) EmitThrowHookBody();
            return;
        }
        var top = EhGlobal(ref _ehTop, "__eh_top");
        var record = EhGlobal(ref _ehRecord, "__eh_record");
        var clauseG = EhGlobal(ref _ehClause, "__eh_clause");
        var records = ThreadBuild ? null : NamedStatic("rt.eh.records", EhRecordsSize, 8);
        // (the threaded build: the records stack is in the thread's own block, after its thread statics: one per thread)
        void RecBase(LowBuilder em) { if (records != null) em.I32Addr(records); else { em.GGet(TlsBaseGlobal); em.I32Addr(new LateAddr(() => { TlsOffsets(); return _ehTlsOff; })); em.Op(LOp.I32Add); } }
        _ = EhPush; _ = EhPop; _ = FirstPass; _ = EhDecide; _ = EhSaveRecord; _ = EhSaveClause; _ = EhRestore;
        new LowBuilder(_ehSaveRecord!).GGet(record);
        new LowBuilder(_ehSaveClause!).GGet(clauseG);
        { var er = new LowBuilder(_ehRestore!); er.Get(0); er.GSet(record); er.Get(1); er.GSet(clauseG); }
        _ehTest = Module.AddFunction("rt.eh_test", new LowSig([I, I, I], [I]));
        _firstPassFrom = Module.AddFunction("rt.first_pass_from", new LowSig([I, I], []));
        {
            // eh_push(site, frame base) -> the record
            var e = new LowBuilder(_ehPush!);
            int r = e.AddLocal(I);
            e.GGet(top); e.Op(LOp.I32Eqz); e.If(); RecBase(e); e.GSet(top); e.End();
            e.GGet(top); e.Set(r);
            // (more tries under way than the records hold: the stack overflows, as .NET's would long before)
            e.Get(r); RecBase(e); e.Op(LOp.I32Sub); e.I32(EhRecordsSize - 8); e.Op(LOp.I32GeU); e.If(); e.Unreachable(); e.End();
            e.Get(r); e.Get(0); e.Store(LOp.I32Store);
            e.Get(r); e.Get(1); e.Store(LOp.I32Store, 4);
            e.Get(r); e.I32(8); e.Op(LOp.I32Add); e.GSet(top);
            e.Get(r);
        }
        {
            // eh_pop(record): the records from it on are gone (twice is harmless)
            var e = new LowBuilder(_ehPop!);
            e.Get(0); e.GSet(top);
        }
        {
            // first_pass_from(ex, record): from that record down, the first whose test takes the exception
            var e = new LowBuilder(_firstPassFrom);
            int c = e.AddLocal(I);
            var brk = e.Block(); var loop = e.Loop();
            e.Get(1); RecBase(e); e.Op(LOp.I32LtS); e.BrIf(brk);
            e.Get(1); e.Load(LOp.I32Load); e.Get(1); e.Load(LOp.I32Load, 4); e.Get(0); e.Call(_ehTest); e.Tee(c);
            e.If(); e.Get(1); e.GSet(record); e.Get(c); e.GSet(clauseG); e.Return(); e.End();
            e.Get(1); e.I32(8); e.Op(LOp.I32Sub); e.Set(1);
            e.Br(loop);
            e.End(); e.End();
            e.I32(-1); e.GSet(record); e.I32(0); e.GSet(clauseG);
        }
        {
            var e = new LowBuilder(_firstPass!);
            e.GGet(top); e.Op(LOp.I32Eqz); e.If(); e.I32(-1); e.GSet(record); e.Return(); e.End();
            e.Get(0); e.GGet(top); e.I32(8); e.Op(LOp.I32Sub); e.Call(_firstPassFrom);
        }
        {
            // eh_decide(ex, record) -> the clause this record's try takes (0: none)
            var e = new LowBuilder(_ehDecide!);
            int r = e.AddLocal(I), c = e.AddLocal(I);
            e.GGet(record); e.Set(r);
            e.Get(r); e.Get(1); e.Op(LOp.I32Ne);
            e.If();
            // (none, nothing found, or a stale decision for a record above this one: decided again from here)
            e.Get(r); e.Op(LOp.I32Eqz); e.Get(r); e.I32(-1); e.Op(LOp.I32Eq); e.Op(LOp.I32Or); e.Get(r); e.Get(1); e.Op(LOp.I32GtU); e.Op(LOp.I32Or);
            e.If(); e.Get(0); e.Get(1); e.Call(_firstPassFrom); e.End();
            e.End();
            e.I32(0); e.Set(c);
            e.GGet(record); e.Get(1); e.Op(LOp.I32Eq);
            e.If(); e.GGet(clauseG); e.Set(c); e.I32(0); e.GSet(record); e.End();
            e.Get(c);
        }
        {
            // eh_test(site, frame base, ex) -> the clause (1-based) the site's try would take, or 0
            var e = new LowBuilder(_ehTest);
            e.Get(0); e.Op(LOp.I32Eqz); e.If(); e.I32(1); e.Return(); e.End();
            for (int s = 1; s < _ehSites.Count; s++)
            {
                e.Get(0); e.I32(s); e.Op(LOp.I32Eq); e.If();
                var cl = _ehSites[s];
                for (int k = 0; k < cl.Count; k++)
                {
                    var c = cl[k];
                    // (a filter this method keeps in one pass: the site says it may take it, and decides when reached)
                    if (c.OnePassFilter || c.Filter == null && (c.Type == null || c.Type.IsObject)) { e.I32(k + 1); e.Return(); break; }
                    if (c.Filter != null) { e.Get(1); e.Get(2); e.Call(c.Filter); }
                    else { e.Get(2); e.Call(IsInstFn(c.Type!)); }
                    e.If(); e.I32(k + 1); e.Return(); e.End();
                }
                e.I32(0); e.Return();
                e.End();
            }
            e.I32(0);
        }
        if (_throwHook != null) EmitThrowHookBody();
    }

    void EmitThrowHookBody()
    {
        var e = new LowBuilder(_throwHook!);
        if (_onThrow != null) { e.Get(0); e.Call(_onThrow); }
        if (_anyFilter) { e.Get(0); e.Call(FirstPass); }
    }
}

sealed partial class FunctionLowering
{
    readonly Dictionary<FRegion, bool> _twoPass = new();

    /// <summary>A try with catch clauses: its site, and its record pushed; the record's local.</summary>
    int EhEnter(FRegion tr)
    {
        bool twoPass = tr.Handlers.Any(h => !h.Filter.IsNull) && !_body.FiltersOnePass;
        var clauses = new List<(TypeDesc?, LowFunction?, bool)>();
        foreach (var h in tr.Handlers)
        {
            if (!h.Filter.IsNull) clauses.Add(twoPass ? (null, MakeFilterFn(h.Filter), false) : (null, null, true));
            else clauses.Add((h.CatchType is { IsObject: false } ct ? ct : null, null, false));
        }
        int site = C.NewEhSite(clauses);
        int rec = E.AddLocal(VK.I32);
        var siteConst = E.I32(site); if (site >= LowJob.StandBase) siteConst.X = LowJob.IntMark; // (a job's stand-in number: given at the join)
        if (_fb >= 0) { E.Get(_fb); _frameBaseEscapes = true; } else E.I32(0); E.Call(C.EhPush); E.Set(rec);
        _twoPass[tr] = twoPass;
        return rec;
    }

    /// <summary>At the catch: the clause the first pass decided (a try with a filter; else -1), the record gone.</summary>
    int EhCaught(FRegion tr, int rec, int obj)
    {
        int clause = -1;
        if (_twoPass[tr]) { clause = E.AddLocal(VK.I32); E.Get(obj); E.Get(rec); E.Call(C.EhDecide); E.Set(clause); }
        E.Get(rec); E.Call(C.EhPop);
        return clause;
    }

    void EhLeave(int rec) { E.Get(rec); E.Call(C.EhPop); }

    /// <summary>A filter as a function of its own: (the method's frame base, the exception) -> whether it takes it.</summary>
    LowFunction MakeFilterFn(FRegion f)
    {
        var fn = C.JobFunction($"filter {f.Start:x} in {_body.Method}", new LowSig([VK.I32, VK.I32], [VK.I32]));
        var fl = new FunctionLowering(C, _body, _own, _tested, fn);
        fl.RunFilter(f);
        // (its body out of the thread's arena: FBody.Settle)
        fl.E.Body.Settle();
        return fn;
    }

    void RunFilter(FRegion f)
    {
        // (the method's frame: what the filter uses is there; its own struct values have their slots there too)
        _fb = 0;
        _handlerLocals[f] = (1, -1);
        int fr = E.AddLocal(VK.I32);
        _filterResult[f] = fr;
        // (a boundary: a throw inside the filter is decided here)
        int brec = E.AddLocal(VK.I32);
        E.I32(0); E.I32(0); E.Call(C.EhPush); E.Set(brec);
        var done = E.Block();
        var caught = E.Block(VK.I32);
        E.TryTable(null, (0, C.ExceptionTag, caught));
        var fe = E.Block();
        _filterEnd[f] = fe;
        EmitLevel(new Level(f, f.Entry), null);
        E.End();
        E.Br(done);
        E.End();
        E.Unreachable();
        E.End();
        // an exception out of the filter: swallowed, the filter is false; what the filter held let go
        E.Call(C.Rt.Release);
        foreach (var (node, l) in _local) if (node.Op != Opc.Arg && node.Kind == VK.Ref) { E.Get(l); E.Call(C.Rt.Release); }
        E.I32(0); E.Set(fr);
        E.End();
        E.Get(brec); E.Call(C.EhPop);
        E.Get(fr);
    }
}
