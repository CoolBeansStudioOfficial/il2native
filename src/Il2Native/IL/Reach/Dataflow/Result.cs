#nullable enable
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Internal.TypeSystem;

// The fixed point's result (docs/design/SHIFT-6.md 3.3): the marked nodes and the final facts, read-only. Lowering reads
// facts only through it (an IFactView), and lowers the import the fixed point last made (Summary).
namespace Il2Native.IL.Reach.Dataflow;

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
        // a loop, not OfType: no LINQ in src/Il2Native/IL (LinqChecks, lead 212200); as lazy as OfType, in the same order
        foreach (var n in _e.MarkedNodes) if (n is T t) yield return t;
    }
    HashSet<int>? _live;
    /// <summary>The node is needed at the fixed point: the roots reach it through the nodes' last dependencies (Engine.Live).</summary>
    public bool IsLive(DepNode n) { _live ??= _e.Live(); return _live.Contains(_e.IdOf(n)); }
    /// <summary>The live nodes, in id order.</summary>
    public IEnumerable<DepNode> LiveNodes { get { _live ??= _e.Live(); var nodes = _e.MarkedNodes; for (int i = 0; i < nodes.Count; i++) if (_live.Contains(i)) yield return nodes[i]; } }

    /// <summary>The live edges: the roots' (From null), then each live node's last dependencies whose condition is live.</summary>
    public IEnumerable<(DepNode? From, DepNode To, string Reason)> LiveEdges
    {
        get
        {
            _live ??= _e.Live();
            var nodes = _e.MarkedNodes;
            foreach (var (f, t, why) in _e.LiveEdges(_live)) if (t >= 0) yield return (f < 0 ? null : nodes[f], nodes[t], why);
        }
    }

    /// <summary>A marked instance method whose `this` is Top at the fixed point: no way in passes a receiver, so its body cannot
    /// run and was not imported. Lowering lowers it as a trap that declares nothing (DECISION shift-6-core 00:48).</summary>
    public bool NoReceiver(MethodDesc m) => IsMarked(new MethodNode(m)) && MethodSource.NoReceiver(m, this);

    /// <summary>The nodes the check found not monotone (IL2NATIVE_DATAFLOW_CHECK=log), in the order found.</summary>
    public IReadOnlyList<string> NotMonotone => _e.ViolationsOf;
    /// <summary>The value or type contributions the check accepted rising downstream of a lost replacement (SHIFT-6.md 2.2).</summary>
    public int ValueRises => _e.ValueRises;

    /// <summary>A node's id (its first-mark order), or -1.</summary>
    public int IdOf(DepNode n) => _e.IdOf(n);

    /// <summary>The reads the node's last processing made, in order, with their answers (SHIFT-6.md 3.7).</summary>
    public IReadOnlyList<FactRead> Reads(DepNode n) => _e.ReadsOf(n);

    /// <summary>The summary the last import of the method made (or the import cache's), or null: not imported.</summary>
    public Il2Native.IL.Memory.MethodSummary? Summary(MethodDesc m)
    {
        foreach (var s in _e.Sources) if (s is ISummarySource ss && ss.Summary(m) is { } sum) return sum;
        return null;
    }

    /// <summary>Every node, every edge with its reason (IL2NATIVE_DATAFLOW_GRAPH: tools/size-keep.mjs reads it).</summary>
    public void WriteGraph(TextWriter w) => GraphWriter.Write(_e, w);
}
