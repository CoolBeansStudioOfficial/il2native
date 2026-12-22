using Canopy;
using Canopy.Examples.Calls;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace CanopyTests;

/// <summary>Roslyn's call graph with everything it refers to, as inputs of pipelines, and solved one step at a time.</summary>
sealed class CallGraphRuns
{
    readonly CallGraph graph;

    public CallGraphRuns()
    {
        graph = CallGraph.Read(
            [typeof(CSharpCompilation).Assembly.Location, typeof(Compilation).Assembly.Location],
            AppContext.BaseDirectory, System.Runtime.InteropServices.RuntimeEnvironment.GetRuntimeDirectory());
    }

    public int Methods => graph.Methods.Count;

    public int Parameters => graph.IsKept.Count;

    public string Size =>
        $"{graph.Methods.Count:N0} methods, {graph.Bases.Count:N0} types, {graph.Calls.Count:N0} calls, {graph.VirtualCalls.Count:N0} calls of slots, "
        + $"{graph.Overrides.Count:N0} overrides, {graph.IsKept.Count:N0} parameters, {graph.Passes.Count:N0} arguments";

    /// <param name="copies">How many times the whole graph is in the input, each copy by itself.</param>
    public Reachable.Input Reachable(int copies = 1)
    {
        var input = new Reachable.Input();
        for (var copy = 0; copy < copies; copy++)
        {
            var types = input.Class.Reserve(graph.Bases.Count);
            for (var i = 0; i < graph.Bases.Count; i++) input.Class[types[i]] = new(types.At(graph.Bases[i]));
            var methods = input.Code.Reserve(graph.Methods.Count);
            for (var i = 0; i < graph.Methods.Count; i++) input.Code[methods[i]] = new(i);
            input.Entry.AddRange([.. graph.Roots.Select(r => new Entry(methods[r]))]);
            input.DirectCall.AddRange([.. graph.Calls.Select(c => new DirectCall(methods[c.Caller], methods[c.Target]))]);
            input.SlotCall.AddRange([.. graph.VirtualCalls.Select(c => new SlotCall(methods[c.Caller], methods[c.Slot]))]);
            input.Creation.AddRange([.. graph.News.Select(c => new Creation(methods[c.Caller], types[c.Type]))]);
            input.Override.AddRange([.. graph.Overrides.Select(o => new Override(methods[o.Slot], types[o.Type], methods[o.Target]))]);
        }

        return input;
    }

    public OwnedInRounds.Input InRounds(int copies = 1)
    {
        var input = new OwnedInRounds.Input();
        for (var copy = 0; copy < copies; copy++) Fill(input.Parameter, input.Pass);
        return input;
    }

    public OwnedByTree.Input ByTree(int copies = 1)
    {
        var input = new OwnedByTree.Input();
        for (var copy = 0; copy < copies; copy++) Fill(input.Parameter, input.Pass);
        return input;
    }

    public OwnedByGroup.Input ByGroup(int copies = 1)
    {
        var input = new OwnedByGroup.Input();
        for (var copy = 0; copy < copies; copy++) Fill(input.Parameter, input.Pass);
        return input;
    }

    /// <summary>One chain of calls through every parameter, of which only the last keeps what it is given.</summary>
    public static OwnedByTree.Input Chain(int length)
    {
        var input = new OwnedByTree.Input();
        var all = input.Parameter.AddRange([.. Enumerable.Range(0, length).Select(i => new Parameter(i == length - 1))]);
        input.Pass.AddRange([.. Enumerable.Range(0, length - 1).Select(i => new Pass(all[i], all[i + 1], 1))]);
        return input;
    }

    void Fill(TableBuilder<Parameter> parameters, TableBuilder<Pass> passes)
    {
        var all = parameters.AddRange([.. graph.IsKept.Select(k => new Parameter(k))]);
        passes.AddRange([.. graph.Passes.Select(p => new Pass(all[p.From], all[p.To], p.To - p.From))]);
    }

    /// <summary>What can run, found by going through a list of what is new.</summary>
    public (int[] Reached, int[] Called, int[] Made) Reach()
    {
        var (reached, called, made) = (new SortedSet<int>(), new SortedSet<int>(), new SortedSet<int>());
        var pending = new Stack<int>();
        var calls = graph.Calls.ToLookup(c => c.Caller, c => c.Target);
        var slots = graph.VirtualCalls.ToLookup(c => c.Caller, c => c.Slot);
        var news = graph.News.ToLookup(c => c.Caller, c => c.Type);
        var bySlot = graph.Overrides.ToLookup(o => o.Slot);
        var byType = graph.Overrides.ToLookup(o => o.Type);
        foreach (var root in graph.Roots) Reach(root);
        while (pending.TryPop(out var method))
        {
            foreach (var target in calls[method]) Reach(target);
            foreach (var slot in slots[method])
                if (called.Add(slot))
                    foreach (var o in bySlot[slot])
                        if (made.Contains(o.Type))
                            Reach(o.Target);
            foreach (var created in news[method])
                for (var type = created; type >= 0 && made.Add(type); type = graph.Bases[type])
                    foreach (var o in byType[type])
                        if (called.Contains(o.Slot))
                            Reach(o.Target);
        }

        return ([.. reached], [.. called], [.. made]);

        void Reach(int method)
        {
            if (reached.Add(method)) pending.Push(method);
        }
    }

    /// <summary>Which parameters own what they get, found the same way.</summary>
    public int[] Own()
    {
        var givers = graph.Passes.ToLookup(p => p.To, p => p.From);
        var owned = new SortedSet<int>(Enumerable.Range(0, graph.IsKept.Count).Where(p => graph.IsKept[p]));
        var pending = new Stack<int>(owned);
        while (pending.TryPop(out var parameter))
            foreach (var giver in givers[parameter])
                if (owned.Add(giver))
                    pending.Push(giver);
        return [.. owned];
    }
}
