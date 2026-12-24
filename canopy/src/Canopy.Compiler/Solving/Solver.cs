using Canopy.Compiler.Checks;
using Canopy.Compiler.Plan;
using Canopy.Compiler.Rules;

namespace Canopy.Compiler.Solving;

/// <summary>
/// Solves the rules of a pipeline, as one system of equations over its facts, into the general form. The result is a
/// pipeline with the same outputs. Facts that only passed between rules are gone, and rules over the same rows are one.
/// </summary>
sealed class Solver
{
    /// <summary>The name of a solution's only stage. C# has no type with such a name.</summary>
    public const string StageName = "(solved)";

    /// <summary>A step of the pipeline: a rule in the general form, or one that cannot have it.</summary>
    sealed class Step(PlanStep plan, General? general)
    {
        public PlanStep Plan { get; set; } = plan;

        public General? General { get; set; } = general;

        /// <summary>Whether it is a repeat that finds no values, so that others may see what it has found so far.</summary>
        public bool MayShare { get; init; }

        public int Level { get; set; }
    }

    readonly Pipeline plan;
    readonly Dictionary<string, TableDeclaration> tables;
    readonly Dictionary<string, RowFunction> functions;
    readonly IReadOnlyList<Tiling> assumed;
    List<Step> steps;

    /// <summary>Facts that a rule reads although it could compute them itself.</summary>
    readonly HashSet<(string Rule, string Fact)> kept;

    /// <summary>What was put into rules in place of facts and looks at memory more than once.</summary>
    readonly HashSet<(string Rule, string Fact)> replaced = [];

    /// <summary>What of that is finished before the pass that the rule is in.</summary>
    IReadOnlyList<(string Rule, string Fact)> atHand = [];

    /// <param name="shortest">The steps of the plan without what they do not need.</param>
    Solver(Pipeline plan, IReadOnlyList<PlanStep> shortest, General.Finding found, HashSet<(string, string)> kept)
    {
        (this.plan, this.kept) = (plan, kept);
        tables = plan.Contents.Tables.ToDictionary(t => t.Name);
        functions = plan.Contents.Functions.Concat<RowFunction>(plan.Contents.Descriptions).ToDictionary(f => f.Name);
        var (rules, repeats) = (0, 0);
        steps = [.. shortest.Select(step => step is RunRule run ? new Step(step, found.Others.Contains(rules++) ? null : General.From(run.Rule, name => tables[name])) : new Step(step, null) { MayShare = !found.WithValues.Contains(repeats++) })];
        assumed = found.Tilings;
    }

    public static Pipeline Solve(Pipeline plan)
    {
        var shortest = Shortest.Of(plan.Contents, plan.Outputs);
        var found = General.Find([.. shortest.OfType<RunRule>().Select(s => s.Rule)], [.. shortest.OfType<Repeat>()], plan.Contents);
        var (solver, solved) = Solve([]);

        // Computing a fact again joins the pass that makes it with the one that uses it. Where they are apart all the same, and it
        // is stored for others anyway, reading it is less.
        HashSet<(string, string)> stored = [.. solver.atHand];
        if (stored.Count == 0) return solved;
        var reading = Solve(stored).Solved;
        return StepsOf(reading) <= StepsOf(solved) ? reading : solved;

        (Solver Solver, Pipeline Solved) Solve(HashSet<(string, string)> kept)
        {
            var solver = new Solver(plan, shortest, found, kept);
            solver.Tile();
            solver.Eliminate();
            solver.PassThrough();
            solver.Share();
            return (solver, solver.Combined());
        }

        static int StepsOf(Pipeline plan) => plan.Contents.Stages.Sum(s => s.Steps.Count);
    }

    // What steps read and produce.

    static IEnumerable<Rule> RulesOf(PlanStep step) => step switch
    {
        Repeat repeat => repeat.Rules,
        RunRule run => [run.Rule],
        _ => [],
    };

    static IEnumerable<object> PartsOf(Step step) =>
        step.General is { } general ? [general.Rows, .. general.Parts, general.Condition, general.Output] : RulesOf(step.Plan).SelectMany(r => new object[] { r.Rows, r.Output });

    IEnumerable<string> Produces(Step step) =>
        (step.General is { } general ? [general.Output] : RulesOf(step.Plan).Select(r => r.Output)).OfType<Emit>().Select(e => e.Fact).Distinct();

    IEnumerable<string> Reads(Step step) => PartsOf(step).SelectMany(p => Dependencies.TablesReadBy(p, f => functions[f], t => tables[t])).Distinct();

