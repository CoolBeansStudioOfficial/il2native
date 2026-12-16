using System.Collections.Immutable;

namespace Il2Native.Compiler;

// A proof of normal completion with no observable effects permits dropping a call whose
// result is unused. Absence of a proof is conservative, including for recursion and loops.
internal sealed class Solution
{
    internal FrozenProgram Program { get; }
    internal ImmutableArray<bool> CanDiscardCall { get; }

    internal ImmutableArray<ImmutableArray<FieldId>> StaticWrites { get; }

    private Solution(FrozenProgram program, bool[] discardable, ImmutableArray<FieldId>[] writes)
    {
        Program = program;
        CanDiscardCall = [.. discardable];
        StaticWrites = [.. writes];
    }

    internal static Solution Solve(FrozenProgram program)
    {
        int count = program.Bodies.Length;
        var proven = new bool[count];
        var writes = new ImmutableArray<FieldId>[count];
        var active = new bool[count];
        foreach (var component in CallComponents.BottomUp(program))
        {
            // Static field identities need no argument substitution. On these direct
            // edges the least write set is the union over the whole component.
            var fields = new HashSet<FieldId>();
            bool safe = component.Length == 1 && Acyclic(program.Bodies[component[0]]);
            foreach (int id in component) active[id] = true;
            foreach (int id in component)
            foreach (var op in program.Bodies[id].Operations)
            {
                if (op.Kind == Op.Call)
                {
                    int callee = program.MethodIds[op.Callee];
                    if (active[callee]) { safe = false; continue; }
                    if (writes[callee].IsDefault) throw new InvalidOperationException("Unsolved callee");
                    fields.UnionWith(writes[callee]);
                    safe &= proven[callee];
                }
                else if (op.Kind == Op.StoreStatic)
                {
                    fields.Add(op.Field.Id);
                    safe = false;
                }
                else if (!Pure(op.Kind))
                    throw new InvalidOperationException($"Missing effect rule for {op.Kind}");
            }
            var summary = fields.OrderBy(f => f.Module).ThenBy(f => f.Row).ToImmutableArray();
            foreach (int id in component)
            {
                writes[id] = summary;
                proven[id] = safe;
                active[id] = false;
            }
        }
        return new(program, proven, writes);
    }

    // Ordinary scalar reads in the absence of initializers have no observable side effects.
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
