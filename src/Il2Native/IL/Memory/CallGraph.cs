#nullable enable
using System;
using System.Collections.Generic;
using Internal.TypeSystem;

namespace Il2Native.IL.Memory;

/// <summary>The program's call graph over the solution's method ids (SPEC 2.1 layer 2; docs/MIDDLE-END-PLAN.md ME-B.3), made once per
/// solve after the type sets and shared by every analysis that propagates over calls (the facts, the return-path Mods, the owners, the
/// signatures): per method its direct callees and its virtual calls' resolved targets (the summaries' Calls, then their SlotCalls through
/// the type sets' per-site targets, else the slot's over the receiver's type), in that order, each callee once. Its strongly connected
/// components, by Tarjan once, callees first (each component after every component it reaches), with their levels (a leaf
/// component 0; else one more than its callees' highest).
/// <para>An analysis whose dependencies are not all calls (the facts' release targets and static constructors, the return-path edges, the
/// signatures' passes) propagates with <see cref="Propagate"/>: a worklist over these components, which gives the least fixed point
/// whatever edges the analysis reads (a component is run again when a method it reads outside it changes).</para></summary>
internal sealed class CallGraph
{
    /// <summary>The number of methods (ids 0 to Count-1).</summary>
    public readonly int Count;
    readonly int[] _start, _edges;
    /// <summary>The components, callees first; each sorted by id.</summary>
    public readonly int[][] Components;
    /// <summary>Per method, its component's index in <see cref="Components"/>.</summary>
    public readonly int[] ComponentOf;
    /// <summary>Per component, its level: 0 with no callee outside it, else one more than its callee components' highest.</summary>
    public readonly int[] Level;
    readonly int[] _cstart, _callers;
    readonly bool[] _self;

    /// <summary>The callees of method i (each once, in the order above).</summary>
    public ReadOnlySpan<int> Callees(int i) => _edges.AsSpan(_start[i], _start[i + 1] - _start[i]);
    /// <summary>The callers of method i (each once, i itself left out), in id order.</summary>
    public ReadOnlySpan<int> Callers(int i) => _callers.AsSpan(_cstart[i], _cstart[i + 1] - _cstart[i]);
    /// <summary>Method i calls itself.</summary>
    public bool SelfLoop(int i) => _self[i];

    CallGraph(int n, int[] start, int[] edges)
    {
        Count = n; _start = start; _edges = edges;
        _self = new bool[n];
        var counts = new int[n + 1];
        for (int i = 0; i < n; i++)
            for (int e = start[i]; e < start[i + 1]; e++) { int j = edges[e]; if (j == i) _self[i] = true; else counts[j + 1]++; }
        for (int i = 0; i < n; i++) counts[i + 1] += counts[i];
        _cstart = (int[])counts.Clone();
        _callers = new int[counts[n]];
        // (callers in id order: i ascends)
        for (int i = 0; i < n; i++)
            for (int e = start[i]; e < start[i + 1]; e++) { int j = edges[e]; if (j != i) _callers[counts[j]++] = i; }
        Components = Tarjan(n, start, edges);
        ComponentOf = new int[n];
        for (int c = 0; c < Components.Length; c++) foreach (int i in Components[c]) ComponentOf[i] = c;
        Level = new int[Components.Length];
        for (int c = 0; c < Components.Length; c++)
        {
            int lv = 0;
            foreach (int i in Components[c])
                for (int e = start[i]; e < start[i + 1]; e++) { int d = ComponentOf[edges[e]]; if (d != c) lv = Math.Max(lv, Level[d] + 1); }
            Level[c] = lv;
        }
    }

    /// <summary>The solution's call graph (after the type sets: the per-site targets are theirs).</summary>
    internal static CallGraph Build(ProgramSolution S)
    {
        var methods = S.Methods.Items;
        int n = methods.Count;
        var start = new int[n + 1];
        var edges = new List<int>(n * 4);
        // (a mark per callee, cleared after each method: each callee once, in first-seen order)
        var seen = new bool[n];
        int from = 0;
        void Add(MethodDesc c)
        {
            int j = S.MethodId(c);
            if (j < 0 || seen[j]) return;
            seen[j] = true;
            edges.Add(j);
        }
        for (int i = 0; i < n; i++)
        {
            var m = methods[i];
            start[i] = from = edges.Count;
            if (S.Summary(m) is { } su)
            {
                foreach (var c in su.Calls) Add(c);
                foreach (var (slot, recv, nid) in su.SlotCalls)
                    foreach (var c in (nid >= 0 ? S.CallTargetsOf(m, nid) : null) ?? S.Targets(slot, recv)) Add(c);
            }
            for (int e = from; e < edges.Count; e++) seen[edges[e]] = false;
        }
        start[n] = edges.Count;
        return new CallGraph(n, start, edges.ToArray());
    }

