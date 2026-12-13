#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using PL = Il2Native.IL.Lower.PhaseLog;

// The whole-program fixed point: NativeAOT's DependencyAnalyzer marking loop (static and
// conditional dependencies, a mark stack, the reason of every edge; dotnet/runtime
// src/coreclr/tools/aot/ILCompiler.DependencyAnalysisFramework/DependencyAnalyzer.cs, MIT, (c) .NET Foundation and
// Contributors) with the program's facts as lattice cells in the same loop, each read recorded so that a node is processed
// again, and only that node, when a fact it read descends (or, for a coarse read, when its answer changes). il2native's
// code, written to that design.
//
// The order (audit): the queue is taken whole as a batch. Each node of the batch runs its source
// with a buffering context: its reads are answered from the cells as they stand at the batch's start and logged, its sink
// calls recorded, not applied. Then, serially, every batch node's reads are registered (ascending id) and every node's sink
// calls replayed (ascending id). Node ids are interned only in the replay. So the result, including where widening falls,
// is the same with one worker or many (ME-B.4: every node of a batch, of every kind, is processed on the run's workers; what a source
// keeps across processings is either the node's own (one worker at a time: a node is in a batch once), a memo of a pure function, or
// given to the merge through IMergeSink).
namespace Il2Native.IL.Reach.Dataflow;

public sealed class EngineOptions
{
    /// <summary>IL2NATIVE_DATAFLOW_CHECK=1: a node processed again must keep every dependency and set member and give no
    /// stronger contribution (a source must be monotone in what it reads).</summary>
    public bool Check = Environment.GetEnvironmentVariable("IL2NATIVE_DATAFLOW_CHECK") is "1" or "log";
    /// <summary>IL2NATIVE_DATAFLOW_CHECK=log: every violation is printed and counted (Engine.Violations), and the run goes on, so
    /// one compile lists all of them.</summary>
    public bool CheckLog = Environment.GetEnvironmentVariable("IL2NATIVE_DATAFLOW_CHECK") == "log";
    /// <summary>With CheckLog: each violation printed (else only counted, Engine.Violations and ViolationsOf).</summary>
    public bool CheckPrint = true;
    /// <summary>A range cell that descends more than this many times goes to Bottom (widening: termination).</summary>
    public int RangeWidening = 3;
    /// <summary>IL2NATIVE_DATAFLOW_TRACE=1: each batch, each resume, the totals.</summary>
    public bool Trace = Environment.GetEnvironmentVariable("IL2NATIVE_DATAFLOW_TRACE") == "1";
    /// <summary>IL2NATIVE_DATAFLOW_TRACE_EVERY=n: the batch line every n batches (50).</summary>
    internal static readonly int TraceEvery = int.TryParse(Environment.GetEnvironmentVariable("IL2NATIVE_DATAFLOW_TRACE_EVERY"), out var te) && te > 0 ? te : 50;
    /// <summary>Called on the engine's thread with true before a batch's nodes are processed (on the workers) and with false after,
    /// before the merge: the host freezes what a processing may read that is not a cell (Lower/Dependencies.cs FlowEngine: the loaded
    /// assemblies an unqualified type name is looked up in), so every node of the batch reads the same, whatever the workers' timing.</summary>
    public Action<bool>? BatchPhase;
    /// <summary>Every switch an import depends on that is not a fact (feature switches, substitutions, threads, checked, the
    /// plugins' paths and content hashes): the persisted import cache's key names it.</summary>
    public string ImportConfig = "";
    /// <summary>(tests) Each batch's nodes run their sources in reverse order: what an executor's order may be. The result
    /// must not change (the sink calls are replayed in id order whatever the order they were made in).</summary>
    public bool ReverseOrder;
    /// <summary>Called with each node as it is marked; it may throw to stop the run (Lower/Threads.cs: the single-threaded build
    /// stops at Threads.SpawnCore).</summary>
    public Action<DepNode>? OnMarked;
    /// <summary>A batch takes the queued nodes never processed when there are any, and the ones to process again only when there are
    /// none: an import done again then sees the facts its new callees gave, not each step of them (the self-compile's reach: 296,000
    /// imports, where every queued node in each batch had passed 430,000 a third of the way). The fixed point is the one the engine
    /// reaches in any order, but for what depends on the order of the steps: a range widened after RangeWidening changes, a value
    /// rise (f549: one more box from a type id, 314 B). IL2NATIVE_NO_FRESH_FIRST=1: every queued node in each batch.</summary>
    public bool FreshFirst = Environment.GetEnvironmentVariable("IL2NATIVE_NO_FRESH_FIRST") != "1";
    /// <summary>The step at the fixed point (ME-A.4): called by Run each time the queue is empty, with the fixed point as it stands; the
    /// nodes it returns are rooted and the same run goes on, until it returns none the graph has not marked. Only for the rules that cannot
    /// be a node's (a cell that is still Top at the fixed point is not a monotone fact; a resolution over the whole program), each named
    /// where the step is written (Lower/Dependencies.cs FixedPointSteps).</summary>
    public Func<Result, List<(DepNode Node, string Why)>>? AtFixedPoint;
}

/// <summary>The engine's workers for one Run (ME-B.4): threads of a deep stack that wait between batches; the engine's thread works too.
/// A batch is a list fixed beforehand; each item is one node's processing into its own context, taken in any order by any worker.
/// A failure is the lowest item's that failed, as a serial loop's.</summary>
sealed class EngineWorkers : IDisposable
{
    readonly Thread[] _threads;
    readonly SemaphoreSlim _go = new(0);
    readonly ManualResetEventSlim _done = new(false);
    volatile bool _stop;
    Action<int>? _item;
    int _count, _next, _pending, _failedAt;
    Exception? _failure;
    readonly object _gate = new();

    public int Count => _threads.Length + 1;

    public EngineWorkers(int workers)
    {
        _threads = new Thread[workers - 1];
        for (int t = 0; t < _threads.Length; t++)
        {
            _threads[t] = new Thread(Loop, 256 << 20) { IsBackground = true, Name = "il2native engine " + (t + 1) };
            _threads[t].Start();
        }
    }

