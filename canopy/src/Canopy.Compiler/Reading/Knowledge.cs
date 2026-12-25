using Canopy.Compiler.Plan;
using Canopy.Compiler.Rules;

namespace Canopy.Compiler.Reading;

/// <summary>Puts into a plan what is known about its tables. Rules find it: see <see cref="Claiming"/>.</summary>
static class Knowledge
{
    /// <param name="assumes">What a solved plan takes for granted.</param>
    public static Library Of(Library plan, IReadOnlyList<Tiling> assumes)
    {
        if (!plan.Tables.Any(t => t is FactTable)) return plan with { Knows = Seq<Plan.Known>.Empty };
        var input = new KnownFinding.Input();
        var tableOf = plan.Tables.ToDictionary(t => t.Name);
        tableOf.TryAdd(Model.Bytes.Name, Model.Bytes);
        var typeOf = plan.Types.ToDictionary(t => t.Name);
        var tables = new FlatTables(input.Bytes, input.Name, input.Typed, input.Field, input.Declared, name => tableOf[name], name => typeOf.GetValueOrDefault(name));
        foreach (var table in plan.Tables) tables.LearnTable(table.Name);
        foreach (var tiling in assumes)
        {
            tables.LearnTable(tiling.Owner);
            tables.LearnTable(tiling.Table);
        }

        // The rules come first among all owners, with those of each repeat together, and then the solutions.
        var steps = plan.Stages.SelectMany(s => s.Steps).Select((step, i) => (Step: 2 * i + 1, Do: step)).ToList();
        var (repeats, plain, solved) = (steps.Where(s => s.Do is Repeat).ToList(), steps.Where(s => s.Do is RunRule).ToList(), steps.Where(s => s.Do is Solved).ToList());
        _ = new Flat(
            tables, (input.Node, input.Inside, input.Together, input.Owner), [([.. plain.Select(s => ((RunRule)s.Do).Rule)], false), .. repeats.Select(s => ((IReadOnlyList<Rule>)((Repeat)s.Do).Rules, true))],
            [.. solved.Select(s => s.Do)], null, out var owners);
        var kept = input.KeptPlan.AddRange([new KeptPlan(solved.Count > 0, true, input.ForTarget.AddRange([]))]);
        var parts = plain.Concat(repeats.SelectMany(s => ((Repeat)s.Do).Rules.Select(_ => s))).Concat(solved).ToList();
        input.PlanStepPart.AddRange([.. parts.Select((s, i) => new PlanStepPart(kept[0], s.Step, owners[i]))]);
        input.PlanCover.AddRange([.. assumes.Select(t => new PlanCover(kept[0], tables.TableOf(t.Owner), tables.NameOf(t.Column), tables.TableOf(t.Table)))]);
        var result = OwnRules.Finish(options => KnownFinding.Run(input, Device.SingleCore, options));
        var output = result.Output ?? throw new InvalidOperationException($"Canopy's own rules did not finish: {result.Status} {result.Problem}");
        var known = output.KnownOf.Select(k => (Table: tables.Tables[k.Table.Index].Name, k.Kind, k.First, k.Count))
            .OrderBy(k => k.Table, StringComparer.Ordinal).ThenBy(k => k.Kind).ThenBy(k => k.First).ThenBy(k => k.Count);
        return plan with { Knows = known.Select(k => new Plan.Known(k.Table, k.Kind, Enumerable.Range(k.First, k.Count).ToSeq())).ToSeq() };
    }
}
