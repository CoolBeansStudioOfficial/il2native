#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

// The whole-program fixed point (docs/design/SHIFT-6.md 2): NativeAOT's DependencyAnalyzer marking loop (static and
// conditional dependencies, a mark stack, the reason of every edge; dotnet/runtime
// src/coreclr/tools/aot/ILCompiler.DependencyAnalysisFramework/DependencyAnalyzer.cs, MIT, (c) .NET Foundation and
// Contributors) with the program's facts as lattice cells in the same loop, each read recorded so that a node is processed
// again, and only that node, when a fact it read descends. il2wasm's code, written to that design.
namespace Il2Wasm.IL.Reach.Dataflow;

public sealed class EngineOptions
{
    /// <summary>IL2WASM_DATAFLOW_CHECK=1: a node processed again must keep every dependency and give no stronger contribution.</summary>
    public bool Check = Environment.GetEnvironmentVariable("IL2WASM_DATAFLOW_CHECK") == "1";
    /// <summary>A range cell that descends more than this many times goes to Bottom (widening: termination).</summary>
    public int RangeWidening = 3;
    public bool Trace = Environment.GetEnvironmentVariable("IL2WASM_DATAFLOW_TRACE") == "1";
}

/// <summary>A monotonicity violation found by the check: a source is not monotone in the facts it reads.</summary>
public sealed class DataflowCheckException(string message) : Exception(message);

public sealed class Engine
{
    readonly IReadOnlyList<IDependencySource> _sources;
    readonly EngineOptions _o;

    // the graph: interned nodes with ids in first-mark order, the edges with their reasons
    readonly Dictionary<DepNode, int> _ids = new();
    readonly List<DepNode> _nodes = [];
    readonly List<(int From, int To, string Reason)> _edges = [];
    readonly Dictionary<DepNode, List<(DepNode Target, int From, string Reason)>> _pending = new();

    // the facts: cells, who read each, and each node's last dependencies (for the check)
    readonly Dictionary<Cell, Val> _values = new();
    readonly Dictionary<Cell, TypeSet> _types = new();
    readonly Dictionary<Cell, HashSet<object>> _sets = new();
    readonly Dictionary<Cell, List<object>> _setOrder = new();
    readonly Dictionary<Cell, int> _descents = new();
    readonly Dictionary<Cell, HashSet<int>> _readers = new();
    readonly Dictionary<int, HashSet<DepNode>>? _depsOf;
    readonly Dictionary<(int, Cell), object>? _contribOf;

    // the queue: node ids to process, in order; a node is in it at most once
    readonly SortedSet<int> _queue = new();
    public int Processed, Redone;

    public Engine(IReadOnlyList<IDependencySource> sources, EngineOptions? options = null)
    {
        _sources = sources;
        _o = options ?? new EngineOptions();
        if (_o.Check) { _depsOf = new(); _contribOf = new(); }
    }

    public int NodeCount => _nodes.Count;