    void Loop()
    {
        // (ranges are on in a processing, as on the engine's thread: Val.EngineThread)
        Val.EngineThread = true;
        for (; ; )
        {
            _go.Wait();
            if (_stop) return;
            Drain();
            if (Interlocked.Decrement(ref _pending) == 0) _done.Set();
        }
    }

    void Drain()
    {
        var item = _item!;
        for (; ; )
        {
            int i = Interlocked.Increment(ref _next);
            if (i >= _count || i > Volatile.Read(ref _failedAt)) return;
            try { item(i); }
            catch (Exception e) { lock (_gate) if (i < _failedAt) { _failedAt = i; _failure = e; } }
        }
    }

    /// <summary>item(0..count-1) on every worker; returns when all are done.</summary>
    public void Run(int count, Action<int> item)
    {
        _item = item; _count = count; _next = -1; _failedAt = int.MaxValue; _failure = null;
        _pending = _threads.Length;
        _done.Reset();
        _go.Release(_threads.Length);
        Drain();
        if (_threads.Length > 0) _done.Wait();
        _item = null;
        if (_failure != null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(_failure).Throw();
    }

    public void Dispose()
    {
        _stop = true;
        _go.Release(_threads.Length);
        foreach (var t in _threads) t.Join();
        _go.Dispose(); _done.Dispose();
    }
}

/// <summary>A processing's view can also take what it keeps for later processings outside the cells (a memo whose first writer wins):
/// applied at the merge, in node order, so that no processing of the same batch sees it and the first writer is the lowest node, not the
/// fastest worker (ME-B.4).</summary>
public interface IMergeSink
{
    void Merge(Action atMerge);
}

/// <summary>A monotonicity violation found by the check: a source is not monotone in the facts it reads.</summary>
public sealed class DataflowCheckException(string message) : Exception(message);

/// <summary>What a source of the engine can also give: the summary the last import of a method made (Result.Summary).</summary>
public interface ISummarySource
{
    Il2Native.IL.Memory.MethodSummary? Summary(Internal.TypeSystem.MethodDesc m);
}

public sealed class Engine
{
    readonly IReadOnlyList<IDependencySource> _sources;
    readonly EngineOptions _o;

    // the graph: interned nodes with ids in first-mark order, the edges with their reasons
    readonly Dictionary<DepNode, int> _ids = new();
    readonly List<DepNode> _nodes = [];
    readonly Dictionary<DepNode, List<(DepNode Target, int From, string Reason)>> _pending = new();
    readonly List<(int From, DepNode Condition, DepNode Target, string Reason)> _conditionals = [];

    // the facts: cells, who read each (plainly, or by a coarse question with the answer it got)
    readonly Dictionary<Cell, Val> _values = new();
    readonly Dictionary<Cell, TypeSet> _types = new();
    readonly Dictionary<Cell, HashSet<object>> _sets = new();
    readonly Dictionary<Cell, List<object>> _setOrder = new();
    readonly Dictionary<Cell, int> _descents = new();
    readonly Dictionary<Cell, HashSet<int>> _readers = new();
    readonly Dictionary<Cell, Dictionary<int, List<Asked>>> _askers = new();
    /// <summary>The askers of Contains(key) answered no, by cell and key (AskHint), and each asker's (cell, key)s.</summary>
    readonly Dictionary<Cell, Dictionary<object, List<int>>> _keyed = new();
    readonly Dictionary<int, List<(Cell, object)>> _keyedOf = new();
    internal static readonly bool s_noAskHints = Environment.GetEnvironmentVariable("IL2NATIVE_NO_ASK_HINTS") == "1";
    readonly Dictionary<int, List<Cell>> _readCells = new();
    readonly Dictionary<int, Read[]> _readsOf = new();
    // (with the check: each node's reads in the processing before its last, and the targets its last processing declared
    // as replacements)
    readonly Dictionary<int, Read[]> _prevReadsOf = new();
    readonly Dictionary<int, HashSet<DepNode>> _replacementsOf = new();
    // each node's dependencies as its last processing declared them (static targets; conditionals with their condition)
    readonly Dictionary<int, List<(DepNode Target, DepNode? Condition, string Reason)>> _lastDeps = new();
    readonly List<(DepNode Node, string Reason)> _roots = [];
    readonly HashSet<DepNode> _rootSet = [];

    // the check: each node's last dependencies, set members and contributions
    readonly Dictionary<int, HashSet<object>>? _depsOf;
    readonly Dictionary<int, Dictionary<Cell, object>>? _contribOf;

    // the queue: node ids to process; a node is in it at most once
    readonly SortedSet<int> _queue = new();
    public int Processed, Redone, Batches, Resumes, Cutoffs, Violations, FixedPointSteps;
    long _importsDone;
    /// <summary>The value or type contributions that rose downstream of a lost replacement, accepted: counted, and listed under CheckLog.</summary>
    public int ValueRises;
    /// <summary>The nodes the check found not monotone (CheckLog), each once, in the order found.</summary>
    public readonly List<string> ViolationsOf = [];
    readonly HashSet<int> _violators = [];
    public long Ticks;
    int _runs;
    EngineWorkers? _workers;
    /// <summary>The workers of a run: Work.Workers (the cores, at most 16; IL2NATIVE_PROCESSORS=n, the workers gate's switch, that many).</summary>
    static int WorkerCount => Il2Native.IL.Ir.Work.Workers;
    /// <summary>A batch smaller than this is processed on the engine's thread (waking the workers costs more).</summary>
    const int s_parallelFrom = 32;
    // (the merge's scratch, cleared and not made again: a node's read cells, deduplicated)
    readonly HashSet<Cell> _seenScratch = new();

    sealed record Asked(Func<IReadOnlyCollection<object>, object?> Question, object? Answer);

    public Engine(IReadOnlyList<IDependencySource> sources, EngineOptions? options = null)
    {
        _sources = sources;
        _o = options ?? new EngineOptions();
        if (_o.Check) { _depsOf = new(); _contribOf = new(); }
    }

    public EngineOptions Options => _o;
    public int NodeCount => _nodes.Count;
    internal IReadOnlyList<IDependencySource> Sources => _sources;

