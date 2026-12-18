using System.Collections.Immutable;

namespace Il2Native.Compiler.Tests.ScalarBaseline;

// Iterative Kosaraju traversal with reverse edges first, so every external callee
// has a published summary by the time its caller's component is visited.
internal static class CallComponents
{
    internal static IEnumerable<ImmutableArray<int>> BottomUp(FrozenProgram program)
    {
        int count = program.Bodies.Length;
        var callers = new List<int>?[count];
        var callees = new List<int>?[count];
        for (int i = 0; i < count; i++)
        foreach (var op in program.Bodies[i].Operations)
        {
            if (op.Kind != Op.Call) continue;
            int target = program.MethodIds[op.Callee];
            (callers[target] ??= []).Add(i);
            (callees[i] ??= []).Add(target);
        }

        var seen = new bool[count];
        var stack = new Stack<int>();
        var order = new Stack<int>();
        for (int i = 0; i < count; i++)
        {
            if (seen[i]) continue;
            stack.Push(i);
            while (stack.TryPop(out int node))
            {
                if (node < 0) { order.Push(~node); continue; }
                if (seen[node]) continue;
                seen[node] = true;
                stack.Push(~node);
                if (callers[node] is { } edges)
                    foreach (int caller in edges) stack.Push(caller);
            }
        }

        Array.Clear(seen);
        while (order.TryPop(out int first))
        {
            if (seen[first]) continue;
            var members = ImmutableArray.CreateBuilder<int>();
            stack.Push(first);
            while (stack.TryPop(out int node))
            {
                if (seen[node]) continue;
                seen[node] = true;
                members.Add(node);
                if (callees[node] is { } edges)
                    foreach (int callee in edges) stack.Push(callee);
            }
            yield return members.ToImmutable();
        }
    }
}
