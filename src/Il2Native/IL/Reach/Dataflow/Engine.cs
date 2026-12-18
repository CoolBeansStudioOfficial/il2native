#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;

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
// is the same whichever executor imports the batch (serial or parallel).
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
    /// <summary>Who runs a batch's MethodNodes (a parallel one can be supplied); null: one after the other.</summary>
    public IImportExecutor? Executor;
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
}

/// <summary>Runs a batch's imports. The batch is the whole queue's MethodNodes at that point, never sized
/// by the thread count; importOne may run on any thread, in any order: its results are applied in node-id order after.</summary>
public interface IImportExecutor
{
    void Run(IReadOnlyList<MethodNode> batch, Action<MethodNode> importOne);
}

/// <summary>The default executor: one import after the other, in the batch's order.</summary>
public sealed class SerialExecutor : IImportExecutor
{
    public static readonly SerialExecutor Instance = new();
    public void Run(IReadOnlyList<MethodNode> batch, Action<MethodNode> importOne) { foreach (var n in batch) importOne(n); }
}

/// <summary>A monotonicity violation found by the check: a source is not monotone in the facts it reads.</summary>
public sealed class DataflowCheckException(string message) : Exception(message);

public sealed class Engine
{
    readonly IReadOnlyList<IDependencySource> _sources;
    readonly EngineOptions _o;

    // the graph: interned nodes with ids in first-mark order, the edges with their reasons
    Dictionary<DepNode, int> _ids = new();
    List<DepNode> _nodes = [];
    readonly Dictionary<DepNode, List<(DepNode Target, int From, string Reason)>> _pending = new();

    // the facts: cells, who read each (plainly, or by a coarse question with the answer it got)
    Dictionary<Cell, Val> _values = new();
    Dictionary<Cell, TypeSet> _types = new();
    Dictionary<Cell, IReadOnlyCollection<object>> _sets = new();
    int _setGeneration;
    bool _published;
    readonly Dictionary<Cell, int> _descents = new();
    readonly Dictionary<Cell, HashSet<int>> _readers = new();
    readonly Dictionary<Cell, Dictionary<int, List<Asked>>> _askers = new();
    /// <summary>The askers of Contains(key) answered no, by cell and key (AskHint), and each asker's (cell, key)s.</summary>
    readonly Dictionary<Cell, Dictionary<object, List<int>>> _keyed = new();
    readonly Dictionary<int, List<(Cell, object)>> _keyedOf = new();
    internal static readonly bool s_noAskHints = Environment.GetEnvironmentVariable("IL2NATIVE_NO_ASK_HINTS") == "1";
    readonly Dictionary<int, List<Cell>> _readCells = new();
    Dictionary<int, ScanRead[]> _readsOf = new();
    // (with the check: each node's reads in the processing before its last, and the targets its last processing declared
    // as replacements)
    readonly Dictionary<int, ScanRead[]> _prevReadsOf = new();
    readonly Dictionary<int, HashSet<DepNode>> _replacementsOf = new();
    // each node's dependencies as its last processing declared them (static targets; conditionals with their condition)
    Dictionary<int, List<ScanDependency>> _lastDeps = new();
    List<(DepNode Node, string Reason)> _roots = [];

    // the check: each node's last dependencies, set members and contributions
    readonly Dictionary<int, HashSet<object>>? _depsOf;
    readonly Dictionary<int, Dictionary<Cell, object>>? _contribOf;

    // the queue: node ids to process; a node is in it at most once
    readonly SortedSet<int> _queue = new();
    public int Processed, Redone, Batches, Resumes, Cutoffs, Violations;
    long _importsDone;
    /// <summary>The value or type contributions that rose downstream of a lost replacement, accepted: counted, and listed under CheckLog.</summary>
    public int ValueRises;
    /// <summary>The nodes the check found not monotone (CheckLog), each once, in the order found.</summary>
    public readonly List<string> ViolationsOf = [];
    readonly HashSet<int> _violators = [];
    public long Ticks;
    int _runs;

    sealed record Asked(Func<IReadOnlyCollection<object>, object?> Question, object? Answer);

    public Engine(IReadOnlyList<IDependencySource> sources, EngineOptions? options = null)
    {
        _sources = sources;
        _o = options ?? new EngineOptions();
        if (_o.Check) { _depsOf = new(); _contribOf = new(); }
    }

    public EngineOptions Options => _o;
    public int NodeCount => _nodes.Count;

    /// <summary>A root of the graph. Callable again after Run, to resume: the facts only descend and the marked set only
    /// grows, so a resumed run reaches the same fixed point as one that had the root from the start.</summary>
    public void Root(DepNode n, string reason)
    {
        bool known = false;
        foreach (var r in _roots) if (r.Node.Equals(n)) { known = true; break; }
        if (known) return;
        DetachPublication();
        _roots.Add((n, reason));
        Mark(n, -1, reason);
    }

