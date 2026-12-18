using System.Collections.Immutable;

namespace Il2Native.Compiler.Tests.ScalarBaseline;

// A proof of normal completion with no observable effects permits dropping a call whose
// result is unused. Absence of a proof is conservative, including for recursion and loops.
internal sealed class Solution
{
    internal FrozenProgram Program { get; }
    internal ImmutableArray<bool> CanDiscardCall { get; }
    internal ImmutableArray<bool> MayThrow { get; }

    internal ImmutableArray<ImmutableArray<FieldId>> StaticWrites { get; }

    internal ImmutableDictionary<FieldId, long> InitialValues { get; }

    private Solution(FrozenProgram program, bool[] discardable, bool[] mayThrow, ImmutableArray<FieldId>[] writes,
        Dictionary<FieldId, long> initialValues)
    {
        Program = program;
        CanDiscardCall = [.. discardable];
        MayThrow = [.. mayThrow];
        StaticWrites = [.. writes];
        InitialValues = initialValues.ToImmutableDictionary();
    }

    internal static Solution Solve(FrozenProgram program)
    {
        int count = program.Bodies.Length;
        var proven = new bool[count];
        var mayThrow = new bool[count];
        var writes = new ImmutableArray<FieldId>[count];
        var active = new bool[count];
        var initialValues = new Dictionary<FieldId, long>();
        foreach (var component in CallComponents.BottomUp(program))
        {
            // Static field identities need no argument substitution. On these direct
            // edges the least write set is the union over the whole component.
            var fields = new HashSet<FieldId>();
            int first = component[0];
            if (component.Length == 1 && Preinitialize(program.Bodies[first], initialValues))
            {
                proven[first] = true;
                writes[first] = [];
                continue;
            }
            bool safe = component.Length == 1 && Acyclic(program.Bodies[first]);
            bool exceptional = false;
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
                    exceptional |= mayThrow[callee];
                }
                else if (op.Kind is Op.Divide or Op.DivideUnsigned or Op.Remainder or Op.RemainderUnsigned
                    or Op.CheckedAdd or Op.CheckedAddUnsigned or Op.CheckedMultiply or Op.CheckedMultiplyUnsigned
                    or Op.CheckedSubtract or Op.CheckedSubtractUnsigned
                    or Op.CheckedConvert or Op.CheckedConvertUnsignedSource or Op.LoadIndirect or Op.StoreIndirect)
                {
                    exceptional = true;
                    safe = false;
                }
                else if (op.Kind == Op.StackAllocate)
                {
                    // Allocation can exhaust the frame stack even if its result is dropped.
                    safe = false;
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
                mayThrow[id] = exceptional;
                active[id] = false;
            }
        }
        return new(program, proven, mayThrow, writes, initialValues);
    }

    // Commit only after proving the entire body has no calls, reads, exceptional
    // operations or writes outside its own type. No intermediate store is observable.
    private static bool Preinitialize(Template body, Dictionary<FieldId, long> initialValues)
    {
        if (!body.IsInitializer || body.Blocks.Length != 1 || body.Blocks[0].Taken >= 0) return false;
        var constants = new long[body.Operations.Length];
        for (int i = 0; i < constants.Length; i++)
        {
            var op = body.Operations[i];
            switch (op.Kind)
            {
                case Op.Parameter: break; // zero-initialized locals, no arguments
                case Op.Constant: constants[i] = op.Constant; break;
                case Op.Copy: constants[i] = constants[op.Left]; break;
                case Op.Wrap:
                case Op.Extend: constants[i] = unchecked((int)constants[op.Left]); break;
                case Op.ExtendUnsigned: constants[i] = unchecked((uint)constants[op.Left]); break;
                case Op.SignedByte: constants[i] = unchecked((sbyte)constants[op.Left]); break;
                case Op.UnsignedByte: constants[i] = unchecked((byte)constants[op.Left]); break;
                case Op.SignedShort: constants[i] = unchecked((short)constants[op.Left]); break;
                case Op.UnsignedShort: constants[i] = unchecked((ushort)constants[op.Left]); break;
                case Op.StoreStatic when op.Field.Initializer == body.Id: break;
                default: return false;
            }
        }
        foreach (var op in body.Operations)
            if (op.Kind == Op.StoreStatic) initialValues[op.Field.Id] = constants[op.Left];
        return true;
    }

    // Ordinary scalar reads in the absence of initializers have no observable side effects.
    internal static bool Pure(Op op) => op is Op.LoadStatic or Op.Parameter or Op.Constant or Op.Copy or Op.Wrap or Op.Extend
        or Op.FloatDivide or Op.FloatConvert or Op.FloatConvertUnsigned or Op.TruncateSigned or Op.TruncateUnsigned
        or Op.TruncateI8 or Op.TruncateU8 or Op.TruncateI16 or Op.TruncateU16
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
