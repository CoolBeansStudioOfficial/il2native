using System.Collections.Immutable;

namespace Il2Native.Compiler;

// A proof of normal completion with no observable effects permits dropping a call whose
// result is unused. Absence of a proof is conservative, including for recursion and loops.
internal sealed class Solution
{
    internal FrozenProgram Program { get; }
    internal ImmutableArray<bool> CanDiscardCall { get; }

    private Solution(FrozenProgram program, bool[] discardable)
    {
        Program = program;
        CanDiscardCall = [.. discardable];
    }

    internal static Solution Solve(FrozenProgram program)
    {
        int count = program.Bodies.Length;
        var callers = new List<int>?[count];
        var outstanding = new int[count];
        var proven = new bool[count];
        var ready = new Queue<int>();
        for (int i = 0; i < count; i++)
        {
            var body = program.Bodies[i];
            if (!Acyclic(body)) continue;
            bool safe = true;
            foreach (var op in body.Operations)
            {
                if (op.Kind == Op.Call)
                {
                    int callee = program.MethodIds[op.Callee];
                    (callers[callee] ??= []).Add(i);
                    outstanding[i]++;
                }
                else if (!Pure(op.Kind)) safe = false;
            }
            if (!safe) outstanding[i]++;
            if (outstanding[i] == 0) ready.Enqueue(i);
        }

        // Only completed proofs discharge an obligation. A recursive component cannot
        // justify itself, and its callers retain their outstanding edges.
        while (ready.TryDequeue(out int callee))
        {
            proven[callee] = true;
            if (callers[callee] is not { } uses) continue;
            foreach (int caller in uses)
                if (--outstanding[caller] == 0) ready.Enqueue(caller);
        }
        return new(program, proven);
    }

    // Ordinary static reads cannot trigger initialization in this subset. They can be
    // discarded when unused, but never treated as invariant across calls or writes.
    internal static bool Pure(Op op) => op is Op.LoadStatic or Op.Parameter or Op.Constant or Op.Wrap or Op.Extend
        or Op.ExtendUnsigned or Op.Add or Op.Subtract or Op.Multiply or Op.And or Op.Or or Op.Xor
        or Op.ShiftLeft or Op.ShiftRight or Op.ShiftRightUnsigned or Op.Negate or Op.Complement
        or Op.SignedByte or Op.UnsignedByte or Op.SignedShort or Op.UnsignedShort or Op.Equal
        or Op.NotEqual or Op.Less or Op.LessUnsigned or Op.Greater or Op.GreaterUnsigned
        or Op.AtLeast or Op.AtLeastUnsigned or Op.AtMost or Op.AtMostUnsigned;

    private static bool Acyclic(Template body)
    {
        if (body.Blocks.Length == 1) return body.Blocks[0].Taken < 0;
        var incoming = new int[body.Blocks.Length];
        var ready = new Queue<int>();
        void VisitEdges(Block block, bool remove)
        {
            void Visit(int target)
            {
                if (!remove) incoming[target]++;
                else if (--incoming[target] == 0) ready.Enqueue(target);
            }
            if (block.Taken >= 0) Visit(block.Taken);
            if (block.Other >= 0) Visit(block.Other);
            foreach (int target in body.Operands.AsSpan(block.Frame - block.CaseCount, block.CaseCount))
                Visit(target);
        }
        foreach (var block in body.Blocks) VisitEdges(block, false);
        for (int i = 0; i < incoming.Length; i++)
            if (incoming[i] == 0) ready.Enqueue(i);
        int visited = 0;
        while (ready.TryDequeue(out int index))
        {
            visited++;
            VisitEdges(body.Blocks[index], true);
        }
        return visited == body.Blocks.Length;
    }
}
