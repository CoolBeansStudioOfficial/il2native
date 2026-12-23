using Canopy.Compiler.Checks;
using Canopy.Compiler.Plan;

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

        public int Level { get; set; }
    }

    readonly Pipeline plan;
    readonly Dictionary<string, TableDeclaration> tables;
    readonly Dictionary<string, RowFunction> functions;
    readonly List<Tiling> assumed = [];
    List<Step> steps;

    /// <summary>Facts that a rule reads although it could compute them itself.</summary>
    readonly HashSet<(string Rule, string Fact)> kept;

    /// <summary>What was put into rules in place of facts and looks at memory more than once.</summary>
    readonly HashSet<(string Rule, string Fact)> replaced = [];

    Solver(Pipeline plan, HashSet<(string, string)> kept)
    {
        (this.plan, this.kept) = (plan, kept);
        tables = plan.Contents.Tables.ToDictionary(t => t.Name);
        functions = plan.Contents.Functions.Concat<RowFunction>(plan.Contents.Descriptions).ToDictionary(f => f.Name);
        var shortest = new Shortest(t => tables[t], plan.Outputs).Of(plan.Contents.Stages.SelectMany(s => s.Steps));
        steps = [.. shortest.Select(s => new Step(s, s is RunRule run ? General.From(run.Rule, t => tables[t]) : null))];
    }

    public static Pipeline Solve(Pipeline plan)
    {
        var (solver, solved) = Solve(plan, []);

        // Computing a fact again joins the pass that makes it with the one that uses it. Where they are apart all the same, and it
        // is stored for others anyway, reading it is less.
        HashSet<(string, string)> stored = [.. solver.replaced.Where(r => solver.IsAtHand(r.Rule, r.Fact))];
        if (stored.Count == 0) return solved;
        var reading = Solve(plan, stored).Solved;
        return StepsOf(reading) <= StepsOf(solved) ? reading : solved;

        static int StepsOf(Pipeline plan) => plan.Contents.Stages.Sum(s => s.Steps.Count);
    }

    static (Solver Solver, Pipeline Solved) Solve(Pipeline plan, HashSet<(string, string)> kept)
    {
        var solver = new Solver(plan, kept);
        solver.Tile();
        solver.Eliminate();
        solver.PassThrough();
        solver.Share();
        return (solver, solver.Combined());
    }

    /// <summary>Whether a fact is finished before the pass that a rule is in.</summary>
    bool IsAtHand(string rule, string fact) =>
        steps.Where(s => Produces(s).Contains(fact)).ToList() is { Count: > 0 } producers && steps.Where(s => s.General?.Rule == rule).ToList() is { Count: > 0 } readers
        && readers.All(r => producers.All(p => p.Level < r.Level));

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

    /// <summary>
    /// Where rules go through each range of a column and others go through the whole table, lets all of them do the first.
    /// That is the same if the ranges cover the table exactly, which is then assumed.
    /// </summary>
    void Tile()
    {
        foreach (var table in tables.Values.OfType<InputTable>())
        {
            if (steps.Select(s => s.General?.Rows).OfType<Expand>().FirstOrDefault(e => TilingOf(e) is { } t && t.Table == table.Name) is not { } along) continue;
            var whole = steps.Where(s => s.General is { Rows: Scan scan } && scan.Table == table.Name).ToList();
            if (whole.Count == 0 && !steps.Any(s => Reads(s).Any(f => tables[f] is FactTable fact && fact.AtMostOnePerRow && ((RefType)fact.Columns[0].Type).Table == table.Name))) continue;
            var tiling = TilingOf(along)!;
            assumed.Add(tiling);
            foreach (var step in whole)
            {
                var general = step.General!;
                var owner = new Numbers([general.Rows, .. general.Parts, general.Condition, general.Output]).New(new RefType(tiling.Owner));
                general.Rows = new Expand(new Scan(tiling.Owner, owner), ((ColumnOf)along.Range) with { Row = owner }, ((Scan)general.Rows).Row);
            }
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

    static bool IsRead(object node, string fact) => node is FactOf of ? of.Fact == fact : node is Scan scan && scan.Table == fact;

    /// <summary>Whether something refers to a fact's rows themselves, which must then exist.</summary>
    static bool RefersTo(IEnumerable<object> parts, string fact) =>
        parts.SelectMany(Nodes.All).OfType<Expr>().Any(e => (e.Type is OptionalType optional ? optional.Of : e.Type) is RefType row && row.Table == fact);

    /// <summary>
    /// Lets repeats go over the rows that facts are made from, and not over the facts, where that leaves the facts without a
    /// use. A repeat whose facts only say that something is so looks at each row once, so rows that say the same twice cost
    /// less than finding them.
    /// </summary>
    void PassThrough()
    {
        foreach (var fact in steps.SelectMany(Produces).Distinct().Select(f => (FactTable)tables[f]).ToList())
        {
            if (plan.Outputs.Contains(fact.Name) || fact.Limit > 0 || fact.Nesting > 0 || (fact.HasValue && fact.Combine != Combining.Union)) continue;
            var producers = steps.Where(s => Produces(s).Contains(fact.Name)).ToList();
            var readers = steps.Where(s => Reads(s).Contains(fact.Name) || RefersTo(PartsOf(s), fact.Name)).ToList();
            if (producers.Any(p => p.General is not { Carries: false }) || readers.Any(r => r.Plan is not Repeat repeat || !repeat.Grows.All(IsFlag) || !repeat.Rules.All(CanPass))) continue;
            foreach (var reader in readers)
            {
                var repeat = (Repeat)reader.Plan;
                reader.Plan = repeat with { Rules = repeat.Rules.SelectMany(rule => producers.Select(p => Through(rule, p.General!)).Distinct()).ToSeq() };
            }

            steps = [.. steps.Except(producers)];

            // The fact is read once and by its columns alone.
            bool CanPass(Rule rule)
            {
                var nodes = Nodes.All(rule).ToList();
                if (nodes.OfType<Scan>().Where(s => s.Table == fact.Name).ToList() is not { Count: > 0 } scans) return !nodes.Any(n => IsRead(n, fact.Name));
                return scans is [var scan] && !nodes.Any(n => n is FactOf of && of.Fact == fact.Name)
                    && !nodes.Any(n => n is not (ColumnOf or Scan) && Nodes.Children(n).Any(c => c.Equals(scan.Row)))
                    && !Dependencies.FunctionsCalledBy(rule, f => functions[f]).Any(f => Nodes.All(functions[f]).Any(n => IsRead(n, fact.Name)));
            }

            Rule Through(Rule rule, General general)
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
        }

        bool IsFlag(string fact) => tables[fact] is FactTable { HasValue: false, Nesting: 0, AtMostOnePerRow: true };
    }

    // Repeats.

    /// <summary>
    /// Lets repeats grow together. A repeat may see what another one has found so far if that can only add to what it finds
    /// itself. Both then need as many rounds as the longer one, and not as many as both.
    /// </summary>
    void Share()
    {
        for (var i = 0; i < steps.Count; i++)
        {
            if (steps[i].Plan is not Repeat first || !IsPlain(first)) continue;
            for (var j = i + 1; j < steps.Count; j++)
            {
                if (steps[j].Plan is not Repeat second || !IsPlain(second) || !IsReachedOnlyThrough(steps[i], steps[j])) continue;
                var rules = first.Rules.Concat(second.Rules).ToSeq();
                var grows = first.Grows.Concat(second.Grows).Distinct().OrderBy(f => f, StringComparer.Ordinal).ToSeq();
                if (Findings.Of([(rules, true)], [], f => functions[f], t => tables[t], n => plan.Contents.Types.FirstOrDefault(t => t.Name == n)).Faults.Count > 0) continue;
                first = new Repeat(first.Name + " with " + second.Name, first.BoundedBy + "; " + second.BoundedBy, grows, rules);
                steps[i].Plan = first;
                steps.RemoveAt(j);
                j = i;
            }
        }

        Sort();

        // Values that still improve would be passed on again and again, so only facts without one are worth it.
        bool IsPlain(Repeat repeat) => repeat.Grows.All(f => tables[f] is FactTable { HasValue: false, Nesting: 0 } or FactTable { Combine: Combining.Union, Nesting: 0 });
    }

    /// <summary>Puts every step after those that produce what it reads.</summary>
    void Sort()
    {
        var (waiting, sorted) = (steps.ToList(), new List<Step>());
        while (waiting.Count > 0)
        {
            var next = waiting.First(step => !waiting.Any(other => other != step && Produces(other).Any(f => Reads(step).Contains(f))));
            sorted.Add(next);
            waiting.Remove(next);
        }

        steps = sorted;
    }

    /// <summary>Whether nothing between two steps needs the first and is needed by the second.</summary>
    bool IsReachedOnlyThrough(Step first, Step second)
    {
        var (from, to) = (steps.IndexOf(first), steps.IndexOf(second));
        var made = new HashSet<string>(Produces(first));
        for (var i = from + 1; i < to; i++)
        {
            if (!Reads(steps[i]).Any(made.Contains)) continue;
            var produced = Produces(steps[i]).ToList();
            if (produced.Any(f => Reads(second).Contains(f) || Produces(second).Contains(f))) return false;
            made.UnionWith(produced);
        }

        return true;
    }

    // Combination.

    /// <summary>
    /// Puts rules over the same rows into one step wherever neither needs anything that waits for the other.
    /// </summary>
    Pipeline Combined()
    {
        // Everything that a step needs comes before it.
        var producers = steps.SelectMany((s, i) => Produces(s).Select(f => (Fact: f, Step: i))).ToLookup(p => p.Fact, p => p.Step);
        var kinds = new List<General>();
        var levels = Fused.Levels([.. steps.Select((s, i) => (s.General is { } general ? KindOf(general) : -1, (IReadOnlyList<int>)[.. Reads(s).SelectMany(f => producers[f]).Where(p => p != i).Distinct()]))]);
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