    /// <summary>A root of the graph. Callable again after Run, to resume: the facts only descend and the marked set only
    /// grows, so a resumed run reaches the same fixed point as one that had the root from the start.</summary>
    public void Root(DepNode n, string reason)
    {
        if (_rootSet.Add(n)) _roots.Add((n, reason));
        Mark(n, -1, reason);
    }

    void Mark(DepNode n, int from, string reason)
    {
        if (!_ids.TryGetValue(n, out int id))
        {
            id = _nodes.Count;
            _ids[n] = id;
            _nodes.Add(n);
            _queue.Add(id);
            // (a node marked makes the conditional dependencies waiting on it real; and is a fact: IsMarked readers run again)
            if (_pending.Remove(n, out var waiting)) foreach (var (t, f, r) in waiting) Mark(t, f, r);
            Changed(new Cell('m', n));
            if (s_why != null)
            {
                _whyFrom.Add((from, reason));
                if (n.ToString()!.Contains(s_why, StringComparison.Ordinal)) PrintWhy(id);
            }
            _o.OnMarked?.Invoke(n);
        }
    }

    /// <summary>IL2NATIVE_DATAFLOW_WHY=text: when a node whose name holds the text is marked, the chain of first marks that
    /// led to it (each node, the node that marked it and why), to stderr.</summary>
    static readonly string? s_why = Environment.GetEnvironmentVariable("IL2NATIVE_DATAFLOW_WHY") is { Length: > 0 } w ? w : null;
    readonly List<(int From, string Reason)> _whyFrom = [];
    void PrintWhy(int id)
    {
        Console.Error.WriteLine($"dataflow why: {_nodes[id]}");
        for (int k = 0; id >= 0 && k < 200; k++)
        {
            var (from, reason) = _whyFrom[id];
            Console.Error.WriteLine($"  <- {(from >= 0 ? _nodes[from].ToString() : "root")}  ({reason})");
            id = from;
        }
    }

    /// <summary>Processes the queue to the fixed point (again after more roots: a resume).</summary>
    public Result Run()
    {
        var sw = Stopwatch.StartNew();
        if (_runs++ > 0) Resumes++;
        int before = _nodes.Count;
        // (ranges are on in the engine's meets: Val.EngineThread)
        bool wasEngine = Val.EngineThread;
        Val.EngineThread = true;
        long t0 = PL.Start();
        // (the workers of this run, ME-B.4: one per core (Work.Workers: IL2NATIVE_PROCESSORS, the workers gate's switch); none for one)
        int workers = WorkerCount;
        _workers = workers > 1 ? new EngineWorkers(workers) : null;
        try
        {
            for (; ; )
            {
                while (_queue.Count > 0) RunBatch();
                if (_o.AtFixedPoint == null) break;
                // (the step at the fixed point: what it finds unmarked is rooted, and the run goes on from it. Its time is a phase of its own:
                // the batches' before it are "engine")
                PL.Mark("r0 engine");
                var add = _o.AtFixedPoint(new Result(this));
                FixedPointSteps++;
                PL.Mark("r0 fixed point step");
                // (a node the step asks for is a root, so it is live, whether or not another node marked it before)
                // (and a new root can make live what was marked and not live, which the step reads: it runs again until it adds no root)
                bool grew = false;
                foreach (var (n, why) in add) if (!_rootSet.Contains(n)) { Root(n, why); grew = true; }
                if (!grew) break;
            }
        }
        finally { _workers?.Dispose(); _workers = null; Val.EngineThread = wasEngine; PL.End(PL.T.EngineRun, t0); }
        sw.Stop();
        Ticks += sw.ElapsedTicks;
        if (s_evaluations != null) WriteEvaluations();
        if (_o.Trace) Console.Error.WriteLine($"dataflow: run {_runs}: {_nodes.Count - before} nodes marked, {_nodes.Count} in all; {Batches} batches, {Processed} processed, {Redone} redone, {Cutoffs} cut off; {sw.ElapsedMilliseconds} ms");
        return new Result(this);
    }

    void RunBatch()
    {
        Batches++;
        int[] ids;
        if (_o.FreshFirst && _queue.Count > 0)
        {
            var fresh = new List<int>();
            foreach (var q in _queue) if (!_done.Contains(q)) fresh.Add(q);
            if (fresh.Count > 0) { ids = fresh.ToArray(); foreach (var q in ids) _queue.Remove(q); }
            else { ids = new int[_queue.Count]; _queue.CopyTo(ids); _queue.Clear(); }
        }
        else { ids = new int[_queue.Count]; _queue.CopyTo(ids); _queue.Clear(); }
        foreach (var q in ids) _done.Add(q);
        if (s_evaluations != null) foreach (var q in ids) { while (_evals.Count <= q) _evals.Add(0); _evals[q]++; }
        var ctxs = new Ctx[ids.Length];
        int methods = 0;
        foreach (var q in ids) if (_nodes[q] is MethodNode) methods++;
        // (every node of the batch, of every kind, processed against the cells as they stand at the batch's start, each into its own
        // context: nothing is written to the graph or the cells until the merge below, so a processing is a function of (node, the facts at
        // the batch's start) and the workers' number and timing cannot change a context. Below s_parallelFrom nodes, on this thread.)
        _o.BatchPhase?.Invoke(true);
        try
        {
            int count = ids.Length;
            void One(int j) { int k = _o.ReverseOrder ? count - 1 - j : j; ctxs[k] = Buffered(ids[k]); }
            if (_workers == null || count < s_parallelFrom) for (int j = 0; j < count; j++) One(j);
            else _workers.Run(count, One);
        }
        finally { _o.BatchPhase?.Invoke(false); }
        // (then, serially and in id order: every node's reads registered, then every node's sink calls replayed)
        long t0 = PL.Start();
        for (int k = 0; k < ids.Length; k++) Register(ids[k], ctxs[k] ?? throw new InvalidOperationException($"dataflow: the executor did not run {_nodes[ids[k]]}"));
        PL.End(PL.T.EngineRegister, t0);
        t0 = PL.Start();
        for (int k = 0; k < ids.Length; k++) Replay(ids[k], ctxs[k]);
        PL.End(PL.T.EngineReplay, t0);
        // (the contexts' lists back to the pool: registered and replayed, nothing reads them again)
        if (!s_noCtxPool) foreach (var c in ctxs) c.Recycle(_ctxLists);
        _importsDone += methods;
        if (_o.Trace && Batches % EngineOptions.TraceEvery == 0) Console.Error.WriteLine($"dataflow: batch {Batches} at {Il2Native.IL.Lower.PhaseLog.Stamp} s: {ids.Length} nodes ({methods} imports, {_importsDone} in all), {_nodes.Count} marked, {_queue.Count} queued");
    }

