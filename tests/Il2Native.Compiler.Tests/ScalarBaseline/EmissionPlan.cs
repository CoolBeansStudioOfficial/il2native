using System.Collections.Immutable;

namespace Il2Native.Compiler.Tests.ScalarBaseline;

internal readonly record struct DemandReason(string? Export, Definition Caller, int CallOffset);
internal readonly record struct StaticSlot(StaticField Field, long InitialValue);
internal sealed record BodyJob(Template Body, ImmutableArray<bool> Live, DemandReason Reason,
    ImmutableArray<int> Replacements, bool MayThrow)
{
    internal int Source(int value) => Replacements.IsEmpty ? value : Replacements[value];
}
internal sealed record EmissionPlan(ImmutableArray<Export> Exports, ImmutableArray<BodyJob> Jobs,
    ImmutableArray<StaticSlot> Statics, AddressWidth Width)
{
    internal static EmissionPlan Create(Solution solution)
    {
        var program = solution.Program;
        var jobs = new BodyJob?[program.Bodies.Length];
        var requested = new bool[jobs.Length];
        var fields = new HashSet<FieldId>();
        var queue = new Queue<(int Id, DemandReason Reason)>();
        void Demand(Definition method, DemandReason reason)
        {
            int id = program.MethodIds[method];
            if (requested[id]) return;
            requested[id] = true;
            queue.Enqueue((id, reason));
        }
        foreach (var export in program.Exports) Demand(export.Method, new(export.Name, default, -1));
        while (queue.TryDequeue(out var item))
        {
            var body = program.Bodies[item.Id];
            var replacements = ForwardStaticLoads(body, solution);
            var live = BlockDemand.Compute(body, solution, replacements);
            jobs[item.Id] = new(body, live, item.Reason, replacements, solution.MayThrow[item.Id]);
            for (int i = 0; i < body.Operations.Length; i++)
            {
                var op = body.Operations[i];
                if (live[i] && op.Kind == Op.Call)
                    Demand(op.Callee, new(null, body.Id, op.Offset));
                if (live[i] && op.Kind is Op.LoadStatic or Op.StoreStatic)
                    fields.Add(op.Field.Id);
            }
        }
        return new(program.Exports, [.. jobs.OfType<BodyJob>()],
            [.. program.Statics.Where(field => fields.Contains(field.Id))
                .Select(field => new StaticSlot(field, solution.InitialValues.GetValueOrDefault(field.Id)))], program.Width);
    }

    // Only nonvolatile, non-addressable scalar storage is currently admitted.
    // Stop at CFG joins and invalidate every field an intervening call may write.
    private static ImmutableArray<int> ForwardStaticLoads(Template body, Solution solution)
    {
        if (solution.Program.Statics.IsEmpty) return [];
        int[]? redirects = null;
        var current = new Dictionary<FieldId, int>();
        foreach (var block in body.Blocks)
        {
            current.Clear();
            for (int i = block.First + block.Parameters; i < block.End; i++)
            {
                var op = body.Operations[i];
                switch (op.Kind)
                {
                    case Op.StoreStatic:
                        current[op.Field.Id] = redirects?[op.Left] ?? op.Left;
                        break;
                    case Op.LoadStatic:
                        if (current.TryAdd(op.Field.Id, i)) break;
                        redirects ??= Enumerable.Range(0, body.Operations.Length).ToArray();
                        redirects[i] = current[op.Field.Id];
                        break;
                    case Op.Call when current.Count != 0:
                        int target = solution.Program.MethodIds[op.Callee];
                        foreach (var field in solution.StaticWrites[target]) current.Remove(field);
                        break;
                }
            }
        }
        return redirects == null ? [] : [.. redirects];
    }
}
