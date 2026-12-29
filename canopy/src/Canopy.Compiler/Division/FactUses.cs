using Canopy.Compiler.Plan;
using Canopy.Compiler.Rules;

namespace Canopy.Compiler.Division;

/// <summary>What a plan does with its facts, as far as that decides where they are kept. Rules find it: see <see cref="FactKeeping"/>.</summary>
sealed class FactUses
{
    readonly Dictionary<string, FactUse> uses;
    readonly Dictionary<object, Local> rows;
    readonly Layouts layouts;
    readonly IReadOnlySet<string> inPlace;

    FactUses(bool isSolved, Dictionary<string, FactUse> uses, Dictionary<object, Local> rows, Layouts layouts, IReadOnlySet<string> inPlace) =>
        (IsSolved, this.uses, this.rows, this.layouts, this.inPlace) = (isSolved, uses, rows, layouts, inPlace);

    /// <summary>For each plan what it does on each target.</summary>
    public static IReadOnlyList<IReadOnlyDictionary<Target, FactUses>> Of(IReadOnlyList<(Pipeline Plan, bool IsSolved)> plans, bool isMerged)
    {
        if (plans.Count == 0) return [];
        var input = new FactPlacing.Input();
        var (tableOf, typeOf) = (new Dictionary<string, TableDeclaration>(), new Dictionary<string, TypeDeclaration>());
        foreach (var (plan, _) in plans)
        {
            foreach (var table in plan.Contents.Tables) tableOf.TryAdd(table.Name, table);
            foreach (var type in plan.Contents.Types) typeOf.TryAdd(type.Name, type);
        }

        tableOf.TryAdd(Reading.Model.Bytes.Name, Reading.Model.Bytes);
        var tables = new FlatTables(input.Bytes, input.Name, input.Typed, input.Field, input.Declared, name => tableOf[name], name => typeOf.GetValueOrDefault(name));
        foreach (var name in plans.SelectMany(p => p.Plan.Contents.Tables.Select(t => t.Name).Concat(p.Plan.Outputs))) tables.LearnTable(name);
        foreach (var tiling in plans.SelectMany(p => p.Plan.Assumes))
        {
            tables.LearnTable(tiling.Owner);
            tables.LearnTable(tiling.Table);
        }

        // The rules come first among all owners, with those of each repeat together, and then the solutions and the row functions.
        var steps = plans.SelectMany((p, i) => PlanDivision.StepsOf(p.Plan).Select(s => (Plan: i, Step: 2 * s.Number + 1, Do: s.Step))).ToList();
        var (repeats, plain, solved) = (steps.Where(s => s.Do is Repeat).ToList(), steps.Where(s => s.Do is RunRule).ToList(), steps.Where(s => s.Do is Solved).ToList());
        var functions = plans.SelectMany((p, i) => p.Plan.Contents.Functions.Concat<RowFunction>(p.Plan.Contents.Descriptions).Select(f => (Plan: i, Function: f))).ToList();
        var flat = new Flat(
            tables, (input.Node, input.Inside, input.Together, input.Owner), [([.. plain.Select(s => ((RunRule)s.Do).Rule)], false), .. repeats.Select(s => ((IReadOnlyList<Rule>)((Repeat)s.Do).Rules, true))],
            [.. solved.Select(s => s.Do), .. functions.Select(f => f.Function)], null, out var owners);
        var targets = input.ForTarget.AddRange([.. Enum.GetValues<Target>().Select(t => new ForTarget(t))]);
        var kept = input.KeptPlan.AddRange([.. plans.Select(p => new KeptPlan(p.IsSolved, isMerged, targets))]);
        var parts = plain.Concat(repeats.SelectMany(s => ((Repeat)s.Do).Rules.Select(_ => s))).Concat(solved).ToList();
        input.PlanStepPart.AddRange([.. parts.Select((s, i) => new PlanStepPart(kept[s.Plan], s.Step, owners[i]))]);
        input.PlanCalls.AddRange([.. functions.Select((f, i) => new PlanCalls(kept[f.Plan], owners[parts.Count + i]))]);
        foreach (var (number, (plan, _)) in plans.Index())
        {
            input.PlanFact.AddRange([.. plan.Contents.Tables.Select(t => new PlanFact(kept[number], tables.TableOf(t.Name), plan.Outputs.Contains(t.Name)))]);
            input.PlanKnown.AddRange([.. plan.Contents.Knows.Select(k => new PlanKnown(kept[number], tables.TableOf(k.Table), k.Kind, k.Columns[0], k.Columns.Count))]);
            input.PlanCover.AddRange([.. plan.Assumes.Select(t => new PlanCover(kept[number], tables.TableOf(t.Owner), tables.NameOf(t.Column), tables.TableOf(t.Table)))]);
        }

        var words = new Layouts(new Library(typeOf.Values.ToSeq(), tableOf.Values.ToSeq(), Seq<Function>.Empty, Seq<Description>.Empty, Seq<Stage>.Empty, Seq<Known>.Empty));
        var result = OwnRules.Finish(options => FactPlacing.Run(input, Device.SingleCore, options));
        var output = result.Output ?? throw new InvalidOperationException($"Canopy's own rules did not finish: {result.Status} {result.Problem}");
        var uses = output.FactUse.ToLookup(u => (u.In.Index, u.On));
        var rows = output.RowOnce.ToLookup(r => r.In.Index);
        var numbers = functions.Select((f, i) => (f, Owner: owners[parts.Count + i].Index)).ToDictionary(f => f.Owner, f => f.f);
        var computed = output.ComputedInPlace.Where(c => numbers.ContainsKey(c.Function.Index)).ToLookup(c => (numbers[c.Function.Index].Plan, c.On), c => numbers[c.Function.Index].Function.Name);
        return [.. plans.Select((plan, i) =>
        {
            var own = new Layouts(plan.Plan.Contents);
            var row = rows[i].ToDictionary(r => flat.Parts[r.Solved.Index], r => (Local)flat.Parts[r.Row.Index], ReferenceEqualityComparer.Instance);
            FactUses On(Target target) => new(plan.IsSolved, uses[(i, target)].ToDictionary(u => tables.Tables[u.Fact.Index].Name), row, own, computed[(i, target)].ToHashSet());
            return (IReadOnlyDictionary<Target, FactUses>)Enum.GetValues<Target>().ToDictionary(t => t, On);
        })];
    }

    /// <summary>Whether the plan is a solution, whose rules are no longer looked at one by one.</summary>
    public bool IsSolved { get; }

    public FactUse Of(string fact) => uses[fact];

    /// <summary>The row functions that kernels compute in place. Others are called.</summary>
    public IReadOnlySet<string> InPlace => inPlace;

    public bool IsDirect(FactTable fact) => uses.TryGetValue(fact.Name, out var use) && use.IsDirect;

    public bool GoesToPlaces(FactTable fact) => uses.TryGetValue(fact.Name, out var use) && use.HasPlaces;

    public bool IsOnlyRule(string fact) => uses.TryGetValue(fact, out var use) && use.IsOfOneRule;

    public bool IsDecidedByRow(FactTable fact) => uses.TryGetValue(fact.Name, out var use) && use.IsByRow;

    /// <summary>The variable that goes through each row of a table once and in order, if there is one.</summary>
    public Local? RowOf(Solved solved) => rows.GetValueOrDefault(solved);
}