    /// <summary>Every source that handles the node, in source order, run against the cells as they stand with one context
    /// (one processing per node; its reads and sink calls recorded).</summary>
    Ctx Buffered(int id)
    {
        var n = _nodes[id];
        var ctx = new Ctx(this, id, _ctxLists);
        Interlocked.Increment(ref Processed);
        long t0 = PL.Start();
        foreach (var s in _sources)
            if (s.Handles(n)) s.Dependencies(n, ctx, ctx);
        PL.End(n is MethodNode ? PL.T.EngineMethod : PL.T.EngineOther, t0);
        return ctx;
    }

    void Register(int id, Ctx ctx)
    {
        // (the reads of the processing before go: a node is processed again for what it reads now)
        if (_readCells.Remove(id, out var old))
            foreach (var c in old)
            {
                if (_readers.TryGetValue(c, out var rs)) rs.Remove(id);
                if (_askers.TryGetValue(c, out var a)) a.Remove(id);
            }
        if (_keyedOf.Remove(id, out var keyedOld))
            foreach (var (c, key) in keyedOld)
                if (_keyed.TryGetValue(c, out var byKey) && byKey.TryGetValue(key, out var ids)) ids.Remove(id);
        // (the node's list of the processing before, cleared, and the merge's scratch set: no new collections per node)
        var cells = old ?? new List<Cell>();
        cells.Clear();
        var seen = _seenScratch;
        seen.Clear();
        foreach (var r in ctx.Reads)
        {
            if (seen.Add(r.Cell)) cells.Add(r.Cell);
            if (r.Question == null)
            {
                if (!_readers.TryGetValue(r.Cell, out var rs)) _readers[r.Cell] = rs = [];
                rs.Add(id);
            }
            else if (r.Hint is { } h && (h.Final?.Invoke(r.Answer) == true || h.Key != null && r.Answer is Coarse.YesNo { Value: true }))
            {
                // (an answer the set's growth cannot change: nothing to ask again)
            }
            else if (r.Hint is { Key: { } key })
            {
                // (no to Contains(key): only the addition of key can change it)
                if (!_keyed.TryGetValue(r.Cell, out var byKey)) _keyed[r.Cell] = byKey = new();
                if (!byKey.TryGetValue(key, out var ids)) byKey[key] = ids = [];
                ids.Add(id);
                if (!_keyedOf.TryGetValue(id, out var ko)) _keyedOf[id] = ko = [];
                ko.Add((r.Cell, key));
            }
            else
            {
                if (!_askers.TryGetValue(r.Cell, out var a)) _askers[r.Cell] = a = new();
                if (!a.TryGetValue(id, out var l)) a[id] = l = [];
                l.Add(new Asked(r.Question, r.Answer));
            }
        }
        _readCells[id] = cells;
        if (_depsOf != null && _readsOf.TryGetValue(id, out var before)) _prevReadsOf[id] = before;
        _readsOf[id] = ctx.Reads.ToArray();
    }

    void Replay(int id, Ctx ctx)
    {
        HashSet<object>? deps = _depsOf != null ? [] : null;
        // (the node's list of the processing before, cleared: it is replaced whole)
        if (_lastDeps.TryGetValue(id, out var last)) last.Clear();
        else _lastDeps[id] = last = [];
        Dictionary<Cell, object>? contribs = _contribOf != null ? new() : null;
        HashSet<DepNode>? replaced = null;
        foreach (var op in ctx.Ops)
            switch (op.Kind)
            {
                case OpKind.Static or OpKind.Replacement:
                    deps?.Add(op.Target!);
                    if (op.Kind == OpKind.Replacement && deps != null) (replaced ??= []).Add(op.Target!);
                    last.Add((op.Target!, null, op.Reason!));
                    Mark(op.Target!, id, op.Reason!);
                    break;
                case OpKind.Conditional:
                    deps?.Add(("if", op.Condition!, op.Target!));
                    last.Add((op.Target!, op.Condition!, op.Reason!));
                    _conditionals.Add((id, op.Condition!, op.Target!, op.Reason!));
                    if (_ids.ContainsKey(op.Condition!)) Mark(op.Target!, id, op.Reason!);
                    else
                    {
                        if (!_pending.TryGetValue(op.Condition!, out var l)) _pending[op.Condition!] = l = [];
                        l.Add((op.Target!, id, op.Reason!));
                    }
                    break;
                case OpKind.Contribute:
                    if (contribs != null) contribs[op.Cell] = contribs.TryGetValue(op.Cell, out var p) ? Val.Meet((Val)p, op.Value) : op.Value;
                    MeetValue(op.Cell, op.Value);
                    break;
                case OpKind.ContributeTypes:
                    if (contribs != null) contribs[op.Cell] = contribs.TryGetValue(op.Cell, out var pt) ? ((TypeSet)pt).Meet(op.Types) : op.Types;
                    MeetTypes(op.Cell, op.Types);
                    break;
                case OpKind.Add:
                    deps?.Add(("in", op.Cell, op.Member!));
                    AddTo(op.Cell, op.Member!);
                    break;
            }
        // (what a processing keeps for later processings outside the cells (IMergeSink: a memo whose first writer wins), applied here, in node order)
        if (ctx.AtMerge is { } am) { foreach (var a in am) a(); am.Clear(); }
        if (deps != null) CheckMonotone(id, deps, contribs!, replaced);
    }

