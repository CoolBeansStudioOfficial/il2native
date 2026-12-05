#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using Il2Wasm.IL.Memory;
using Internal.TypeSystem;

// The prototype's dependency source over today's method summaries (docs/design/SHIFT-6.md 4.1): a method's import gives
// its calls (those in blocks the import's constant propagation found executable), the slots it calls, the types it makes
// and the static constructors it may start; a slot's implementations are conditional on the types constructed. No
// whole-program facts yet: the import reads none (piece core adds the cells, piece needs lowering's own dependencies).
namespace Il2Wasm.IL.Reach.Dataflow;

public sealed class MethodSource(IReachHost host) : IDependencySource
{
    static readonly Cell AllConstructed = new('c', "all");
    public int Imports;

    public bool Handles(DepNode n) => n is MethodNode or ConstructedNode or SlotUseNode or InitNode or RootNode;

    public void Dependencies(DepNode n, IFactView facts, IDepSink sink)
    {
        switch (n)
        {
            case MethodNode { Method: var m }:
            {
                Imports++;
                if (host.Import(m)?.Summary is not { } s) return;
                foreach (var c in s.Calls)
                    // (a call target counts once its block is executable under what the import saw; function pointers always)
                    if (!s.CallTargets.Contains(c) || s.Direct.Contains(c) || s.FunctionPointers.Contains(c)) sink.Static(new MethodNode(c), "call");
                foreach (var slot in s.Slots) sink.Static(new SlotUseNode(slot), "callvirt");
                foreach (var t in s.Constructs) sink.Static(new ConstructedNode(t), "new");
                foreach (var t in s.Initializes) sink.Static(new InitNode(t), "static use");
                break;
            }
            case ConstructedNode { Type: var t }:
                sink.Add(AllConstructed, t);
                foreach (var m in host.TypeEdges(t)) sink.Static(new MethodNode(m), "type edge");
                break;
            case SlotUseNode { Slot: var slot }:
                // (the implementations over the types constructed so far; processed again as the set grows)
                foreach (TypeDesc t in facts.Set(AllConstructed))
                    if (host.Resolve(t, slot) is { } impl) sink.Static(new MethodNode(impl), "implementation on " + t);
                break;
            case InitNode { Type: var it }:
                if (it.GetStaticConstructor() is { } cctor) sink.Static(new MethodNode(cctor), "cctor");
                break;
        }
    }

    /// <summary>IL2WASM_DATAFLOW=1 (prototype): the program reached by the engine from the given roots, beside today's
    /// rounds, which still make the module. Prints what it marked and how long it took.</summary>
    public static void Probe(IReachHost host, IEnumerable<MethodDesc> roots)
    {
        var sw = Stopwatch.StartNew();
        var src = new MethodSource(host);
        var e = new Engine([src]);
        foreach (var m in roots) e.Root(new MethodNode(m), "root");
        var r = e.Run();
        var methods = r.NodesOf<MethodNode>().Count();
        Console.Error.WriteLine($"dataflow: {methods} methods, {r.NodesOf<ConstructedNode>().Count()} constructed types, {r.NodesOf<SlotUseNode>().Count()} slots marked; {src.Imports} imports, {e.Processed} processed, {e.Redone} redone; {sw.ElapsedMilliseconds} ms");
        if (Environment.GetEnvironmentVariable("IL2WASM_DATAFLOW_GRAPH") is { Length: > 0 } g)
        {
            using var w = new System.IO.StreamWriter(g);
            r.WriteGraph(w);
        }
    }
}