    /// <summary>Tarjan's strongly connected components (iterative, roots in id order), each component after every component it reaches;
    /// members sorted.</summary>
    static int[][] Tarjan(int n, int[] start, int[] edges)
    {
        int index = 0;
        var idx = new int[n]; var low = new int[n]; var on = new bool[n];
        Array.Fill(idx, -1);
        var stack = new Stack<int>();
        var result = new List<int[]>();
        var call = new Stack<(int V, int E)>();
        for (int root = 0; root < n; root++)
        {
            if (idx[root] >= 0) continue;
            call.Push((root, start[root]));
            idx[root] = low[root] = index++; stack.Push(root); on[root] = true;
            while (call.Count > 0)
            {
                var (v, e) = call.Pop();
                if (e > start[v]) { int w0 = edges[e - 1]; if (on[w0]) low[v] = Math.Min(low[v], low[w0]); }
                bool pushed = false;
                for (; e < start[v + 1]; e++)
                {
                    int w = edges[e];
                    if (idx[w] < 0)
                    {
                        call.Push((v, e + 1));
                        idx[w] = low[w] = index++; stack.Push(w); on[w] = true;
                        call.Push((w, start[w]));
                        pushed = true; break;
                    }
                    if (on[w]) low[v] = Math.Min(low[v], idx[w]);
                }
                if (pushed) continue;
                if (low[v] == idx[v])
                {
                    int count = 0;
                    foreach (int x in stack) { count++; if (x == v) break; }
                    var comp = new int[count];
                    for (int k = 0; k < count; k++) { int w = stack.Pop(); on[w] = false; comp[k] = w; }
                    Array.Sort(comp);
                    result.Add(comp);
                }
            }
        }
        return [.. result];
    }

    /// <summary>The least fixed point of a monotone system over the methods (and, past <see cref="Count"/>, any nodes of the analysis's
    /// own that hang off them: <paramref name="componentOfExtra"/>), as a worklist over the components: they are run callees first, each to
    /// its own fixed point (its members in id order until none changes), and a component is run again when a node it reads outside it
    /// changes. <paramref name="step"/>(i) recomputes node i from what it reads and says whether it changed; <paramref name="readers"/>(i)
    /// the nodes whose step reads node i. A system whose every read is of a callee settles in one pass, callees first.</summary>
    internal void Propagate(int nodes, Func<int, bool> step, Func<int, IEnumerable<int>> readers, Func<int, int>? componentOfExtra = null)
    {
        int nc = Components.Length;
        int Comp(int i) => i < Count ? ComponentOf[i] : componentOfExtra!(i);
        // (the members of each component, the extra nodes after the methods)
        var members = new List<int>[nc];
        for (int c = 0; c < nc; c++) members[c] = new List<int>(Components[c]);
        for (int i = Count; i < nodes; i++) members[Comp(i)].Add(i);
        var queued = new bool[nc];
        var work = new PriorityQueue<int, int>(nc);
        for (int c = 0; c < nc; c++) { queued[c] = true; work.Enqueue(c, c); }
        var changedNodes = new List<int>();
        var mark = new bool[nodes];
        while (work.Count > 0)
        {
            int c = work.Dequeue();
            queued[c] = false;
            var ms = members[c];
            for (bool changed = true; changed;)
            {
                changed = false;
                foreach (int i in ms)
                    if (step(i)) { changed = true; if (!mark[i]) { mark[i] = true; changedNodes.Add(i); } }
            }
            foreach (int i in changedNodes)
            {
                mark[i] = false;
                foreach (int r in readers(i))
                {
                    int d = Comp(r);
                    if (d != c && !queued[d]) { queued[d] = true; work.Enqueue(d, d); }
                }
            }
            changedNodes.Clear();
        }
    }
}

public sealed partial class ProgramSolution
{
    CallGraph? _callGraph;
    readonly object _callGraphGate = new();

    /// <summary>The program's call graph and its components, made once (after the type sets) and shared (CallGraph).</summary>
    internal CallGraph CallGraph
    {
        get
        {
            if (_callGraph != null) return _callGraph;
            lock (_callGraphGate) return _callGraph ??= CallGraph.Build(this);
        }
    }
}