    void CheckMonotone(int id, HashSet<object> deps, Dictionary<Cell, object> contribs, HashSet<DepNode>? replaced)
    {
        var n = _nodes[id];
        _replacementsOf.Remove(id, out var replacedBefore);
        if (replaced != null) _replacementsOf[id] = replaced;
        if (_depsOf!.TryGetValue(id, out var before))
        {
            var lost = new List<object>();
            foreach (var d in before)
                if (!deps.Contains(d) && !Folded(id, d) && !(replacedBefore != null && d is DepNode dn && replacedBefore.Contains(dn) && ReadChanged(id))
                    // (a slot set is a slot use's facts without its calls: the use declared in its place covers it, the stock call back once a
                    // fact-guarded rule gives up)
                    && !(d is SlotSetNode ss && deps.Contains(new SlotUseNode(ss.Slot)))) lost.Add(d);
            if (lost.Count > 0)
            {
                Violation(id, $"{n}: processed again under weaker facts, it lost {ShowFirst(lost, 5)} (a source must be monotone)");
                // (log mode: each loss reported once)
                deps.UnionWith(lost);
            }
        }
        _depsOf[id] = deps;
        // (a value rise downstream of a lost replacement: in a processing that lost a replacement after a changed read, a
        // value or type contribution may rise; a cell is the meet of all its contributions, so it cannot. Never a lost
        // dependency.)
        bool lostOne = false;
        if (replacedBefore != null) foreach (var d in replacedBefore) if (!deps.Contains(d)) { lostOne = true; break; }
        bool lostReplacement = lostOne && ReadChanged(id);
        if (!_contribOf!.TryGetValue(id, out var prev)) _contribOf[id] = prev = new();
        foreach (var (c, v) in contribs)
        {
            if (prev.TryGetValue(c, out var pv))
            {
                bool weaker = v is Val vv ? Val.Meet((Val)pv, vv).Equals(vv) : ((TypeSet)pv).Meet((TypeSet)v).Equals((TypeSet)v);
                // (a replacement's argument cells may become different once a read answer changed, as the replacement may go)
                if (!weaker && c.Kind == 'a' && c.Key is Internal.TypeSystem.MethodDesc am && (replacedBefore?.Contains(new MethodNode(am)) == true || replaced?.Contains(new MethodNode(am)) == true) && ReadChanged(id)) { prev[c] = v; continue; }
                // (and a callee's argument cells when one of its calls folded (ruling C: the node read its return, not Top): the
                // meet of the calls that are left can be narrower. To rule on; f178.)
                if (!weaker && c.Kind == 'a' && (c.Key is Internal.TypeSystem.MethodDesc fm ? Folded(id, new MethodNode(fm)) : c.Key is string fk && Folded(id, new KeyNode(fk)))) { prev[c] = v; continue; }
                if (!weaker && lostReplacement)
                {
                    ValueRises++;
                    if (_o.CheckLog && _o.CheckPrint) Console.Error.WriteLine($"dataflow check: {n}: value rise downstream of a lost replacement: {c} went from {pv} to {v}");
                    prev[c] = v; continue;
                }
                if (!weaker) { Violation(id, $"{n}: processed again under weaker facts, its contribution to {c} went from {pv} to {v} (a source must be monotone)"); continue; }
            }
            prev[c] = v;
        }
    }

    /// <summary>The one allowed loss (ruling C): a call folded once its callee's return is known. Losing
    /// MethodNode(c) (or KeyNode(c)) is accepted only when the node, in this processing, read c's return cell (or its has-return cell) and
    /// the answer was no longer Top; every other loss stays an error.</summary>
    bool Folded(int id, object lost)
    {
        // (a KeyNode stands for a method by its key in the engine's own checks)
        object? c = lost switch { MethodNode m => m.Method, KeyNode k => k.Key, _ => null };
        if (c == null || !_readsOf.TryGetValue(id, out var reads)) return false;
        foreach (var r in reads)
            if (r.Kind == ReadKind.Value && r.Cell.Kind is 'r' or 'h' && Equals(r.Cell.Key, c) && ((Val)r.Answer!).State != Val.S.Top) return true;
        return false;
    }

    /// <summary>The second allowed loss (ruled): a target the processing before declared as
    /// a Replacement (a fact-guarded rule's helper), lost only when this processing read a cell whose answer changed.</summary>
    bool ReadChanged(int id)
    {
        if (!_prevReadsOf.TryGetValue(id, out var before) || !_readsOf.TryGetValue(id, out var now)) return false;
        // (per cell and kind, the reads in order: the i-th before against the i-th now, a read that appeared or went counts
        // as a change; a second Ask of one cell is another question.)
        static Dictionary<(Cell, ReadKind), List<Read>> ByKey(IEnumerable<Read> reads)
        {
            var d = new Dictionary<(Cell, ReadKind), List<Read>>();
            foreach (var r in reads) { if (!d.TryGetValue((r.Cell, r.Kind), out var l)) d[(r.Cell, r.Kind)] = l = []; l.Add(r); }
            return d;
        }
        var was = ByKey(before);
        var are = ByKey(now);
        if (was.Count != are.Count) return true;
        foreach (var (k, l) in are)
        {
            if (!was.TryGetValue(k, out var p) || p.Count != l.Count) return true;
            for (int i = 0; i < l.Count; i++)
                if (k.Item2 == ReadKind.Set ? p[i].Count != l[i].Count : !Equals(p[i].Answer, l[i].Answer)) return true;
        }
        return false;
    }

    void Violation(int id, string what)
    {
        Violations++;
        if (!_o.CheckLog) throw new DataflowCheckException(what);
        if (_violators.Add(id)) ViolationsOf.Add(_nodes[id].ToString()!);
        if (_o.CheckPrint) Console.Error.WriteLine("dataflow check: " + what);
    }

    /// <summary>The first count of the lost dependencies, shown and joined by ", ".</summary>
    static string ShowFirst(List<object> lost, int count)
    {
        var shown = new List<string>();
        for (int i = 0; i < lost.Count && i < count; i++) shown.Add(Show(lost[i]));
        return string.Join(", ", shown);
    }