    // Rows.

    /// <summary>Lets rules that go through a whole table do so along the ranges that cover it.</summary>
    void Tile()
    {
        foreach (var tiling in assumed)
            foreach (var general in steps.Select(s => s.General).OfType<General>().Where(g => g.Rows is Scan scan && scan.Table == tiling.Table))
            {
                var owner = new Numbers([general.Rows, .. general.Parts, general.Condition, general.Output]).New(new RefType(tiling.Owner));
                var column = tables[tiling.Owner].Columns.First(c => c.Name == tiling.Column);
                general.Rows = new Expand(new Scan(tiling.Owner, owner), new ColumnOf(column.Type, owner, tiling.Owner, tiling.Column), ((Scan)general.Rows).Row);
            }
    }

    Tiling? TilingOf(Expand along) =>
        along is { Input: Scan owner, Range: ColumnOf { Row: Local row, Type: RangeType { Table: var rows } } column } && row.Equals(owner.Row) && tables[owner.Table] is InputTable && tables[rows] is InputTable
            ? new(owner.Table, column.Name, rows)
            : null;

    /// <summary>The variable that goes through each row of a table once and in order, and the table, if there is one.</summary>
    (Local Row, string Table)? Whole(Relation rows) => rows switch
    {
        Scan scan => (scan.Row, scan.Table),
        Expand expand when TilingOf(expand) is { } tiling && assumed.Contains(tiling) => (expand.Row, tiling.Table),
        _ => null,
    };

    // Elimination.

    /// <summary>Lets rules compute the facts that they read, and leaves out the facts that no one needs then.</summary>
    void Eliminate()
    {
        var general = steps.Where(s => s.General is not null).ToList();
        var others = steps.Where(s => s.General is null).ToList();
        HashSet<string> madeOtherwise = [.. others.SelectMany(Produces)];

        // What functions read is read by whoever calls them.
        HashSet<string> needed = [.. plan.Outputs, .. others.SelectMany(Reads), .. others.SelectMany(PartsOf).SelectMany(RowsNamedBy),
            .. general.SelectMany(PartsOf).SelectMany(p => Dependencies.FunctionsCalledBy(p, f => functions[f])).Distinct().SelectMany(f => Dependencies.TablesReadBy(functions[f], g => functions[g], t => tables[t]))];
        var result = Passes.Eliminate([.. general.Select(s => s.General!)], plan.Contents, Whole, madeOtherwise, needed, kept);
        replaced.UnionWith(result.Often);
        for (var i = 0; i < general.Count; i++) general[i].General = result.Rules[i];
        steps = [.. steps.Where(s => s.General is not null || others.Contains(s))];
    }

    /// <summary>The facts whose rows themselves are used, which must then exist.</summary>
    static IEnumerable<string> RowsNamedBy(object part) =>
        Nodes.All(part).OfType<Expr>().Select(e => ((e.Type is OptionalType optional ? optional.Of : e.Type) as RefType)?.Table).OfType<string>().Distinct();

    /// <summary>Lets repeats go over the rows that facts are made from, and not over the facts. See <see cref="Bypassing"/>.</summary>
    void PassThrough()
    {
        var repeats = steps.Select(s => s.Plan).OfType<Repeat>().ToList();
        if (repeats.Count == 0) return;
        var (types, others) = (plan.Contents.Types.ToDictionary(t => t.Name), steps.Where(s => s.Plan is not Repeat).ToList());
        var made = others.SelectMany(s => Produces(s).Select(f => (Fact: f, IsPlain: s.General is { Carries: false }))).ToList();
        var needed = plan.Outputs.Concat(others.SelectMany(Reads)).Concat(others.SelectMany(PartsOf).SelectMany(RowsNamedBy)).Distinct().Where(t => tables[t] is FactTable).ToList();
        var input = new FactBypassing.Input();
        var names = new FlatTables(input.Bytes, input.Name, input.Typed, input.Field, input.Declared, name => tables[name], name => types.GetValueOrDefault(name));
        foreach (var fact in made.Select(m => m.Fact).Concat(needed)) names.LearnTable(fact);
        _ = new Flat(names, (input.Node, input.Inside, input.Together, input.Owner), [.. repeats.Select(r => ((IReadOnlyList<Rule>)r.Rules, true))], [], name => functions[name], out _);
        input.MadeOutside.AddRange([.. made.Select(m => new MadeOutside(names.TableOf(m.Fact), m.IsPlain))]);
        input.NeededOutside.AddRange([.. needed.Select(f => new NeededOutside(names.TableOf(f)))]);
        var result = FactBypassing.Run(input, Device.SingleCore);
        var output = result.Output ?? throw new InvalidOperationException($"Canopy's own rules did not finish: {result.Status} {result.Problem}");
        foreach (var fact in output.IsBypassed.Select(f => (FactTable)names.Tables[f.Fact.Index]))
        {
            var producers = steps.Where(s => Produces(s).Contains(fact.Name)).ToList();
            foreach (var step in steps)
                if (step.Plan is Repeat repeat) step.Plan = repeat with { Rules = repeat.Rules.SelectMany(rule => producers.Select(p => Through(fact, rule, p.General!)).Distinct()).ToSeq() };
            steps = [.. steps.Except(producers)];
        }
    }

