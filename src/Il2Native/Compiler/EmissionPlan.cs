using System.Collections.Immutable;

namespace Il2Native.Compiler;

internal readonly record struct DemandReason(string? Export, Definition Caller, int CallOffset);
internal sealed record BodyJob(Template Body, ImmutableArray<bool> Live, DemandReason Reason);
internal sealed record EmissionPlan(ImmutableArray<Export> Exports, ImmutableArray<BodyJob> Jobs,
    ImmutableArray<StaticField> Statics)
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
            var live = BlockDemand.Compute(body, solution);
            jobs[item.Id] = new(body, live, item.Reason);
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
            [.. program.Statics.Where(field => fields.Contains(field.Id))]);
    }
}