    static string Show(object d) => d switch
    {
        (string k, DepNode c, DepNode t) when k == "if" => "if " + c + " then " + t,
        (string k, Cell c, object m) when k == "in" => m + " in " + c,
        _ => d.ToString()!,
    };

    // (the nodes processed at least once: EngineOptions.FreshFirst)
    readonly HashSet<int> _done = new();
    void Changed(Cell c)
    {
        if (_readers.TryGetValue(c, out var rs))
            foreach (var r in rs) if (_queue.Add(r)) { Redone++; Cause(r, c); }
        // (the askers of Contains(x) for the member just added: AddTo calls this after each addition)
        if (_keyed.TryGetValue(c, out var byKey) && _setOrder.TryGetValue(c, out var order) && order.Count > 0 && byKey.Remove(order[^1], out var woken))
            foreach (var r in woken) if (_queue.Add(r)) { Redone++; Cause(r, c); }
        if (_askers.TryGetValue(c, out var a) && a.Count > 0)
        {
            var set = SetOf(c);
            foreach (var (r, asked) in a)
            {
                if (_queue.Contains(r)) continue;
                bool differs = false;
                foreach (var q in asked) if (!Equals(q.Question(set), q.Answer)) { differs = true; break; }
                if (differs) { _queue.Add(r); Redone++; Cause(r, c); }
                else Cutoffs++;
            }
        }
    }

    // ---- ME-P, the profile. IL2NATIVE_EVALUATIONS=file: after each run, how often each node was processed and which cell's change
    // queued it each time (the first change that put it in the queue; changes while it waits there are not counted), to the file.
    static readonly string? s_evaluations = Environment.GetEnvironmentVariable("IL2NATIVE_EVALUATIONS") is { Length: > 0 } ev ? ev : null;
    readonly List<int> _evals = [];
    readonly Dictionary<int, Dictionary<string, int>> _causes = new();

    void Cause(int r, Cell c)
    {
        if (s_evaluations == null) return;
        // (the cell's kind; an argument cell of the reading method itself apart from another method's; a named set by its name)
        string kind = c.Kind switch
        {
            'a' => _nodes[r] is MethodNode mn && ReferenceEquals(c.Key, mn.Method) ? "a own" : "a other",
            'x' => "x " + (c.Key as string ?? c.Key.GetType().Name),
            var k => k.ToString(),
        };
        if (!_causes.TryGetValue(r, out var d)) _causes[r] = d = new(StringComparer.Ordinal);
        d[kind] = d.GetValueOrDefault(kind) + 1;
    }

    void WriteEvaluations()
    {
        MethodSource? src = null;
        foreach (var s in _sources) if (s is MethodSource ms) src = ms;
        var sb = new System.Text.StringBuilder();
        var byKind = new SortedDictionary<string, SortedDictionary<int, int>>(StringComparer.Ordinal);
        var imports = new SortedDictionary<int, int>();
        var causes = new SortedDictionary<string, SortedDictionary<string, int>>(StringComparer.Ordinal);
        var total = new SortedDictionary<string, (int Nodes, long Evals)>(StringComparer.Ordinal);
        long importsAll = 0;
        for (int i = 0; i < _nodes.Count; i++)
        {
            string kind = _nodes[i].GetType().Name;
            int n = i < _evals.Count ? _evals[i] : 0;
            if (!byKind.TryGetValue(kind, out var h)) byKind[kind] = h = new();
            h[n] = h.GetValueOrDefault(n) + 1;
            var t = total.GetValueOrDefault(kind);
            total[kind] = (t.Nodes + 1, t.Evals + n);
            if (_nodes[i] is MethodNode mn && src != null) { int k = src.EvaluationsOf.GetValueOrDefault(mn.Method); imports[k] = imports.GetValueOrDefault(k) + 1; importsAll += k; }
            if (_causes.TryGetValue(i, out var cs))
            {
                if (!causes.TryGetValue(kind, out var ck)) causes[kind] = ck = new(StringComparer.Ordinal);
                foreach (var (c, k) in cs) ck[c] = ck.GetValueOrDefault(c) + k;
            }
        }
        sb.Append($"evaluations after run {_runs}: {_nodes.Count} nodes, {Processed} processed, {Redone} queued again, {Cutoffs} cut off, {Batches} batches\n");
        sb.Append("\nnodes and processings by node kind:\n");
        foreach (var (k, t) in total) sb.Append($"  {k,-20} {t.Nodes,7} nodes {t.Evals,8} processings  {(t.Nodes > 0 ? (double)t.Evals / t.Nodes : 0):F2} per node\n");
        sb.Append($"\nmethod nodes by evaluations made (a processing that found no receiver yet, or an intrinsic, evaluates nothing): {importsAll} evaluations{(src != null ? $", {src.Host.KeptBodies.RawImports} raw imports" : "")}\n");
        foreach (var (n, k) in imports) sb.Append($"  {n,4} evaluations: {k,7} methods\n");
        foreach (var (kind, h) in byKind)
        {
            sb.Append($"\n{kind} by processings:\n");
            foreach (var (n, k) in h) sb.Append($"  {n,4} times: {k,7} nodes\n");
        }
        foreach (var (kind, ck) in causes)
        {
            long all = 0;
            foreach (var (_, k) in ck) all += k;
            sb.Append($"\n{kind}: processed again {all} times, by the kind of the cell whose change queued it:\n");
            var sorted = new List<KeyValuePair<string, int>>(ck);
            sorted.Sort((a, b) => b.Value.CompareTo(a.Value));
            foreach (var (c, k) in sorted) sb.Append($"  {c,-28} {k,8}  {100.0 * k / all,5:F1}%\n");
        }
        var order = new List<int>();
        for (int i = 0; i < _evals.Count; i++) order.Add(i);
        order.Sort((a, b) => _evals[b] != _evals[a] ? _evals[b].CompareTo(_evals[a]) : a.CompareTo(b));
        string Why(int i)
        {
            if (!_causes.TryGetValue(i, out var cs)) return "";
            var l = new List<KeyValuePair<string, int>>(cs);
            l.Sort((a, b) => b.Value.CompareTo(a.Value));
            var parts = new List<string>();
            foreach (var (c, k) in l) parts.Add(c + ":" + k);
            return string.Join(" ", parts);
        }
        sb.Append("\nthe 30 method nodes processed most (processings, evaluations, causes, method):\n");
        int shown = 0;
        foreach (int i in order)
            if (_nodes[i] is MethodNode mn && shown++ < 30) sb.Append($"  {_evals[i],4} {(src != null ? src.EvaluationsOf.GetValueOrDefault(mn.Method) : 0),4}  [{Why(i)}]  {mn.Method}\n");
        sb.Append("\nthe 15 other nodes processed most (processings, causes, node):\n");
        shown = 0;
        foreach (int i in order)
            if (_nodes[i] is not MethodNode && shown++ < 15) sb.Append($"  {_evals[i],4}  [{Why(i)}]  {_nodes[i].GetType().Name} {_nodes[i]}\n");
        System.IO.File.WriteAllText(s_evaluations!, sb.ToString());
    }