    /// <summary>A rule that goes over what one rule makes a fact from, and not over the fact.</summary>
    static Rule Through(FactTable fact, Rule rule, General general)
    {
        if (Nodes.All(rule).OfType<Scan>().FirstOrDefault(s => s.Table == fact.Name) is not { } scan) return rule;
        var numbers = new Numbers(rule);
        var from = general.Renamed(numbers);
        var rows = from.Parts.Cast<Named>().Aggregate(from.Rows, (r, named) => new Let(r, named.Variable, named.Value));
        if (!from.Condition.Equals(General.True)) rows = new Filter(rows, from.Condition);
        var columns = new Dictionary<string, Expr>();
        for (var i = 0; i < fact.Columns.Count; i++)
        {
            var column = numbers.New(fact.Columns[i].Type);
            columns.Add(fact.Columns[i].Name, column);
            rows = new Let(rows, column, ((Emit)from.Output).Columns[i]);
        }

        return Nodes.Rewrite(rule, node => node is ColumnOf column && column.Row.Equals(scan.Row) ? columns[column.Name] : node.Equals(scan) ? rows : node);
    }

    // Repeats.

    /// <summary>Lets repeats grow together, and puts every step after those that it needs. See <see cref="RoundSharing"/>.</summary>
    void Share()
    {
        var sharing = steps.Index().Where(s => s.Item.MayShare).ToList();
        if (sharing.Count < 2) return;
        var pairs = sharing.SelectMany(one => sharing.Where(other => other.Index > one.Index).Select(other => (One: one.Index, Other: other.Index))).ToList();
        var types = plan.Contents.Types.ToDictionary(t => t.Name);
        var input = new RepeatSharing.Input();
        var flat = new Flat(
            new(input.Bytes, input.Name, input.Typed, input.Field, input.Declared, name => tables[name], name => types.GetValueOrDefault(name)), (input.Node, input.Inside, input.Together, input.Owner),
            [.. pairs.Select(p => ((IReadOnlyList<Rule>)[.. RulesOf(steps[p.One].Plan), .. RulesOf(steps[p.Other].Plan)], true))], [], name => functions[name], out _);
        var all = input.Equation.AddRange([.. steps.Select((_, i) => new Equation(i, -1))]);
        var needs = NeedsOf();
        for (var i = 0; i < steps.Count; i++) input.Need.AddRange([.. needs[i].Select(n => new Need(all[i], all[n]))]);
        input.Pair.AddRange([.. pairs.Select((p, i) => new Pair(all[p.One], all[p.Other], flat.Groups[i]))]);
        var result = RepeatSharing.Run(input, Device.SingleCore);
        var output = result.Output ?? throw new InvalidOperationException($"Canopy's own rules did not finish: {result.Status} {result.Problem}");
        var before = output.RepeatsBefore.ToDictionary(r => r.Step.Index, r => r.Number);
        var groups = sharing.GroupBy(s => before[s.Index]).ToList();
        if (groups.Count == sharing.Count) return;
        foreach (var group in groups)
        {
            var repeats = group.Select(s => (Repeat)s.Item.Plan).ToList();
            group.First().Item.Plan = new Repeat(
                string.Join(" with ", repeats.Select(r => r.Name)), string.Join("; ", repeats.Select(r => r.BoundedBy)),
                repeats.SelectMany(r => r.Grows).Distinct().OrderBy(f => f, StringComparer.Ordinal).ToSeq(), repeats.SelectMany(r => r.Rules).ToSeq());
        }

        // What needs none of the repeats that end next comes before them.
        HashSet<Step> joined = [.. groups.SelectMany(g => g.Skip(1)).Select(s => s.Item)];
        steps = [.. steps.Index().OrderBy(s => before[s.Index]).ThenBy(s => s.Item.MayShare).Select(s => s.Item).Where(s => !joined.Contains(s))];
    }