    // The finished pass transfers read-only access to its tables. The legacy
    // resume path gets private tables before changing them; a result cannot
    // follow the scanner's later work. Set contents detach only on their first write.
    void DetachPublication()
    {
        if (!_published) return;
        _published = false;
        _ids = new(_ids);
        _nodes = new(_nodes);
        _values = new(_values);
        _types = new(_types);
        _sets = new(_sets);
        _setGeneration++;
        _readsOf = new(_readsOf);
        _lastDeps = new(_lastDeps);
        _roots = new(_roots);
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
        if (_queue.Count > 0) DetachPublication();
        // (ranges are on in the engine's meets: Val.EngineThread)
        bool wasEngine = Val.EngineThread;
        Val.EngineThread = true;
        try { while (_queue.Count > 0) RunBatch(); }
        finally { Val.EngineThread = wasEngine; }
        sw.Stop();
        Ticks += sw.ElapsedTicks;
        if (_o.Trace) Console.Error.WriteLine($"dataflow: run {_runs}: {_nodes.Count - before} nodes marked, {_nodes.Count} in all; {Batches} batches, {Processed} processed, {Redone} redone, {Cutoffs} cut off; {sw.ElapsedMilliseconds} ms");
        _published = true;
        return new Result(new ScanTables(_nodes.AsReadOnly(), _ids, _values, _types, _sets, _readsOf,
            _lastDeps, _roots.AsReadOnly(), Array.AsReadOnly(ViolationsOf.ToArray()), ValueRises));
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
        var ctxs = new Ctx[ids.Length];
        var methods = new List<MethodNode>();
        var at = new Dictionary<DepNode, int>();
        // (everything but the imports runs here, one after the other; the imports by the executor)
        for (int j = 0; j < ids.Length; j++)
        {
            int k = _o.ReverseOrder ? ids.Length - 1 - j : j;
            var n = _nodes[ids[k]];
            if (n is MethodNode mn) { methods.Add(mn); at[mn] = k; continue; }
            ctxs[k] = Buffered(ids[k]);
        }
        if (methods.Count > 0)
        {
            if (_o.ReverseOrder) methods.Reverse();
            var ex = _o.Executor ?? SerialExecutor.Instance;
            ex.Run(methods, mn => { int k = at[mn]; ctxs[k] = Buffered(ids[k]); });
        }
        // (then, serially and in id order: every node's reads registered, then every node's sink calls replayed)
        for (int k = 0; k < ids.Length; k++) Register(ids[k], ctxs[k] ?? throw new InvalidOperationException($"dataflow: the executor did not run {_nodes[ids[k]]}"));
        for (int k = 0; k < ids.Length; k++) Replay(ids[k], ctxs[k]);
        // (the contexts' lists back to the pool: registered and replayed, nothing reads them again)
        if (!s_noCtxPool) foreach (var c in ctxs) c.Recycle(_ctxLists);
        _importsDone += methods.Count;
        if (_o.Trace && Batches % EngineOptions.TraceEvery == 0) Console.Error.WriteLine($"dataflow: batch {Batches} at {Il2Native.IL.Lower.PhaseLog.Stamp} s: {ids.Length} nodes ({methods.Count} imports, {_importsDone} in all), {_nodes.Count} marked, {_queue.Count} queued");
    }

