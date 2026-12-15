#nullable enable
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Internal.TypeSystem;

// The fixed point's result: the marked nodes and the final facts, read-only. Lowering reads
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
    HashSet<int>? _withdrawn;
    /// <summary>The node is needed at the fixed point: the roots reach it through the nodes' last dependencies (Engine.Live), none
    /// through a withdrawn node.</summary>
    public bool IsLive(DepNode n) { _live ??= _e.Live(_withdrawn); return _live.Contains(_e.IdOf(n)); }
    /// <summary>A marked node found not needed after the fixed point (a plan family the solve did not pick, which the scan declared
    /// before the solve: IlCompiler.WithdrawPlanKeys): neither it nor what only it reaches is live from now on. The facts stay as the
    /// fixed point left them (they hold for a program with more code in it).</summary>
    public void Withdraw(DepNode n)
    {
        int id = _e.IdOf(n);
        if (id < 0) return;
        (_withdrawn ??= []).Add(id);
        _live = null;
    }
    /// <summary>The live nodes, in id order.</summary>
    public IEnumerable<DepNode> LiveNodes { get { _live ??= _e.Live(_withdrawn); var nodes = _e.MarkedNodes; for (int i = 0; i < nodes.Count; i++) if (_live.Contains(i)) yield return nodes[i]; } }

    /// <summary>LiveEdges in parts that any number of threads may walk at once: the roots' (part -1), then the nodes' by id, the
    /// ids [part * size, part * size + size) in part part (<paramref name="size"/> ids each, <see cref="LiveEdgeParts"/> of them).</summary>
    public void LiveEdgesOf(int part, int size, System.Action<DepNode?, DepNode, string> visit)
    {
        var live = _live ?? throw new System.InvalidOperationException("LiveEdgeParts first");
        var nodes = _e.MarkedNodes;
        if (part < 0) { foreach (var (f, t, why) in _e.LiveRootEdges(live)) if (t >= 0) visit(null, nodes[t], why); return; }
        for (int i = part * size, end = System.Math.Min(nodes.Count, i + size); i < end; i++)
            _e.LiveEdgesFrom(live, i, (t, why) => { if (t >= 0) visit(nodes[i], nodes[t], why); });
    }
    /// <summary>The number of node parts of <paramref name="size"/> ids LiveEdgesOf walks (the live set made here, on one thread).</summary>
    public int LiveEdgeParts(int size) { _live ??= _e.Live(_withdrawn); return (_e.MarkedNodes.Count + size - 1) / size; }

    /// <summary>The live edges: the roots' (From null), then each live node's last dependencies whose condition is live.</summary>
    public IEnumerable<(DepNode? From, DepNode To, string Reason)> LiveEdges
    {
        get
        {
            _live ??= _e.Live(_withdrawn);
            var nodes = _e.MarkedNodes;
            foreach (var (f, t, why) in _e.LiveEdges(_live)) if (t >= 0) yield return (f < 0 ? null : nodes[f], nodes[t], why);
        }
    }

    /// <summary>A marked instance method whose `this` is Top at the fixed point: no way in passes a receiver, so its body cannot
    /// run and was not imported. Lowering lowers it as a trap that declares nothing.</summary>
    public bool NoReceiver(MethodDesc m) => IsMarked(new MethodNode(m)) && MethodSource.NoReceiver(m, this);

    /// <summary>The nodes the check found not monotone (IL2NATIVE_DATAFLOW_CHECK=log), in the order found.</summary>
    public IReadOnlyList<string> NotMonotone => _e.ViolationsOf;
    /// <summary>The value or type contributions the check accepted rising downstream of a lost replacement.</summary>
    public int ValueRises => _e.ValueRises;

    /// <summary>A node's id (its first-mark order), or -1.</summary>
    public int IdOf(DepNode n) => _e.IdOf(n);

    /// <summary>The reads the node's last processing made, in order, with their answers (none when the engine kept no reads:
    /// EngineOptions.KeepReads off and no check).</summary>
    public IReadOnlyList<FactRead> Reads(DepNode n) => _e.ReadsOf(n);

    /// <summary>The summary the last import of the method made, or null: not imported.</summary>
    public Il2Native.IL.Memory.MethodSummary? Summary(MethodDesc m)
    {
        foreach (var s in _e.Sources) if (s is ISummarySource ss && ss.Summary(m) is { } sum) return sum;
        return null;
    }

    /// <summary>Every node, every edge with its reason (IL2NATIVE_DATAFLOW_GRAPH: tools/size-keep.mjs reads it).</summary>
    public void WriteGraph(TextWriter w) => GraphWriter.Write(_e, w);
}