    /// <summary>For each step those that make what it reads, which come before it.</summary>
    List<List<int>> NeedsOf()
    {
        var producers = steps.SelectMany((s, i) => Produces(s).Select(f => (Fact: f, Step: i))).ToLookup(p => p.Fact, p => p.Step);
        return [.. steps.Select((s, i) => Reads(s).SelectMany(f => producers[f]).Where(p => p != i).Distinct().ToList())];
    }

    // Combination.

    /// <summary>
    /// Puts rules over the same rows into one step wherever neither needs anything that waits for the other.
    /// </summary>
    Pipeline Combined()
    {
        var kinds = new List<General>();
        List<(string Rule, string Fact)> again = [.. replaced];
        IReadOnlyList<int> Those(Func<Step, bool> isOne) => [.. steps.Index().Where(s => isOne(s.Item)).Select(s => s.Index)];
        var (levels, toRead) = Fused.Levels(
            [.. steps.Zip(NeedsOf(), (s, needs) => (s.General is { } general ? KindOf(general) : -1, (IReadOnlyList<int>)needs))],
            [.. again.Select(a => (Those(s => s.General?.Rule == a.Rule), Those(s => Produces(s).Contains(a.Fact))))]);
        atHand = [.. toRead.Select(i => again[i])];
        for (var i = 0; i < steps.Count; i++) steps[i].Level = levels[i];

        var single = steps.Where(s => s.General is null && s.Plan is RunRule).ToList();
        var joined = Joins.Plan([.. single.Select(s => ((RunRule)s.Plan).Rule).Select(r => (r, r.Output is Emit emit && ((FactTable)tables[emit.Fact]).Combine == Combining.Sum))])
            .Zip(single).ToDictionary(j => j.Second, j => j.First);

        // Steps that are no pass stay what they are, and come before the passes of their level.
        var (solved, passes) = (new List<PlanStep?>(), new List<List<General>>());
        foreach (var level in steps.GroupBy(s => s.Level).OrderBy(g => g.Key))
        {
            var groups = new List<List<General>>();
            foreach (var step in level)
            {
                if (step.General is not { } general) solved.AddRange(joined.TryGetValue(step, out var rules) ? rules.Select(r => new RunRule(r)) : [step.Plan]);
                else if (groups.FirstOrDefault(g => HaveSameRows(g[0], general)) is { } group) group.Add(general);
                else groups.Add([general]);
            }

            passes.AddRange(groups);
            solved.AddRange(groups.Select(_ => (PlanStep?)null));
        }

        var together = new Queue<Solved>(Passes.Together(passes, plan.Contents));
        List<PlanStep> all = [.. solved.Select(s => s ?? together.Dequeue())];
        var made = all.SelectMany(s => s is Solved one ? one.Results.Select(r => r.Output) : RulesOf(s).Select(r => r.Output)).OfType<Emit>().Select(e => e.Fact).Distinct().ToList();
        var stage = new Stage(StageName, plan.Contents.Tables.Where(t => t is InputTable).Select(t => t.Name).ToSeq(), made.ToSeq(), all.ToSeq());
        return plan with
        {
            Assumes = assumed.ToSeq(),
            Contents = plan.Contents with
            {
                Tables = plan.Contents.Tables.Where(t => t is InputTable || made.Contains(t.Name) || plan.Outputs.Contains(t.Name)).ToSeq(),
                Stages = Seq.Of(stage),
            },
        };

        int KindOf(General general)
        {
            var known = kinds.FindIndex(k => HaveSameRows(k, general));
            if (known >= 0) return known;
            kinds.Add(general);
            return kinds.Count - 1;
        }
    }

    static bool HaveSameRows(General a, General b) => AreSameRows(a.Rows, b.Rows);

    /// <summary>Whether two relations have the same rows in the same order.</summary>
    public static bool AreSameRows(Relation a, Relation b)
    {
        return Compared(a).Equals(Compared(b));

        // Variables numbered by where they are.
        static Relation Compared(Relation rows)
        {
            var map = new Dictionary<int, Expr>();
            var variables = General.VariablesOf(rows);
            for (var i = 0; i < variables.Count; i++) map[variables[i].Id] = new Local(variables[i].Type, i);
            return Nodes.Replace(rows, map);
        }
    }
}