    /// <summary>Every source that handles the node, in source order, run against the cells as they stand with one context
    /// (one processing per node; its reads and sink calls recorded).</summary>
    Ctx Buffered(int id)
    {
        var n = _nodes[id];
        var ctx = new Ctx(this, id, _ctxLists);
        Interlocked.Increment(ref Processed);
        foreach (var s in _sources)
            if (s.Handles(n)) s.Dependencies(n, ctx, ctx);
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
        var cells = new List<Cell>();
        var seen = new HashSet<Cell>();
        int questionIndex = 0;
        foreach (var r in ctx.Reads)
        {
            if (seen.Add(r.Cell)) cells.Add(r.Cell);
            if (r.Kind != ReadKind.Ask)
            {
                if (!_readers.TryGetValue(r.Cell, out var rs)) _readers[r.Cell] = rs = [];
                rs.Add(id);
                continue;
            }

            var subscription = ctx.Questions[questionIndex++];
            if (subscription.Hint is { } h && (h.Final?.Invoke(r.Answer) == true || h.Key != null && r.Answer is Coarse.YesNo { Value: true }))
            {
                // (an answer the set's growth cannot change: nothing to ask again)
            }
            else if (subscription.Hint is { Key: { } key })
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
                l.Add(new Asked(subscription.Question, r.Answer));
            }
        }
        _readCells[id] = cells;
        if (_depsOf != null && _readsOf.TryGetValue(id, out var before)) _prevReadsOf[id] = before;
        // Subscriber callbacks and hints stay in scan; consumers get recorded answers only.
        _readsOf[id] = ctx.Reads.ToArray();
    }

    void Replay(int id, Ctx ctx)
    {
        HashSet<object>? deps = _depsOf != null ? [] : null;
        var last = new List<ScanDependency>();
        _lastDeps[id] = last;
        Dictionary<Cell, object>? contribs = _contribOf != null ? new() : null;
        HashSet<DepNode>? replaced = null;
        foreach (var op in ctx.Ops)
            switch (op.Kind)
            {
                case OpKind.Static or OpKind.Replacement or OpKind.Managed or OpKind.ManagedReplacement:
                    deps?.Add(op.Target!);
                    if (op.Kind is OpKind.Replacement or OpKind.ManagedReplacement && deps != null) (replaced ??= []).Add(op.Target!);
                    last.Add(op.Kind is OpKind.Managed or OpKind.ManagedReplacement
                        ? ScanDependency.Managed(op.Target!, op.Reason!)
                        : ScanDependency.Guarded(op.Target!, null, op.Reason!));
                    Mark(op.Target!, id, op.Reason!);
                    break;
                case OpKind.Conditional:
                    deps?.Add(("if", op.Condition!, op.Target!));
                    last.Add(ScanDependency.Guarded(op.Target!, op.Condition!, op.Reason!));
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
        static Dictionary<(Cell, ReadKind), List<ScanRead>> ByKey(IEnumerable<ScanRead> reads)
        {
            var d = new Dictionary<(Cell, ReadKind), List<ScanRead>>();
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
            foreach (var r in rs) if (_queue.Add(r)) Redone++;
        // (the askers of Contains(x) for the member just added: AddTo calls this after each addition)
        if (_keyed.TryGetValue(c, out var byKey) && _sets.TryGetValue(c, out var value) && value is FactMembers { Count: > 0 } order && byKey.Remove(order.Last, out var woken))
            foreach (var r in woken) if (_queue.Add(r)) Redone++;
        if (_askers.TryGetValue(c, out var a) && a.Count > 0)
        {
            var set = SetOf(c);
            foreach (var (r, asked) in a)
            {
                if (_queue.Contains(r)) continue;
                bool differs = false;
                foreach (var q in asked) if (!Equals(q.Question(set), q.Answer)) { differs = true; break; }
                if (differs) { _queue.Add(r); Redone++; }
                else Cutoffs++;
            }
        }
    }

    internal Val ValueOf(Cell c) => _values.TryGetValue(c, out var v) ? v : Val.Top;
    internal TypeSet TypesOf(Cell c) => _types.TryGetValue(c, out var v) ? v : TypeSet.Top;
    internal IReadOnlyCollection<object> SetOf(Cell c) => _sets.TryGetValue(c, out var l) ? l : Array.Empty<object>();
    internal bool Marked(DepNode n) => _ids.ContainsKey(n);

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
        var set = _sets.TryGetValue(c, out var existing) ? (FactMembers)existing : null;
        if (set is null) _sets[c] = set = new(_setGeneration);
        else if (set.Generation != _setGeneration)
        {
            if (set.Contains(member)) return;
            _sets[c] = set = set.Copy(_setGeneration);
        }
        if (set.Add(member)) Changed(c);
    }

    // Owns the same two fact indexes scan needs, but only exposes a read-only view.
    sealed class FactMembers : IReadOnlyCollection<object>, IIndexedFactSet
    {
        readonly HashSet<object> _members;
        readonly List<object> _order;
        public readonly int Generation;
        public FactMembers(int generation) { Generation = generation; _members = []; _order = []; }
        FactMembers(FactMembers other, int generation) { Generation = generation; _members = new(other._members); _order = new(other._order); }
        public int Count => _order.Count;
        public object Last => _order[^1];
        public FactMembers Copy(int generation) => new(this, generation);
        public bool Contains(object item) => _members.Contains(item);
        bool IIndexedFactSet.Has(object item) => s_noSetIndex ? _order.Contains(item) : Contains(item);
        public bool Add(object item)
        {
            if (!_members.Add(item)) return false;
            _order.Add(item);
            return true;
        }
        public IEnumerator<object> GetEnumerator() => _order.GetEnumerator();
        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
    }
    static readonly bool s_noSetIndex = Environment.GetEnvironmentVariable("IL2NATIVE_NO_SET_INDEX") == "1";

    enum OpKind : byte { Static, Conditional, Contribute, ContributeTypes, Add, Replacement, Managed, ManagedReplacement }

    readonly record struct Op(OpKind Kind, DepNode? Target = null, DepNode? Condition = null, string? Reason = null, Cell Cell = default, Val Value = default, TypeSet Types = default, object? Member = null);

    readonly record struct ReadSubscription(Func<IReadOnlyCollection<object>, object?> Question, AskHint? Hint);

    /// <summary>One node's processing: the view it reads through (each read answered from the cells as they stand and
    /// logged) and the sink it adds through (each call recorded, applied after the batch).</summary>
    /// <summary>The processings' read and op lists, used again from batch to batch (as Roslyn pools its builders): a new pair
    /// per processing, grown by doubling, was a gigabyte of garbage on a large program (f449).</summary>
    readonly System.Collections.Concurrent.ConcurrentBag<(List<ScanRead>, List<ReadSubscription>, List<Op>)> _ctxLists = [];
    /// <summary>IL2NATIVE_NO_CTX_POOL=1: new lists for each processing.</summary>
    static readonly bool s_noCtxPool = Environment.GetEnvironmentVariable("IL2NATIVE_NO_CTX_POOL") == "1";

    sealed class Ctx : IFactView, IDepSink
    {
        readonly Engine e;
        readonly int id;
        public readonly List<ScanRead> Reads;
        public readonly List<ReadSubscription> Questions;
        public readonly List<Op> Ops;
        public int Id => id;

        public Ctx(Engine e, int id, System.Collections.Concurrent.ConcurrentBag<(List<ScanRead>, List<ReadSubscription>, List<Op>)> pool)
        {
            this.e = e; this.id = id;
            if (!s_noCtxPool && pool.TryTake(out var l)) (Reads, Questions, Ops) = l;
            else { Reads = []; Questions = []; Ops = []; }
        }

        /// <summary>The lists cleared and given back (one grown far past the usual is let go).</summary>
        public void Recycle(System.Collections.Concurrent.ConcurrentBag<(List<ScanRead>, List<ReadSubscription>, List<Op>)> pool)
        {
            if (Reads.Capacity > 4096 || Questions.Capacity > 4096 || Ops.Capacity > 4096) return;
            Reads.Clear(); Questions.Clear(); Ops.Clear();
            pool.Add((Reads, Questions, Ops));
        }

        public Val Value(Cell c) { var v = e.ValueOf(c); Reads.Add(new(c, ReadKind.Value, v)); return v; }
        public TypeSet Types(Cell c) { var t = e.TypesOf(c); Reads.Add(new(c, ReadKind.Types, t)); return t; }
        public IReadOnlyCollection<object> Set(Cell c) { var s = e.SetOf(c); Reads.Add(new(c, ReadKind.Set, null, s.Count)); return s; }
        public bool IsMarked(DepNode n) { bool m = e.Marked(n); Reads.Add(new(new Cell('m', n), ReadKind.Marked, m)); return m; }
        public T Ask<T>(Cell c, Func<IReadOnlyCollection<object>, T> question)
        {
            var a = question(e.SetOf(c));
            Reads.Add(new(c, ReadKind.Ask, a));
            Questions.Add(new(s => question(s), null));
            return a;
        }
        public T Ask<T>(Cell c, Func<IReadOnlyCollection<object>, T> question, AskHint hint)
        {
            var a = question(e.SetOf(c));
            Reads.Add(new(c, ReadKind.Ask, a));
            Questions.Add(new(s => question(s), s_noAskHints ? null : hint));
            return a;
        }

        public void Static(DepNode target, string reason) => Ops.Add(new(OpKind.Static, Target: target, Reason: reason));
        public void ManagedDependency(DepNode target, string reason, bool replacement = false) =>
            Ops.Add(new(replacement ? OpKind.ManagedReplacement : OpKind.Managed, Target: target, Reason: reason));
        public void Replacement(DepNode target, string reason) => Ops.Add(new(OpKind.Replacement, Target: target, Reason: reason));
        public void Conditional(DepNode condition, DepNode target, string reason) => Ops.Add(new(OpKind.Conditional, Target: target, Condition: condition, Reason: reason));
        public void Contribute(Cell c, Val v) => Ops.Add(new(OpKind.Contribute, Cell: c, Value: v));
        public void ContributeTypes(Cell c, TypeSet t) => Ops.Add(new(OpKind.ContributeTypes, Cell: c, Types: t));
        public void Add(Cell c, object member) => Ops.Add(new(OpKind.Add, Cell: c, Member: member));
    }
}
