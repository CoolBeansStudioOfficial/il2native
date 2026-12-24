using Canopy.Compiler.Plan;
using Canopy.Compiler.Rules;

namespace Canopy.Compiler.Division;

/// <summary>What a plan does with its facts, as far as that decides where they are kept. Rules find it: see <see cref="FactKeeping"/>.</summary>
sealed class FactUses
{
    readonly Dictionary<string, FactUse> uses;
    readonly Dictionary<object, Local> rows;
    readonly Layouts layouts;

    FactUses(bool isSolved, Dictionary<string, FactUse> uses, Dictionary<object, Local> rows, Layouts layouts) => (IsSolved, this.uses, this.rows, this.layouts) = (isSolved, uses, rows, layouts);

    /// <summary>For each plan what it does on the CPU, and on graphics cards.</summary>
    public static IReadOnlyList<(FactUses Cpu, FactUses Cards)> Of(IReadOnlyList<(Pipeline Plan, bool IsSolved)> plans, bool isMerged)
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
        var both = input.ForCards.AddRange([new(false), new(true)]);
        var kept = input.KeptPlan.AddRange([.. plans.Select(p => new KeptPlan(p.IsSolved, isMerged, both))]);
        var parts = plain.Concat(repeats.SelectMany(s => ((Repeat)s.Do).Rules.Select(_ => s))).Concat(solved).ToList();
        input.PlanStepPart.AddRange([.. parts.Select((s, i) => new PlanStepPart(kept[s.Plan], s.Step, owners[i]))]);
        input.PlanCalls.AddRange([.. functions.Select((f, i) => new PlanCalls(kept[f.Plan], owners[parts.Count + i]))]);
        foreach (var (number, (plan, _)) in plans.Index())
        {
            input.PlanFact.AddRange([.. plan.Contents.Tables.Select(t => new PlanFact(kept[number], tables.TableOf(t.Name), plan.Outputs.Contains(t.Name)))]);
            input.PlanCover.AddRange([.. plan.Assumes.Select(t => new PlanCover(kept[number], tables.TableOf(t.Owner), tables.NameOf(t.Column), tables.TableOf(t.Table)))]);
        }

        var words = new Layouts(new Library(typeOf.Values.ToSeq(), tableOf.Values.ToSeq(), Seq<Function>.Empty, Seq<Description>.Empty, Seq<Stage>.Empty));
        input.OneWordType.AddRange([.. tables.Types.Where(t => HasOneWord(words, t.Key)).Select(t => new OneWordType(t.Value))]);
        var result = FactPlacing.Run(input, Device.SingleCore);
        var output = result.Output ?? throw new InvalidOperationException($"Canopy's own rules did not finish: {result.Status} {result.Problem}");
        var uses = output.FactUse.ToLookup(u => (u.In.Index, u.OnCards));
        var rows = output.RowOnce.ToLookup(r => r.In.Index);
        return [.. plans.Select((plan, i) =>
        {
            var own = new Layouts(plan.Plan.Contents);
            var row = rows[i].ToDictionary(r => flat.Parts[r.Solved.Index], r => (Local)flat.Parts[r.Row.Index], ReferenceEqualityComparer.Instance);
            FactUses On(bool cards) => new(plan.IsSolved, uses[(i, cards)].ToDictionary(u => tables.Tables[u.Fact.Index].Name), row, own);
            return (On(false), On(true));
        })];
    }

    /// <summary>Whether the plan is a solution, whose rules are no longer looked at one by one.</summary>
    public bool IsSolved { get; }

    public FactUse Of(string fact) => uses[fact];

    /// <summary>Whether values of a type can be combined in place, because one word orders them.</summary>
    public bool IsReducible(Combining combine, PlanType? type) => IsReducible(layouts, combine, type);

    public static bool IsReducible(Layouts layouts, Combining combine, PlanType? type) => combine switch
    {
        Combining.Sum => true,
        Combining.Any when type is null => true,
        Combining.Any or Combining.All or Combining.Min or Combining.Max => type is not null && HasOneWord(layouts, type),
        _ => false,
    };

    /// <summary>Whether one word orders the values of a type, which are one number.</summary>
    public static bool HasOneWord(Layouts layouts, PlanType type) => type is not OptionalType && layouts.Leaves(type) is [not (Primitive.I64 or Primitive.U64 or Primitive.F32 or Primitive.F64)];

    public bool IsReducible(FactTable fact) => fact.AtMostOnePerRow && fact.Nesting == 0 && IsReducible(fact.Combine, fact.HasValue ? fact.Columns[fact.Keys].Type : null);

    public bool IsDirect(FactTable fact) => uses.TryGetValue(fact.Name, out var use) && use.IsDirect;

    public bool GoesToPlaces(FactTable fact) => uses.TryGetValue(fact.Name, out var use) && use.HasPlaces;

    public bool IsOnlyRule(string fact) => uses.TryGetValue(fact, out var use) && use.IsOfOneRule;

    public bool IsDecidedByRow(FactTable fact) => uses.TryGetValue(fact.Name, out var use) && use.IsByRow;

    /// <summary>The variable that goes through each row of a table once and in order, if there is one.</summary>
    public Local? RowOf(Solved solved) => rows.GetValueOrDefault(solved);
}
