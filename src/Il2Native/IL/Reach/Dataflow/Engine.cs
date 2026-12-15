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
// given to the merge through IMergeSink). ME-R4.4: with workers, the cells' tables are in shards by the cell's hash, and the merge runs
// per shard on the pool: each shard registers the batch's reads of its cells and replays the contributions and additions to them,
// nodes in id order, so each cell sees the same sequence as on one thread. The marks are replayed after, on the engine's thread in id
// order (node ids interned as one thread interns them), and what the shards woke goes into the queue then: the queue is a set
// taken in id order, so what is woken, and in what order, is the same.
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
    /// <summary>(tests) Each batch's nodes run their sources in reverse order: what an executor's order may be. The result
    /// must not change (the sink calls are replayed in id order whatever the order they were made in).</summary>
    public bool ReverseOrder;
    /// <summary>Each node's reads of its last processing are kept, in order (Result.Reads, IL2NATIVE_DATAFLOW_READS); the check keeps them
    /// whatever this says. Off (the compile's engine, Lower/Dependencies.cs): no read outlives the batch's merge, and a processing's
    /// read that repeats one it made before (the same cell, question and answer: Ctx.AddRead) is not logged again, since its
    /// registration would add nothing (ME-R4.8).</summary>
    public bool KeepReads = true;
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
    /// <summary>The nodes' reads are kept past the merge (EngineOptions.KeepReads, or the check, which reads them).</summary>
    readonly bool _keepReads;

    // the graph: interned nodes with ids in first-mark order, the edges with their reasons
    readonly Dictionary<DepNode, int> _ids = new();
    readonly List<DepNode> _nodes = [];
    readonly Dictionary<DepNode, List<(DepNode Target, int From, string Reason)>> _pending = new();

    // the facts: cells, who read each (plainly, or by a coarse question with the answer it got); each table in shards by the cell
    // (Shard: one with one worker), a cell's entries all in its shard
    readonly int _shards, _shift;
    readonly Dictionary<Cell, Val>[] _values;
    readonly Dictionary<Cell, TypeSet>[] _types;
    readonly Dictionary<Cell, HashSet<object>>[] _sets;
    readonly Dictionary<Cell, List<object>>[] _setOrder;
    readonly Dictionary<Cell, int>[] _descents;
    readonly Dictionary<Cell, HashSet<int>>[] _readers;
    readonly Dictionary<Cell, Dictionary<int, List<Asked>>>[] _askers;
    /// <summary>The askers of Contains(key) answered no, by cell and key (AskHint), and each asker's (cell, key)s (per shard).</summary>
    readonly Dictionary<Cell, Dictionary<object, List<int>>>[] _keyed;
    readonly Dictionary<int, List<(Cell, object)>>[] _keyedOf;
    internal static readonly bool s_noAskHints = Environment.GetEnvironmentVariable("IL2NATIVE_NO_ASK_HINTS") == "1";
    // (each node's distinct read cells, with each one's shard when there are shards)
    readonly Dictionary<int, (List<Cell> Cells, byte[]? Shards)> _readCells = new();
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
    bool _parallel;
    /// <summary>The workers of a run: Work.Workers (the cores, at most 16; IL2NATIVE_PROCESSORS=n, the workers gate's switch, that many).</summary>
    static int WorkerCount => Il2Native.IL.Ir.Work.Workers;
    /// <summary>A batch smaller than this is processed on the engine's thread (waking the workers costs more).</summary>
    const int s_parallelFrom = 32;
    // (the merge's scratch, cleared and not made again: a node's read cells, deduplicated)
    // (a worker's scratch set for a processing's distinct cells, Buffered)
    [ThreadStatic] static HashSet<Cell>? t_seen;

    sealed record Asked(Func<IReadOnlyCollection<object>, object?> Question, object? Answer);

    public Engine(IReadOnlyList<IDependencySource> sources, EngineOptions? options = null)
    {
        _sources = sources;
        _o = options ?? new EngineOptions();
        if (_o.Check) { _depsOf = new(); _contribOf = new(); }
        _keepReads = _o.KeepReads || _o.Check;
        // (shards only with workers: the merge's shards run on them; one thread keeps one table)
        _shards = WorkerCount > 1 ? 32 : 1;
        _shift = _shards == 1 ? 32 : 32 - System.Numerics.BitOperations.Log2((uint)_shards);
        _values = Shards<Cell, Val>(); _types = Shards<Cell, TypeSet>(); _sets = Shards<Cell, HashSet<object>>(); _setOrder = Shards<Cell, List<object>>();
        _descents = Shards<Cell, int>(); _readers = Shards<Cell, HashSet<int>>(); _askers = Shards<Cell, Dictionary<int, List<Asked>>>();
        _keyed = Shards<Cell, Dictionary<object, List<int>>>(); _keyedOf = Shards<int, List<(Cell, object)>>();
    }

    Dictionary<K, V>[] Shards<K, V>() where K : notnull
    {
        var a = new Dictionary<K, V>[_shards];
        for (int i = 0; i < a.Length; i++) a[i] = new();
        return a;
    }

    /// <summary>The shard of a cell's entries (0 with one shard).</summary>
    int Shard(Cell c) => _shards == 1 ? 0 : (int)(((uint)c.GetHashCode() * 0x9E3779B9u) >> _shift);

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
            var mc = new Cell('m', n);
            Changed(mc, Shard(mc), null);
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
        // (the workers of this run, ME-B.4: the compile's pool (Work.Each, ME-C.1); none for one)
        _parallel = WorkerCount > 1;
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
        finally
        {
            _parallel = false; Val.EngineThread = wasEngine; PL.End(PL.T.EngineRun, t0);
            // (the threads' logs let go between runs: no processing is open, and a resume starts new ones)
            _logs.Dispose(); _logs = NewLogs();
        }
        sw.Stop();
        Ticks += sw.ElapsedTicks;
        if (s_evaluations != null) WriteEvaluations();
        if (_o.Trace) Console.Error.WriteLine($"dataflow: run {_runs}: {_nodes.Count - before} nodes marked, {_nodes.Count} in all; {Batches} batches, {Processed} processed, {Redone} redone, {Cutoffs} cut off; {sw.ElapsedMilliseconds} ms");
        return new Result(this);
    }

    void RunBatch()
    {
        double pt0 = Il2Native.IL.Probe.On ? Il2Native.IL.Probe.Now : 0, pt1 = 0;
        try { RunBatch(ref pt1); }
        finally { if (Il2Native.IL.Probe.On) Il2Native.IL.Probe.Rec($"B	{pt0:F2}	{pt1:F2}	{Il2Native.IL.Probe.Now:F2}	{_lastBatchCount}	{_lastBatchMethods}	{_queue.Count}"); }
    }
    int _lastBatchCount, _lastBatchMethods;

    void RunBatch(ref double pt1)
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
            // (on the pool, the processings the last batch they were in found largest start first: a batch waits for its longest item,
            // and one taken last made the others wait for it alone. Which worker runs a processing, and when, changes no context)
            int[]? order = _parallel && !_o.ReverseOrder ? LargestFirst(ids) : null;
            void One(int j) { int k = _o.ReverseOrder ? count - 1 - j : order != null ? order[j] : j; ctxs[k] = Buffered(ids[k]); }
            if (!_parallel || count < s_parallelFrom && order == null) for (int j = 0; j < count; j++) One(j);
            else
            {
                // (a failure is the first node's in batch order that failed, whatever order they ran in)
                var failed = order != null ? new Exception?[count] : null;
                // (ranges are on in a processing, as on the engine's thread: Val.EngineThread, set on the pool's worker for the item)
                Il2Native.IL.Ir.Work.Each(count, j =>
                {
                    bool was = Val.EngineThread; Val.EngineThread = true;
                    try { One(j); }
                    catch (Exception x) when (failed != null) { failed[order![j]] = x; }
                    finally { Val.EngineThread = was; }
                }, per: 1);
                if (failed != null) foreach (var x in failed) if (x != null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(x).Throw();
            }
        }
        finally { _o.BatchPhase?.Invoke(false); }
        for (int k = 0; k < ids.Length; k++) if (ctxs[k] != null) SetCost(ids[k], ctxs[k].Ticks);
        pt1 = Il2Native.IL.Probe.On ? Il2Native.IL.Probe.Now : 0; _lastBatchCount = ids.Length; _lastBatchMethods = methods;
        for (int k = 0; k < ids.Length; k++) if (ctxs[k] == null) throw new InvalidOperationException($"dataflow: the executor did not run {_nodes[ids[k]]}");
        if (_shards > 1 && _depsOf == null && s_evaluations == null) MergeSharded(ids, ctxs);
        else
        {
            // (then, serially and in id order: every node's reads registered, then every node's sink calls replayed)
            long t0 = PL.Start();
            for (int k = 0; k < ids.Length; k++) Register(ids[k], ctxs[k]);
            PL.End(PL.T.EngineRegister, t0);
            t0 = PL.Start();
            for (int k = 0; k < ids.Length; k++) Replay(ids[k], ctxs[k]);
            PL.End(PL.T.EngineReplay, t0);
        }
        _importsDone += methods;
        if (_o.Trace && Batches % EngineOptions.TraceEvery == 0) Console.Error.WriteLine($"dataflow: batch {Batches} at {Il2Native.IL.Lower.PhaseLog.Stamp} s: {ids.Length} nodes ({methods} imports, {_importsDone} in all), {_nodes.Count} marked, {_queue.Count} queued");
    }

    /// <summary>Each node's time at its last processing, in stopwatch ticks (0: not processed yet). Read only to choose which processing a
    /// worker takes first and whether a small batch goes to the pool: neither changes a context or the merge, so the result does not
    /// depend on these times.</summary>
    readonly List<long> _cost = [];
    void SetCost(int id, long ticks) { while (_cost.Count <= id) _cost.Add(0); _cost[id] = ticks; }
    long CostOf(int id) => id < _cost.Count ? _cost[id] : 0;
    /// <summary>A processing that took this long at its last (2 ms) is worth a worker of its own: a batch with two is run on the pool however
    /// few its nodes (the late batches of f449's first round are a few nodes each, two or three of them the large Type flows).</summary>
    static readonly long s_large = Stopwatch.Frequency / 500;

    /// <summary>The batch's positions, the longest at their last processing first (ties and the never processed in batch order); null when
    /// the batch is small and has fewer than two long processings (it runs on this thread).</summary>
    int[]? LargestFirst(int[] ids)
    {
        int count = ids.Length, large = 0;
        var size = new long[count];
        for (int k = 0; k < count; k++) { size[k] = CostOf(ids[k]); if (size[k] >= s_large) large++; }
        if (count < s_parallelFrom && large < 2) return null;
        var order = new int[count];
        for (int k = 0; k < count; k++) order[k] = k;
        Array.Sort(order, (a, b) => size[a] != size[b] ? size[b].CompareTo(size[a]) : a.CompareTo(b));
        return order;
    }

    /// <summary>Every source that handles the node, in source order, run against the cells as they stand with one context
    /// (one processing per node; its reads and sink calls recorded).</summary>
    Ctx Buffered(int id)
    {
        var n = _nodes[id];
        long started = Stopwatch.GetTimestamp();
        long _pt = started;
        var ctx = new Ctx(this, id);
        Interlocked.Increment(ref Processed);
        long t0 = PL.Start();
        foreach (var s in _sources)
            if (s.Handles(n)) s.Dependencies(n, ctx, ctx);
        // (what the merge keeps of the reads, made here on the processing's worker: the reads as an array and their distinct cells in
        // read order; each a function of the context alone)
        ctx.Finish();
        var seen = t_seen ??= new HashSet<Cell>();
        seen.Clear();
        var cells = new List<Cell>(ctx.ReadCount);
        if (_shards == 1) foreach (ref readonly var r in ctx.Reads) { if (seen.Add(r.Cell)) cells.Add(r.Cell); }
        else { Bucket(ctx, seen, cells); PrepareMarks(ctx); }
        ctx.Cells = cells;
        PL.End(n is MethodNode ? PL.T.EngineMethod : PL.T.EngineOther, t0);
        ctx.Ticks = Stopwatch.GetTimestamp() - started;
        if (Il2Native.IL.Probe.On) { double ms = Il2Native.IL.Probe.Ms(System.Diagnostics.Stopwatch.GetTimestamp() - _pt); if (ms > 2) Il2Native.IL.Probe.Rec($"N	{ms:F2}	{id}	{Batches}	{ctx.ReadCount}	{n}"); }
        return ctx;
    }

    void Register(int id, Ctx ctx)
    {
        _readCells.TryGetValue(id, out var old);
        for (int s = 0; s < _shards; s++) RegisterShard(s, id, ctx, old);
        RegisterNode(id, ctx);
    }

    /// <summary>A node's reads registered in one shard: the reads of its processing before in that shard go (a node is processed again
    /// for what it reads now), then its reads now of the shard's cells, in read order.</summary>
    void RegisterShard(int s, int id, Ctx ctx, (List<Cell> Cells, byte[]? Shards) old)
    {
        var readers = _readers[s]; var askers = _askers[s]; var keyed = _keyed[s]; var keyedOf = _keyedOf[s];
        if (old.Cells != null)
            for (int j = 0; j < old.Cells.Count; j++)
            {
                if (old.Shards != null && old.Shards[j] != s) continue;
                var c = old.Cells[j];
                if (readers.TryGetValue(c, out var rs)) rs.Remove(id);
                if (askers.TryGetValue(c, out var a)) a.Remove(id);
            }
        if (keyedOf.Remove(id, out var keyedOld))
            foreach (var (c, key) in keyedOld)
                if (keyed.TryGetValue(c, out var byKey) && byKey.TryGetValue(key, out var ids)) ids.Remove(id);
        var all = ctx.Reads;
        int from = 0, to = all.Length;
        if (ctx.ReadStart != null) { from = ctx.ReadStart[s]; to = ctx.ReadStart[s + 1]; }
        for (int x = from; x < to; x++)
        {
            ref readonly var r = ref all[ctx.ReadStart != null ? ctx.ReadIdx![x] : x];
            if (r.Question == null)
            {
                if (!readers.TryGetValue(r.Cell, out var rs)) readers[r.Cell] = rs = [];
                rs.Add(id);
            }
            else if (r.Hint is { } h && (h.Final?.Invoke(r.Answer) == true || h.Key != null && r.Answer is Coarse.YesNo { Value: true }))
            {
                // (an answer the set's growth cannot change: nothing to ask again)
            }
            else if (r.Hint is { Key: { } key })
            {
                // (no to Contains(key): only the addition of key can change it)
                if (!keyed.TryGetValue(r.Cell, out var byKey)) keyed[r.Cell] = byKey = new();
                if (!byKey.TryGetValue(key, out var ids)) byKey[key] = ids = [];
                ids.Add(id);
                if (!keyedOf.TryGetValue(id, out var ko)) keyedOf[id] = ko = [];
                ko.Add((r.Cell, key));
            }
            else
            {
                if (!askers.TryGetValue(r.Cell, out var a)) askers[r.Cell] = a = new();
                if (!a.TryGetValue(id, out var l)) a[id] = l = [];
                l.Add(new Asked(r.Question!, r.Answer));
            }
        }
    }

    /// <summary>A node's own entries after its reads are registered: its read cells and reads.</summary>
    void RegisterNode(int id, Ctx ctx)
    {
        _readCells[id] = (ctx.Cells!, ctx.CellShards);
        if (!_keepReads) return;
        if (_depsOf != null && _readsOf.TryGetValue(id, out var before)) _prevReadsOf[id] = before;
        _readsOf[id] = ctx.ReadArray();
    }

    /// <summary>A processing's reads and contributions put in shard order (each shard's in their order), and its distinct cells with
    /// their shards: made on the processing's worker, a function of the context alone.</summary>
    void Bucket(Ctx ctx, HashSet<Cell> seen, List<Cell> cells)
    {
        var reads = ctx.Reads;
        var start = new int[_shards + 1];
        var sh = t_shard is { } b && b.Length >= reads.Length ? b : t_shard = new byte[Math.Max(reads.Length, 256)];
        var cellShards = new List<byte>(reads.Length);
        for (int i = 0; i < reads.Length; i++)
        {
            int s = Shard(reads[i].Cell);
            sh[i] = (byte)s; start[s + 1]++;
            if (seen.Add(reads[i].Cell)) { cells.Add(reads[i].Cell); cellShards.Add((byte)s); }
        }
        for (int s = 0; s < _shards; s++) start[s + 1] += start[s];
        var idx = new int[reads.Length];
        var pos = t_pos is { } tp && tp.Length >= _shards ? tp : t_pos = new int[_shards];
        Array.Copy(start, pos, _shards);
        for (int i = 0; i < reads.Length; i++) idx[pos[sh[i]]++] = i;
        ctx.ReadStart = start; ctx.ReadIdx = idx; ctx.CellShards = cellShards.ToArray();
        // (the contributions and additions; the marks are replayed on the engine's thread)
        var ops = ctx.Ops;
        int n = 0;
        foreach (var op in ops) if (op.Kind is OpKind.Contribute or OpKind.ContributeTypes or OpKind.Add) n++;
        var ostart = new int[_shards + 1];
        if (n == 0) { ctx.OpStart = ostart; ctx.OpIdx = []; return; }
        var osh = t_opShard is { } ob && ob.Length >= ops.Length ? ob : t_opShard = new byte[Math.Max(ops.Length, 256)];
        for (int i = 0; i < ops.Length; i++)
            if (ops[i].Kind is OpKind.Contribute or OpKind.ContributeTypes or OpKind.Add) { int s = Shard(ops[i].Cell); osh[i] = (byte)s; ostart[s + 1]++; }
        for (int s = 0; s < _shards; s++) ostart[s + 1] += ostart[s];
        var oidx = new int[n];
        Array.Copy(ostart, pos, _shards);
        for (int i = 0; i < ops.Length; i++)
            if (ops[i].Kind is OpKind.Contribute or OpKind.ContributeTypes or OpKind.Add) oidx[pos[osh[i]]++] = i;
        ctx.OpStart = ostart; ctx.OpIdx = oidx;
    }

    /// <summary>A processing's dependencies as the node's last (its list for _lastDeps), and the ones the replay must mark: a target
    /// marked before the batch is marked still (marks only grow), so marking it again, or waiting on its condition, does nothing. Made
    /// on the processing's worker, where the graph is not written.</summary>
    void PrepareMarks(Ctx ctx)
    {
        var ops = ctx.Ops;
        // (sized once: the dependencies are the static, replacement and conditional calls)
        int nd = 0;
        for (int i = 0; i < ops.Length; i++) if (ops[i].Kind is OpKind.Static or OpKind.Replacement or OpKind.Conditional) nd++;
        var last = new List<(DepNode Target, DepNode? Condition, string Reason)>(nd);
        List<int>? marks = null;
        for (int i = 0; i < ops.Length; i++)
        {
            ref readonly var op = ref ops[i];
            if (op.Kind is OpKind.Static or OpKind.Replacement) last.Add((op.Target!, null, op.Reason!));
            else if (op.Kind == OpKind.Conditional) last.Add((op.Target!, op.Condition!, op.Reason!));
            else continue;
            if (!_ids.ContainsKey(op.Target!)) (marks ??= []).Add(i);
        }
        ctx.LastDeps = last;
        ctx.Marks = marks;
    }
    [ThreadStatic] static byte[]? t_shard, t_opShard;
    [ThreadStatic] static int[]? t_pos;

    /// <summary>What a shard's replay woke: put in the queue after the shards are done (the queue is a set: the same nodes, in id
    /// order, as waking them one at a time).</summary>
    sealed class Woken { public readonly HashSet<int> Set = []; public readonly List<int> List = []; }

    /// <summary>The merge with shards: on the pool, each shard registers every node's reads of its cells, then replays every node's
    /// contributions and additions to its cells, nodes in id order; then, on this thread, every node's marks in id order (node ids
    /// interned in the order one thread gives them), the memos (IMergeSink) and what the shards woke.</summary>
    void MergeSharded(int[] ids, Ctx[] ctxs)
    {
        long t0 = PL.Start();
        var olds = new (List<Cell> Cells, byte[]? Shards)[ids.Length];
        for (int k = 0; k < ids.Length; k++) _readCells.TryGetValue(ids[k], out olds[k]);
        var woken = new Woken[_shards];
        void One(int s)
        {
            var w = woken[s] = new Woken();
            for (int k = 0; k < ids.Length; k++) RegisterShard(s, ids[k], ctxs[k], olds[k]);
            for (int k = 0; k < ids.Length; k++)
            {
                var ctx = ctxs[k];
                var ops = ctx.Ops;
                for (int x = ctx.OpStart![s], end = ctx.OpStart[s + 1]; x < end; x++)
                {
                    var op = ops[ctx.OpIdx![x]];
                    switch (op.Kind)
                    {
                        case OpKind.Contribute: MeetValue(op.Cell, ctx.ValAt(op.ValueIndex), s, w); break;
                        case OpKind.ContributeTypes: MeetTypes(op.Cell, op.Types, s, w); break;
                        case OpKind.Add: AddTo(op.Cell, op.Member!, s, w); break;
                    }
                }
            }
        }
        // (ranges are on in the meets, as on the engine's thread: Val.EngineThread, set on the pool's worker for the shard)
        if (!_parallel || ids.Length < s_parallelFrom) for (int s = 0; s < _shards; s++) One(s);
        else Il2Native.IL.Ir.Work.Each(_shards, s => { bool was = Val.EngineThread; Val.EngineThread = true; try { One(s); } finally { Val.EngineThread = was; } }, per: 1);
        for (int k = 0; k < ids.Length; k++) RegisterNode(ids[k], ctxs[k]);
        PL.End(PL.T.EngineRegister, t0);
        t0 = PL.Start();
        for (int k = 0; k < ids.Length; k++)
        {
            int id = ids[k];
            var ctx = ctxs[k];
            _lastDeps[id] = ctx.LastDeps!;
            if (ctx.Marks is { } marks)
                foreach (int i in marks)
                {
                    var op = ctx.Ops[i];
                    if (op.Kind is OpKind.Static or OpKind.Replacement) Mark(op.Target!, id, op.Reason!);
                    else if (_ids.ContainsKey(op.Condition!)) Mark(op.Target!, id, op.Reason!);
                    else
                    {
                        if (!_pending.TryGetValue(op.Condition!, out var l)) _pending[op.Condition!] = l = [];
                        l.Add((op.Target!, id, op.Reason!));
                    }
                }
            if (ctx.AtMerge is { } am) { foreach (var a in am) a(); am.Clear(); }
        }
        foreach (var w in woken) foreach (int r in w.List) if (_queue.Add(r)) Redone++;
        PL.End(PL.T.EngineReplay, t0);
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
                case OpKind.Static or OpKind.Replacement or OpKind.Conditional:
                    ReplayMark(id, op, last, deps, deps != null && op.Kind == OpKind.Replacement ? replaced ??= [] : null);
                    break;
                case OpKind.Contribute:
                    var cv = ctx.ValAt(op.ValueIndex);
                    if (contribs != null) contribs[op.Cell] = contribs.TryGetValue(op.Cell, out var p) ? Val.Meet((Val)p, cv) : cv;
                    MeetValue(op.Cell, cv, Shard(op.Cell), null);
                    break;
                case OpKind.ContributeTypes:
                    if (contribs != null) contribs[op.Cell] = contribs.TryGetValue(op.Cell, out var pt) ? ((TypeSet)pt).Meet(op.Types) : op.Types;
                    MeetTypes(op.Cell, op.Types, Shard(op.Cell), null);
                    break;
                case OpKind.Add:
                    deps?.Add(("in", op.Cell, op.Member!));
                    AddTo(op.Cell, op.Member!, Shard(op.Cell), null);
                    break;
            }
        // (what a processing keeps for later processings outside the cells (IMergeSink: a memo whose first writer wins), applied here, in node order)
        if (ctx.AtMerge is { } am) { foreach (var a in am) a(); am.Clear(); }
        if (deps != null) CheckMonotone(id, deps, contribs!, replaced);
    }

    /// <summary>A static, replacement or conditional dependency replayed: the target marked (or waiting on its condition).</summary>
    void ReplayMark(int id, in Op op, List<(DepNode Target, DepNode? Condition, string Reason)> last, HashSet<object>? deps, HashSet<DepNode>? replaced)
    {
        if (op.Kind is OpKind.Static or OpKind.Replacement)
        {
            deps?.Add(op.Target!);
            replaced?.Add(op.Target!);
            last.Add((op.Target!, null, op.Reason!));
            Mark(op.Target!, id, op.Reason!);
            return;
        }
        deps?.Add(("if", op.Condition!, op.Target!));
        last.Add((op.Target!, op.Condition!, op.Reason!));
        if (_ids.ContainsKey(op.Condition!)) Mark(op.Target!, id, op.Reason!);
        else
        {
            if (!_pending.TryGetValue(op.Condition!, out var l)) _pending[op.Condition!] = l = [];
            l.Add((op.Target!, id, op.Reason!));
        }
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
    /// <summary>A cell changed: its readers queued, and the askers whose answer it changed. With w (a shard's replay, on the pool) they
    /// are noted in w and queued after the shards; the queue is read, not written, then.</summary>
    void Changed(Cell c, int s, Woken? w)
    {
        if (_readers[s].TryGetValue(c, out var rs))
            foreach (var r in rs) Wake(r, c, w);
        // (the askers of Contains(x) for the member just added: AddTo calls this after each addition)
        if (_keyed[s].TryGetValue(c, out var byKey) && _setOrder[s].TryGetValue(c, out var order) && order.Count > 0 && byKey.Remove(order[^1], out var woken))
            foreach (var r in woken) Wake(r, c, w);
        if (_askers[s].TryGetValue(c, out var a) && a.Count > 0)
        {
            var set = SetOf(c);
            foreach (var (r, asked) in a)
            {
                if (_queue.Contains(r) || w != null && w.Set.Contains(r)) continue;
                bool differs = false;
                foreach (var q in asked) if (!Equals(q.Question(set), q.Answer)) { differs = true; break; }
                if (differs) Wake(r, c, w);
                else if (w == null) Cutoffs++;
                else Interlocked.Increment(ref Cutoffs);
            }
        }
    }

    void Wake(int r, Cell c, Woken? w)
    {
        if (w == null) { if (_queue.Add(r)) { Redone++; Cause(r, c); } }
        else if (!_queue.Contains(r) && w.Set.Add(r)) w.List.Add(r);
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

    internal Val ValueOf(Cell c) => _values[Shard(c)].TryGetValue(c, out var v) ? v : Val.Top;
    internal TypeSet TypesOf(Cell c) => _types[Shard(c)].TryGetValue(c, out var v) ? v : TypeSet.Top;
    internal IReadOnlyCollection<object> SetOf(Cell c) => _setOrder[Shard(c)].TryGetValue(c, out var l) ? l : Array.Empty<object>();
    internal bool Marked(DepNode n) => _ids.ContainsKey(n);
    internal IReadOnlyList<DepNode> MarkedNodes => _nodes;
    /// <summary>The nodes the roots reach through each node's last dependencies (a conditional one once its condition is live
    /// too): what the fixed point needs. A node marked earlier that no node depends on any more (an import that, under
    /// weaker facts, folded a call to its callee's constant return) is not in it; its contributions stay in the cells, which
    /// only makes the facts weaker, so the result is still sound.</summary>
    internal HashSet<int> Live(HashSet<int>? withdrawn = null)
    {
        // (the least set holding the roots and closed under the edges, a conditional one once its condition is in it: one set whatever the
        // order the edges are followed in. So it is grown a frontier at a time, each frontier's nodes on every core (the graph is only read
        // here: the steps run at the fixed point), a node claimed by one atomic change; a conditional edge whose condition is not in yet is
        // kept, and those kept are looked at again whenever the frontiers run out, until none adds a node)
        int count = _nodes.Count;
        var mark = new int[count];
        bool Claim(int i) => i >= 0 && i < count && (withdrawn == null || !withdrawn.Contains(i)) && Interlocked.CompareExchange(ref mark[i], 1, 0) == 0;
        var frontier = new List<int>();
        foreach (var (r, _) in _roots) { int ri = IdOf(r); if (Claim(ri)) frontier.Add(ri); }
        var pending = new List<(int C, int T)>();
        while (frontier.Count > 0)
        {
            int parts = Math.Max(1, Math.Min(frontier.Count / 64, 4 * Il2Native.IL.Ir.Work.Workers));
            var next = new List<int>[parts];
            var held = new List<(int C, int T)>[parts];
            var cur = frontier;
            Il2Native.IL.Ir.Work.Each(parts, p =>
            {
                var nx = next[p] = [];
                var hd = held[p] = [];
                for (int k = p; k < cur.Count; k += parts)
                {
                    if (!_lastDeps.TryGetValue(cur[k], out var deps)) continue;
                    foreach (var (t, c, _) in deps)
                    {
                        int ti = IdOf(t);
                        if (c == null) { if (Claim(ti)) nx.Add(ti); continue; }
                        int ci = IdOf(c);
                        if (ci < 0) continue;
                        if (Volatile.Read(ref mark[ci]) == 1) { if (Claim(ti)) nx.Add(ti); }
                        else hd.Add((ci, ti));
                    }
                }
            }, per: 1);
            frontier = [];
            for (int p = 0; p < parts; p++) { frontier.AddRange(next[p]); pending.AddRange(held[p]); }
            if (frontier.Count == 0 && pending.Count > 0)
            {
                // (the conditional edges kept: those whose condition came in since fire now, the others wait on)
                var still = new List<(int C, int T)>();
                foreach (var (ci, ti) in pending)
                    if (mark[ci] == 1) { if (Claim(ti)) frontier.Add(ti); }
                    else if (mark[ti] == 0) still.Add((ci, ti));
                pending = still;
            }
        }
        var live = new HashSet<int>();
        for (int i = 0; i < count; i++) if (mark[i] == 1) live.Add(i);
        return live;
    }

    /// <summary>The live part of the graph: the roots' edges, then each live node's last dependencies in id order (a conditional one
    /// once its condition is live too), each with its reason.</summary>
    internal IEnumerable<(int From, int To, string Reason)> LiveRootEdges(HashSet<int> live)
    {
        foreach (var (r, why) in _roots) if (live.Contains(IdOf(r))) yield return (-1, IdOf(r), why);
    }

    /// <summary>Node i's part of LiveEdges (nothing when it is not live): reads only, so any number of threads may ask.</summary>
    internal void LiveEdgesFrom(HashSet<int> live, int i, Action<int, string> visit)
    {
        if (live.Contains(i) && _lastDeps.TryGetValue(i, out var deps))
            foreach (var (t, c, why) in deps)
                if ((c == null || live.Contains(IdOf(c))) && live.Contains(IdOf(t))) visit(IdOf(t), why);
    }

    internal IEnumerable<(int From, int To, string Reason)> LiveEdges(HashSet<int> live)
    {
        foreach (var (r, why) in _roots) if (live.Contains(IdOf(r))) yield return (-1, IdOf(r), why);
        for (int i = 0; i < _nodes.Count; i++)
            if (live.Contains(i) && _lastDeps.TryGetValue(i, out var deps))
                foreach (var (t, c, why) in deps)
                    if ((c == null || live.Contains(IdOf(c))) && live.Contains(IdOf(t))) yield return (i, IdOf(t), why);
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

    void MeetValue(Cell c, Val v, int sh, Woken? w)
    {
        var values = _values[sh];
        var old = values.TryGetValue(c, out var o) ? o : Val.Top;
        var m = Val.Meet(old, v);
        if (m.Equals(old)) return;
        if (m.State == Val.S.Range)
        {
            var descents = _descents[sh];
            int d = descents[c] = descents.GetValueOrDefault(c) + 1;
            if (d > _o.RangeWidening) m = Val.Bottom;
            if (m.Equals(old)) return;
        }
        values[c] = m;
        Changed(c, sh, w);
    }

    void MeetTypes(Cell c, TypeSet t, int sh, Woken? w)
    {
        var types = _types[sh];
        var old = types.TryGetValue(c, out var o) ? o : TypeSet.Top;
        var m = old.Meet(t);
        if (m.Equals(old)) return;
        types[c] = m;
        Changed(c, sh, w);
    }

    void AddTo(Cell c, object member, int sh, Woken? w)
    {
        var sets = _sets[sh];
        if (!sets.TryGetValue(c, out var s)) { sets[c] = s = []; _setOrder[sh][c] = s_noSetIndex ? [] : new MemberList(s); }
        if (!s.Add(member)) return;
        _setOrder[sh][c].Add(member);
        Changed(c, sh, w);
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

    /// <summary>A sink call as the context logs it: its kind, its cell, and its two references and reason as the kind uses them; a
    /// contribution's value is in the context's Vals (at ValueIndex), a type contribution's set in parts. Kept small: a processing logs
    /// many, and each copy into the log of the wide record (every field of every kind) was a bulk copy with write barriers.</summary>
    readonly struct Op
    {
        public readonly OpKind Kind;
        readonly int _aux;
        public readonly Cell Cell;
        readonly object? _a, _b;
        public readonly string? Reason;
        Op(OpKind kind, int aux, Cell cell, object? a, object? b, string? reason) { Kind = kind; _aux = aux; Cell = cell; _a = a; _b = b; Reason = reason; }
        public static Op Mark(OpKind kind, DepNode target, DepNode? condition, string reason) => new(kind, 0, default, target, condition, reason);
        public static Op Contribute(Cell c, int valueIndex) => new(OpKind.Contribute, valueIndex, c, null, null, null);
        public static Op ContributeTypes(Cell c, TypeSet t) => new(OpKind.ContributeTypes, t.PartBottom ? 1 : 0, c, t.PartTypes, null, null);
        public static Op Add(Cell c, object member) => new(OpKind.Add, 0, c, member, null, null);
        public DepNode? Target => (DepNode?)_a;
        public DepNode? Condition => (DepNode?)_b;
        public object? Member => _a;
        public TypeSet Types => TypeSet.FromParts((Internal.TypeSystem.TypeDesc[]?)_a, _aux != 0);
        public int ValueIndex => _aux;
    }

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
    /// <summary>Where processings log their reads, sink calls and contributed values: one per engine and thread, used again by every
    /// processing of the thread (as Roslyn pools its builders). A processing logs at the end of what the batch's processings on the
    /// thread logged before it, and keeps its range (its arrays and offsets) until the batch's merge, so its log is neither copied
    /// nor allocated; the first processing of the next batch on the thread clears the used part (no reference is left from an
    /// earlier batch) and starts again at 0. A processing that starts while another on the thread is still logging (a source that
    /// runs pool work while it processes may process another node on this thread), and every processing under
    /// IL2NATIVE_NO_CTX_POOL=1, logs into a log of its own. Grown by doubling: the earlier processings' ranges stay in the old
    /// arrays, which nothing writes after. Before (ME-R4.6), a pooled list per thread copied into exact arrays at each processing's
    /// end: a gigabyte of arrays on f449 (Read[] 545 MB, Op[] 380 MB), many past the large-object size.</summary>
    sealed class Log
    {
        public Read[] R; public Op[] O; public Val[] V;
        public int RN, ON, VN;
        public int Batch = -1;
        public bool Busy;
        /// <summary>The reads of the processing logging now, for Ctx.AddRead's repeats (KeepReads off): an open-addressed table of
        /// indices into R, an entry live when its stamp is the processing's (Gen), so a new processing starts with none and nothing
        /// is cleared.</summary>
        public int[] DIdx = [], DGen = [];
        public int Gen, DCount;
        public Log(int reads, int ops, int vals) { R = new Read[reads]; O = new Op[ops]; V = new Val[vals]; }
        /// <summary>A processing starts logging: no read of its own yet.</summary>
        public void StartProcessing()
        {
            if (Gen == int.MaxValue) { Array.Clear(DGen); Gen = 0; }
            Gen++; DCount = 0;
        }
        /// <summary>A new batch: the used part cleared (nothing from the batch before stays reachable) and the log empty.</summary>
        public void Reset(int batch)
        {
            Array.Clear(R, 0, RN); Array.Clear(O, 0, ON); Array.Clear(V, 0, VN);
            RN = ON = VN = 0; Batch = batch;
        }
    }
    ThreadLocal<Log> _logs = NewLogs();
    static ThreadLocal<Log> NewLogs() => new(() => new Log(1024, 512, 256));
    /// <summary>IL2NATIVE_NO_CTX_POOL=1: a log of its own for each processing.</summary>
    static readonly bool s_noCtxPool = Environment.GetEnvironmentVariable("IL2NATIVE_NO_CTX_POOL") == "1";

    sealed class Ctx : IFactView, IDepSink, IMergeSink
    {
        readonly Engine e;
        readonly int id;
        /// <summary>The log the processing writes, while it runs (null after Finish), and where its part of it starts.</summary>
        Log? _log;
        readonly bool _shared;
        int _r0, _o0, _v0;
        /// <summary>Its sink calls, in order, and the values of its contributions (Finish): ranges of the log's arrays.</summary>
        Op[] _ops = []; int _opOff, _opLen;
        Val[] _vals = []; int _valOff;
        public ReadOnlySpan<Op> Ops => new(_ops, _opOff, _opLen);
        public ref readonly Val ValAt(int index) => ref _vals[_valOff + index];
        /// <summary>The reads, and their distinct cells in read order: made on the processing's worker (Buffered).</summary>
        Read[] _reads = []; int _readOff, _readLen;
        public ReadOnlySpan<Read> Reads => new(_reads, _readOff, _readLen);
        public ref readonly Read ReadAt(int index) => ref _reads[_readOff + index];
        public int ReadCount => _readLen;
        /// <summary>How long the processing took (LargestFirst's guess for the next).</summary>
        public long Ticks;
        public List<Cell>? Cells;
        /// <summary>With shards (Bucket): the reads' indices in shard order and each shard's start; the contributions' and additions'
        /// likewise; each distinct cell's shard.</summary>
        public int[]? ReadStart, ReadIdx, OpStart, OpIdx;
        public byte[]? CellShards;
        /// <summary>With shards (PrepareMarks): the node's dependencies as its last, and the indices of the ops the replay marks.</summary>
        public List<(DepNode Target, DepNode? Condition, string Reason)>? LastDeps;
        public List<int>? Marks;
        public int Id => id;

        public Ctx(Engine e, int id)
        {
            this.e = e; this.id = id;
            if (!s_noCtxPool && e._logs.Value is { Busy: false } log)
            {
                if (log.Batch != e.Batches) log.Reset(e.Batches);
                log.Busy = true;
                _log = log; _shared = true;
            }
            else _log = new Log(16, 8, 4);
            _r0 = _log.RN; _o0 = _log.ON; _v0 = _log.VN;
            _log.StartProcessing();
        }

        /// <summary>The processing is over: its sink calls and values kept as ranges of the log, its reads as an exact copy (kept past
        /// the merge), the log given back to the thread. A call through the context after this throws.</summary>
        public void Finish()
        {
            var log = _log!;
            _readLen = log.RN - _r0; _opLen = log.ON - _o0;
            // (kept, a node's reads outlive the run: the result's Reads, the check's ReadChanged and Folded; else they are read in place
            // as a range of the log until the merge registers them, as the operations are)
            if (e._keepReads) { _reads = log.R.AsSpan(_r0, _readLen).ToArray(); _readOff = 0; }
            else { _reads = log.R; _readOff = _r0; }
            _ops = log.O; _opOff = _o0;
            _vals = log.V; _valOff = _v0;
            if (_shared) log.Busy = false;
            _log = null;
        }

        /// <summary>The reads as one array of their own (the check and the reads' text keep them).</summary>
        public Read[] ReadArray() => _readOff == 0 && _reads.Length == _readLen ? _reads : Reads.ToArray();

        void AddRead(in Read r)
        {
            var l = _log!;
            if (!e._keepReads && Repeat(l, r)) return;
            if (l.RN == l.R.Length) Array.Resize(ref l.R, l.R.Length * 2);
            l.R[l.RN++] = r;
        }

        /// <summary>KeepReads off: the read repeats one this processing logged (the same cell and kind and answer; an Ask's same hint, and
        /// its same question unless the hint names a key), so registering it would add nothing: a plain read puts the node in the cell's
        /// reader set again (a set); a question's answer that the set's growth cannot change registers nothing either time; a no to
        /// Contains(key) puts the node under (cell, key) again, which wakes it once, and Changed takes the key's list whole; another
        /// question puts (question, answer) in the node's list for the cell again, and the copy, the same function of the same set,
        /// differs from its answer exactly when the first does. The read's first logging stays where it was, so the node's cells keep
        /// their order. Otherwise it is noted here, and the caller logs it at R[RN].</summary>
        bool Repeat(Log l, in Read r)
        {
            if (l.DCount * 2 >= l.DIdx.Length) Grow(l);
            int mask = l.DIdx.Length - 1;
            int i = Hash(r) & mask;
            for (; l.DGen[i] == l.Gen; i = (i + 1) & mask)
                if (Same(l.R[l.DIdx[i]], r)) return true;
            l.DGen[i] = l.Gen; l.DIdx[i] = l.RN; l.DCount++;
            return false;
        }

        static int Hash(in Read r) => r.Cell.GetHashCode() * 31 + (int)r.Kind;

        static void Grow(Log l)
        {
            var oldIdx = l.DIdx; var oldGen = l.DGen;
            int n = Math.Max(64, oldIdx.Length * 2);
            l.DIdx = new int[n]; l.DGen = new int[n];
            int mask = n - 1;
            for (int j = 0; j < oldIdx.Length; j++)
            {
                if (oldGen[j] != l.Gen) continue;
                int i = Hash(l.R[oldIdx[j]]) & mask;
                while (l.DGen[i] == l.Gen) i = (i + 1) & mask;
                l.DGen[i] = l.Gen; l.DIdx[i] = oldIdx[j];
            }
        }

        static bool Same(in Read a, in Read b)
        {
            if (a.Kind != b.Kind || !a.Cell.Equals(b.Cell)) return false;
            return a.Kind switch
            {
                ReadKind.Value => a.Value.Equals(b.Value),
                ReadKind.Set => a.Count == b.Count,
                ReadKind.Ask => Equals(a.Hint, b.Hint) && (a.Hint?.Key != null || ReferenceEquals(a.Question, b.Question)) && Equals(a.Boxed, b.Boxed),
                _ => Equals(a.Boxed, b.Boxed),
            };
        }
        void AddOp(in Op o)
        {
            var l = _log!;
            if (l.ON == l.O.Length) Array.Resize(ref l.O, l.O.Length * 2);
            l.O[l.ON++] = o;
        }

        public Val Value(Cell c) { var v = e.ValueOf(c); AddRead(new(c, ReadKind.Value, null, Value: v)); return v; }
        public TypeSet Types(Cell c) { var t = e.TypesOf(c); AddRead(new(c, ReadKind.Types, t)); return t; }
        public IReadOnlyCollection<object> Set(Cell c) { var s = e.SetOf(c); AddRead(new(c, ReadKind.Set, null, s.Count)); return s; }
        public bool IsMarked(DepNode n) { bool m = e.Marked(n); AddRead(new(new Cell('m', n), ReadKind.Marked, m ? s_yes : s_no)); return m; }

        /// <summary>IMergeSink: run at the merge, after this node's sink calls, in node order.</summary>
        public List<Action>? AtMerge;
        public void Merge(Action a) => (AtMerge ??= []).Add(a);
        public T Ask<T>(Cell c, Func<IReadOnlyCollection<object>, T> question)
        {
            var a = question(e.SetOf(c));
            AddRead(new(c, ReadKind.Ask, a, 0, question as Func<IReadOnlyCollection<object>, object?> ?? (s => question(s))));
            return a;
        }
        public T Ask<T>(Cell c, Func<IReadOnlyCollection<object>, T> question, AskHint hint)
        {
            var a = question(e.SetOf(c));
            // (a question whose answer is a reference is its own untyped question (Func is covariant in its result): no wrapper per read)
            AddRead(new(c, ReadKind.Ask, a, 0, question as Func<IReadOnlyCollection<object>, object?> ?? (s => question(s)), s_noAskHints ? null : hint));
            return a;
        }

        public void Static(DepNode target, string reason) => AddOp(Op.Mark(OpKind.Static, target, null, reason));
        public void Replacement(DepNode target, string reason) => AddOp(Op.Mark(OpKind.Replacement, target, null, reason));
        public void Conditional(DepNode condition, DepNode target, string reason) => AddOp(Op.Mark(OpKind.Conditional, target, condition, reason));
        public void Contribute(Cell c, Val v)
        {
            var l = _log!;
            if (l.VN == l.V.Length) Array.Resize(ref l.V, l.V.Length * 2);
            l.V[l.VN++] = v;
            AddOp(Op.Contribute(c, l.VN - 1 - _v0));
        }
        public void ContributeTypes(Cell c, TypeSet t) => AddOp(Op.ContributeTypes(c, t));
        public void Add(Cell c, object member) => AddOp(Op.Add(c, member));
    }
}