    internal Val ValueOf(Cell c) => _values.TryGetValue(c, out var v) ? v : Val.Top;
    internal TypeSet TypesOf(Cell c) => _types.TryGetValue(c, out var v) ? v : TypeSet.Top;
    internal IReadOnlyCollection<object> SetOf(Cell c) => _setOrder.TryGetValue(c, out var l) ? l : Array.Empty<object>();
    internal bool Marked(DepNode n) => _ids.ContainsKey(n);
    internal IReadOnlyList<DepNode> MarkedNodes => _nodes;
    internal IReadOnlyList<(int From, DepNode Condition, DepNode Target, string Reason)> Conditionals => _conditionals;
    /// <summary>The nodes the roots reach through each node's last dependencies (a conditional one once its condition is live
    /// too): what the fixed point needs. A node marked earlier that no node depends on any more (an import that, under
    /// weaker facts, folded a call to its callee's constant return) is not in it; its contributions stay in the cells, which
    /// only makes the facts weaker, so the result is still sound.</summary>
    internal HashSet<int> Live()
    {
        var live = new HashSet<int>();
        var work = new Stack<int>();
        var waiting = new Dictionary<int, List<int>>();
        void Reach(int i) { if (i >= 0 && live.Add(i)) { work.Push(i); if (waiting.Remove(i, out var w)) foreach (var x in w) Reach(x); } }
        foreach (var (r, _) in _roots) Reach(IdOf(r));
        while (work.Count > 0)
        {
            int i = work.Pop();
            if (!_lastDeps.TryGetValue(i, out var deps)) continue;
            foreach (var (t, c, _) in deps)
            {
                int ti = IdOf(t);
                if (c == null) { Reach(ti); continue; }
                int ci = IdOf(c);
                if (ci >= 0 && live.Contains(ci)) Reach(ti);
                else if (ci >= 0) { if (!waiting.TryGetValue(ci, out var l)) waiting[ci] = l = []; l.Add(ti); }
            }
        }
        return live;
    }

    /// <summary>The live part of the graph: the roots' edges, then each live node's last dependencies in id order (a conditional one
    /// once its condition is live too), each with its reason.</summary>
    internal IEnumerable<(int From, int To, string Reason)> LiveEdges(HashSet<int> live)
    {
        foreach (var (r, why) in _roots) yield return (-1, IdOf(r), why);
        for (int i = 0; i < _nodes.Count; i++)
            if (live.Contains(i) && _lastDeps.TryGetValue(i, out var deps))
                foreach (var (t, c, why) in deps)
                    if (c == null || live.Contains(IdOf(c))) yield return (i, IdOf(t), why);
    }

    /// <summary>The graph as the fixed point leaves it: the roots' edges, then each node's last dependencies in id order (a
    /// conditional one once its condition is marked), each with its reason.</summary>
    internal IEnumerable<(int From, int To, string Reason)> LastEdges()
    {
        foreach (var (r, why) in _roots) yield return (-1, IdOf(r), why);
        for (int i = 0; i < _nodes.Count; i++)
            if (_lastDeps.TryGetValue(i, out var deps))
                foreach (var (t, c, why) in deps)
                    if (c == null) yield return (i, IdOf(t), why);
                    else if (IdOf(c) is int ci and >= 0) { yield return (i, IdOf(t), why); yield return (ci, IdOf(t), why + " (condition)"); }
    }

    internal int IdOf(DepNode n) => _ids.TryGetValue(n, out var id) ? id : -1;
    internal IReadOnlyList<FactRead> ReadsOf(DepNode n)
    {
        if (!_ids.TryGetValue(n, out var id) || !_readsOf.TryGetValue(id, out var r)) return Array.Empty<FactRead>();
        var reads = new FactRead[r.Length];
        for (int i = 0; i < r.Length; i++) reads[i] = new FactRead(r[i].Cell, Text(r[i]));
        return reads;
    }

    /// <summary>The first count members of a set, in its order.</summary>
    static List<object> FirstOf(IReadOnlyCollection<object> set, int count)
    {
        var l = new List<object>(Math.Min(count, set.Count));
        foreach (var m in set) { if (l.Count >= count) break; l.Add(m); }
        return l;
    }

    /// <summary>A read's answer as text (made only when asked: a set's members as they were then, the first Count of its
    /// insertion-ordered list, which only grows).</summary>
    string Text(Read r) => r.Kind switch
    {
        ReadKind.Value => ((Val)r.Answer!).ToString(),
        ReadKind.Types => ((TypeSet)r.Answer!).ToString(),
        ReadKind.Set => Coarse.SetText(FirstOf(SetOf(r.Cell), r.Count)),
        ReadKind.Marked => (bool)r.Answer! ? "1" : "0",
        _ => r.Answer?.ToString() ?? "-",
    };

    void MeetValue(Cell c, Val v)
    {
        var old = ValueOf(c);
        var m = Val.Meet(old, v);
        if (m.Equals(old)) return;
        if (m.State == Val.S.Range)
        {
            int d = _descents[c] = _descents.GetValueOrDefault(c) + 1;
            if (d > _o.RangeWidening) m = Val.Bottom;
            if (m.Equals(old)) return;
        }
        _values[c] = m;
        Changed(c);
    }

