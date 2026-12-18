using System.Collections.Immutable;

namespace Il2Native.Compiler.Tests.ScalarBaseline;

// A forwarded parameter is used only if some eventual consumer reads it.
// Seed from actual reads, then follow incoming edges back to a fixed point.
internal static class BlockDemand
{
    internal static ImmutableArray<bool> Compute(Template body, Solution solution, ImmutableArray<int> replacements)
    {
        var used = new bool[body.Operations.Length];
        var incoming = new List<int>?[body.Blocks.Length];
        var pending = new Queue<(int Block, int Value)>();

        void Read(int b, int value)
        {
            if (!replacements.IsEmpty) value = replacements[value];
            if (used[value]) return;
            used[value] = true;
            pending.Enqueue((b, value));
        }

        for (int b = 0; b < body.Blocks.Length; b++)
        {
            var block = body.Blocks[b];
            if (block.Taken >= 0) (incoming[block.Taken] ??= []).Add(b);
            if (block.Other >= 0) (incoming[block.Other] ??= []).Add(b);
            foreach (int target in body.Operands.AsSpan(block.Frame - block.CaseCount, block.CaseCount))
                (incoming[target] ??= []).Add(b);
            if (block.Value >= 0) Read(b, block.Value);
            for (int i = block.First + block.Parameters; i < block.End; i++)
            {
                var op = body.Operations[i];
                bool discardable = op.Kind == Op.Call
                    ? solution.CanDiscardCall[solution.Program.MethodIds[op.Callee]]
                    : Solution.Pure(op.Kind);
                if (!discardable) Read(b, i);
            }
        }
        while (pending.TryDequeue(out var item))
        {
            var op = body.Operations[item.Value];
            if (op.Kind == Op.Parameter)
            {
                if (incoming[item.Block] is not { } predecessors) continue;
                int slot = item.Value - body.Blocks[item.Block].First;
                foreach (int b in predecessors)
                    Read(b, body.Operands[body.Blocks[b].Frame + slot]);
            }
            else if (op.Kind == Op.Call)
            {
                foreach (int arg in body.Operands.AsSpan(op.Left, op.Right)) Read(item.Block, arg);
            }
            else
            {
                if (op.Left >= 0) Read(item.Block, op.Left);
                if (op.Right >= 0) Read(item.Block, op.Right);
            }
        }
        return [.. used];
    }
}
