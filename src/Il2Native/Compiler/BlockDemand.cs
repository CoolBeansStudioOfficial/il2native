namespace Il2Native.Compiler;

// A forwarded parameter is used only if some eventual consumer reads it.
// Seed from actual reads, then follow incoming edges back to a fixed point.
internal static class BlockDemand
{
    internal static bool[] Parameters(Template body)
    {
        var used = new bool[body.Operations.Length];
        var incoming = new List<int>?[body.Blocks.Length];
        var pending = new Queue<(int Block, int Slot)>();

        void Read(int b, int value)
        {
            if (body.Operations[value].Kind != Op.Parameter || used[value]) return;
            used[value] = true;
            pending.Enqueue((b, value - body.Blocks[b].First));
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
                if (op.Kind == Op.Constant) continue;
                if (op.Kind == Op.Call)
                {
                    foreach (int arg in body.Operands.AsSpan(op.Left, op.Right)) Read(b, arg);
                    continue;
                }
                Read(b, op.Left);
                if (op.Kind is not (Op.Wrap or Op.Extend or Op.ExtendUnsigned)) Read(b, op.Right);
            }
        }
        while (pending.TryDequeue(out var item))
        {
            if (incoming[item.Block] is not { } predecessors) continue;
            foreach (int b in predecessors)
                Read(b, body.Operands[body.Blocks[b].Frame + item.Slot]);
        }
        return used;
    }
}