    /// <summary>A root of the graph (callable again after Run, to resume: the facts only descend and the marked set only grows).</summary>
    public void Root(DepNode n, string reason) => Mark(n, -1, reason);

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
        }
        _edges.Add((from, id, reason));
    }

    /// <summary>Process the queue to the fixed point. The order is the ids' (lowest first), so the result, including where
    /// widening falls, is the same on every run.</summary>
    public Result Run()
    {
        while (_queue.Count > 0)
        {
            int id = _queue.Min;
            _queue.Remove(id);
            Process(id);
        }
        return new Result(this);
    }

    void Process(int id)
    {
        var n = _nodes[id];
        IDependencySource? src = null;
        foreach (var s in _sources) if (s.Handles(n)) { src = s; break; }
        Processed++;
        if (src == null) return;
        var ctx = new Ctx(this, id);
        src.Dependencies(n, ctx, ctx);
        if (_depsOf != null)
        {
            if (_depsOf.TryGetValue(id, out var before))
            {
                var lost = new List<DepNode>();
                foreach (var d in before) if (!ctx.Deps.Contains(d)) lost.Add(d);
                if (lost.Count > 0) throw new DataflowCheckException($"{n}: processed again under weaker facts, it lost {string.Join(", ", lost.GetRange(0, Math.Min(5, lost.Count)))} (a source must be monotone)");
            }
            _depsOf[id] = ctx.Deps;
            // (a node's contribution to a cell, met over this processing, must be no stronger than its last one's)
            foreach (var (c, v) in ctx.Contribs)
            {
                if (_contribOf!.TryGetValue((id, c), out var prev) && prev is Val pv && !Val.Meet(pv, v).Equals(v))
                    throw new DataflowCheckException($"{n}: processed again under weaker facts, its contribution to {c} went from {pv} to {v} (a source must be monotone)");
                _contribOf[(id, c)] = v;
            }
        }
    }

    void Changed(Cell c)
    {
        if (_readers.TryGetValue(c, out var rs))
            foreach (var r in rs) if (_queue.Add(r)) Redone++;
    }

    void Read(Cell c, int reader)
    {
        if (!_readers.TryGetValue(c, out var rs)) _readers[c] = rs = [];
        rs.Add(reader);
    }

    internal Val ValueOf(Cell c) => _values.TryGetValue(c, out var v) ? v : Val.Top;
    internal TypeSet TypesOf(Cell c) => _types.TryGetValue(c, out var v) ? v : TypeSet.Top;
    internal IReadOnlyCollection<object> SetOf(Cell c) => _setOrder.TryGetValue(c, out var l) ? l : Array.Empty<object>();
    internal bool Marked(DepNode n) => _ids.ContainsKey(n);
    internal IEnumerable<DepNode> MarkedNodes => _nodes;

    void Meet(Cell c, Val v, int from)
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
        if (!_sets.TryGetValue(c, out var s)) { _sets[c] = s = []; _setOrder[c] = []; }
        if (!s.Add(member)) return;
        _setOrder[c].Add(member);
        Changed(c);
    }

    /// <summary>Every node with its id, then every edge with its reason (IL2WASM_DATAFLOW_GRAPH; tools/size-keep.mjs reads it).</summary>
    internal void WriteGraph(TextWriter w)
    {
        for (int i = 0; i < _nodes.Count; i++) w.WriteLine($"N\t{i}\t{_nodes[i]}");
        foreach (var (f, t, r) in _edges) w.WriteLine($"E\t{f}\t{t}\t{r}");
    }

    /// <summary>One node's processing: the view it reads through (each read recorded) and the sink it adds through.</summary>
    sealed class Ctx(Engine e, int id) : IFactView, IDepSink
    {
        public readonly HashSet<DepNode> Deps = [];
        public Val Value(Cell c) { e.Read(c, id); return e.ValueOf(c); }
        public TypeSet Types(Cell c) { e.Read(c, id); return e.TypesOf(c); }
        public IReadOnlyCollection<object> Set(Cell c) { e.Read(c, id); return e.SetOf(c); }
        public bool IsMarked(DepNode n) { e.Read(new Cell('m', n), id); return e.Marked(n); }

        public void Static(DepNode target, string reason) { if (e._depsOf != null) Deps.Add(target); e.Mark(target, id, reason); }
        public void Conditional(DepNode condition, DepNode target, string reason)
        {
            if (e._depsOf != null) Deps.Add(new KeyNode("if " + condition + " then " + target));
            if (e.Marked(condition)) { e.Mark(target, id, reason); return; }
            if (!e._pending.TryGetValue(condition, out var l)) e._pending[condition] = l = [];
            l.Add((target, id, reason));
        }
        public readonly Dictionary<Cell, Val> Contribs = new();
        public void Contribute(Cell c, Val v)
        {
            if (e._contribOf != null) Contribs[c] = Contribs.TryGetValue(c, out var p) ? Val.Meet(p, v) : v;
            e.Meet(c, v, id);
        }
        public void ContributeTypes(Cell c, TypeSet t) => e.MeetTypes(c, t);
        public void Add(Cell c, object member) => e.AddTo(c, member);
    }
}

/// <summary>The fixed point: the marked nodes and the final facts (read-only: lowering reads them).</summary>
public sealed class Result : IFactView
{
    readonly Engine _e;
    internal Result(Engine e) { _e = e; }
    public bool IsMarked(DepNode n) => _e.Marked(n);
    public Val Value(Cell c) => _e.ValueOf(c);
    public TypeSet Types(Cell c) => _e.TypesOf(c);
    public IReadOnlyCollection<object> Set(Cell c) => _e.SetOf(c);
    /// <summary>The marked nodes, in id order.</summary>
    public IEnumerable<DepNode> Nodes => _e.MarkedNodes;
    public IEnumerable<T> NodesOf<T>() where T : DepNode
    {
        // a loop, not OfType: no LINQ in src/Il2Wasm/IL (LinqChecks, lead 212200); as lazy as OfType, in the same order
        foreach (var n in _e.MarkedNodes) if (n is T t) yield return t;
    }
    public void WriteGraph(TextWriter w) => _e.WriteGraph(w);
}
