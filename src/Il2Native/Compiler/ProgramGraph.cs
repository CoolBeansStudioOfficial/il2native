using System.Collections.Immutable;

namespace Il2Native.Compiler;

// Local to a compilation of one module. Definition IDs are stable across discovery orders.
internal readonly record struct Definition(int Row);
internal enum Op { Argument, Constant, Call, Add, Subtract, Multiply }

// A row defines one i32 SSA value. Operands name earlier rows in the same template.
internal readonly record struct Operation(Op Kind, int Offset, int Left = -1, int Right = -1,
    int Constant = 0, Definition Callee = default);
internal sealed record Template(Definition Id, int Arity, ImmutableArray<Operation> Operations,
    ImmutableArray<int> CallOperands, int Result);
internal sealed record FrozenProgram(Definition Entry, ImmutableArray<Template> Bodies);

internal static class Scan
{
    internal static FrozenProgram From(Definition entry, Func<Definition, Template> import)
    {
        var known = new HashSet<Definition> { entry };
        var pending = new Queue<Definition>();
        var bodies = new List<Template>();
        pending.Enqueue(entry);
        while (pending.TryDequeue(out var id))
        {
            var body = import(id);
            bodies.Add(body);
            foreach (var op in body.Operations)
                if (op.Kind == Op.Call && known.Add(op.Callee))
                    pending.Enqueue(op.Callee);
        }
        bodies.Sort((a, b) => a.Id.Row.CompareTo(b.Id.Row));
        return new(entry, [.. bodies]);
    }
}