    void MeetTypes(Cell c, TypeSet t)
    {
        var old = TypesOf(c);
        var m = old.Meet(t);
        if (m.Equals(old)) return;
        _types[c] = m;
        Changed(c);
    }

    void AddTo(Cell c, object member)
    {
        if (!_sets.TryGetValue(c, out var s)) { _sets[c] = s = []; _setOrder[c] = s_noSetIndex ? [] : new MemberList(s); }
        if (!s.Add(member)) return;
        _setOrder[c].Add(member);
        Changed(c);
    }

    /// <summary>A set cell's members in the order they came, with the cell's own hash set for membership: Coarse.Contains
    /// answers from it rather than by a scan of the members (a constructed-types or implementations cell holds thousands,
    /// and a self-compile asks it hundreds of thousands of times). IL2NATIVE_NO_SET_INDEX=1: the scan.</summary>
    internal sealed class MemberList(HashSet<object> members) : List<object>
    {
        public bool Has(object x) => members.Contains(x);
    }
    static readonly bool s_noSetIndex = Environment.GetEnvironmentVariable("IL2NATIVE_NO_SET_INDEX") == "1";

    enum OpKind : byte { Static, Conditional, Contribute, ContributeTypes, Add, Replacement }

    readonly record struct Op(OpKind Kind, DepNode? Target = null, DepNode? Condition = null, string? Reason = null, Cell Cell = default, Val Value = default, TypeSet Types = default, object? Member = null);

    enum ReadKind : byte { Value, Types, Set, Marked, Ask }

    /// <summary>A read as the context logs it: a value read's answer in place (Val), not boxed; a mark's as one of two boxes. No allocation per
    /// read but the list's own growth (the list is pooled).</summary>
    readonly record struct Read(Cell Cell, ReadKind Kind, object? Boxed, int Count = 0, Func<IReadOnlyCollection<object>, object?>? Question = null, AskHint? Hint = null, Val Value = default)
    {
        /// <summary>The answer as an object (cold paths: the check, the reads' text).</summary>
        public object? Answer => Kind == ReadKind.Value ? Value : Boxed;
    }
    static readonly object s_yes = true, s_no = false;

    /// <summary>One node's processing: the view it reads through (each read answered from the cells as they stand and
    /// logged) and the sink it adds through (each call recorded, applied after the batch).</summary>
    /// <summary>The processings' read and op lists, used again from batch to batch (as Roslyn pools its builders): a new pair
    /// per processing, grown by doubling, was a gigabyte of garbage on a large program (f449).</summary>
    readonly System.Collections.Concurrent.ConcurrentBag<(List<Read>, List<Op>)> _ctxLists = [];
    /// <summary>IL2NATIVE_NO_CTX_POOL=1: new lists for each processing.</summary>
    static readonly bool s_noCtxPool = Environment.GetEnvironmentVariable("IL2NATIVE_NO_CTX_POOL") == "1";

    sealed class Ctx : IFactView, IDepSink, IMergeSink
    {
        readonly Engine e;
        readonly int id;
        public readonly List<Read> Reads;
        public readonly List<Op> Ops;
        public int Id => id;

        public Ctx(Engine e, int id, System.Collections.Concurrent.ConcurrentBag<(List<Read>, List<Op>)> pool)
        {
            this.e = e; this.id = id;
            if (!s_noCtxPool && pool.TryTake(out var l)) (Reads, Ops) = l;
            else { Reads = []; Ops = []; }
        }

        /// <summary>The lists cleared and given back (one grown far past the usual is let go).</summary>
        public void Recycle(System.Collections.Concurrent.ConcurrentBag<(List<Read>, List<Op>)> pool)
        {
            if (Reads.Capacity > 4096 || Ops.Capacity > 4096) return;
            Reads.Clear(); Ops.Clear();
            pool.Add((Reads, Ops));
        }

        public Val Value(Cell c) { var v = e.ValueOf(c); Reads.Add(new(c, ReadKind.Value, null, Value: v)); return v; }
        public TypeSet Types(Cell c) { var t = e.TypesOf(c); Reads.Add(new(c, ReadKind.Types, t)); return t; }
        public IReadOnlyCollection<object> Set(Cell c) { var s = e.SetOf(c); Reads.Add(new(c, ReadKind.Set, null, s.Count)); return s; }
        public bool IsMarked(DepNode n) { bool m = e.Marked(n); Reads.Add(new(new Cell('m', n), ReadKind.Marked, m ? s_yes : s_no)); return m; }

        /// <summary>IMergeSink: run at the merge, after this node's sink calls, in node order.</summary>
        public List<Action>? AtMerge;
        public void Merge(Action a) => (AtMerge ??= []).Add(a);
        public T Ask<T>(Cell c, Func<IReadOnlyCollection<object>, T> question)
        {
            var a = question(e.SetOf(c));
            Reads.Add(new(c, ReadKind.Ask, a, 0, s => question(s)));
            return a;
        }
        public T Ask<T>(Cell c, Func<IReadOnlyCollection<object>, T> question, AskHint hint)
        {
            var a = question(e.SetOf(c));
            Reads.Add(new(c, ReadKind.Ask, a, 0, s => question(s), s_noAskHints ? null : hint));
            return a;
        }

        public void Static(DepNode target, string reason) => Ops.Add(new(OpKind.Static, Target: target, Reason: reason));
        public void Replacement(DepNode target, string reason) => Ops.Add(new(OpKind.Replacement, Target: target, Reason: reason));
        public void Conditional(DepNode condition, DepNode target, string reason) => Ops.Add(new(OpKind.Conditional, Target: target, Condition: condition, Reason: reason));
        public void Contribute(Cell c, Val v) => Ops.Add(new(OpKind.Contribute, Cell: c, Value: v));
        public void ContributeTypes(Cell c, TypeSet t) => Ops.Add(new(OpKind.ContributeTypes, Cell: c, Types: t));
        public void Add(Cell c, object member) => Ops.Add(new(OpKind.Add, Cell: c, Member: member));
    }
}
