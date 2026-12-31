using Target = Canopy.Compiler.Division.Target;
using Canopy.Compiler.Plan;
using Canopy.Compiler.Reading;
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

        /// <summary>What the rule read before anything was solved.</summary>
        readonly HashSet<(string, string)> read = general is null ? [] : ReadBy(general);

        /// <summary>Whether solving put nothing in the place of anything that the rule reads, and it carries nothing from row to row. The words may be others: what is equal is written in one way.</summary>
        public bool IsUnchanged => General is { } now && Plan is RunRule && now.Output is Emit && now.Parts.All(p => p is Named) && ReadBy(now).SetEquals(read);

        /// <summary>Whether every row has a result, which is about the row itself.</summary>
        public bool IsOfEvery => General is { Output: Emit emit } now && now.Condition.Equals(General.True) && emit.Columns.Count > 0 && now.RowVariables.Any(v => v.Equals(emit.Columns[0]));

        /// <summary>The tables that a rule goes over, and the columns and facts that it reads.</summary>
        static HashSet<(string, string)> ReadBy(General rule) =>
        [
            .. ((IEnumerable<object>)[rule.Rows, .. rule.Parts, rule.Condition, rule.Output]).SelectMany(Nodes.All).Select(node => node switch
            {
                Scan scan => (scan.Table, "rows"),
                ColumnOf column => (column.Table, "column " + column.Name),
                FactOf fact => (fact.Fact, "fact"),
                NestingOf nesting => (nesting.Fact, "nesting"),
                _ => ("", ""),
            }),
        ];

        /// <summary>Whether it is a repeat that finds no values, so that others may see what it has found so far.</summary>
        public bool MayShare { get; init; }
    }

    readonly Pipeline plan;
    readonly Dictionary<string, TableDeclaration> tables;
    readonly Dictionary<string, RowFunction> functions;
    readonly IReadOnlyList<Tiling> assumed;
    List<Step> steps;

    /// <summary>Facts that a rule reads although it could compute them itself.</summary>
    readonly HashSet<(string Rule, string Fact)> kept;

    /// <summary>For each step those that make what it reads.</summary>
    List<List<int>> needs = [];

    /// <summary>What was put into rules in place of facts and looks at memory more than once.</summary>
    readonly HashSet<(string Rule, string Fact)> replaced = [];

    /// <summary>What of that is finished before the pass that the rule is in.</summary>
    IReadOnlyList<(string Rule, string Fact)> atHand = [];

    /// <summary>Whether joins may meet, and whether some do.</summary>
    Target target;
    bool meets;

    /// <param name="shortest">The steps of the plan without what they do not need.</param>
    Solver(Pipeline plan, IReadOnlyList<PlanStep> shortest, General.Finding found, HashSet<(string, string)> kept)
    {
        (this.plan, this.kept) = (plan, kept);
        tables = plan.Contents.Tables.ToDictionary(t => t.Name);
        functions = plan.Contents.Functions.Concat<RowFunction>(plan.Contents.Descriptions).ToDictionary(f => f.Name);
        var (rules, repeats) = (0, 0);
        steps = [.. shortest.Select(step => step is RunRule run ? new Step(step, InForm(run.Rule, rules++)) : new Step(step, null) { MayShare = !found.WithValues.Contains(repeats++) })];
        assumed = found.Tilings;

        General? InForm(Rule rule, int number) => found.Others.Contains(number) ? null : General.From(rule, found.Steps[number], name => tables[name]);
    }

    public static Pipeline Solve(Pipeline plan) => Solve(plan, out _);

    /// <param name="forCards">The solution for graphics cards, where it is another one.</param>
    public static Pipeline Solve(Pipeline plan, out Pipeline? forCards)
    {
        var (shortest, cardsDiffer) = Shortest.Of(plan.Contents, plan.Outputs, forCards: false);
        var (solved, whole, meets) = SolveFrom(plan, shortest, Target.Cpu);

        // Graphics cards meet no lists. And they go over rows better by the general form, even if it says no more than the rule did.
        if (cardsDiffer || meets)
        {
            var cards = SolveFrom(plan, cardsDiffer ? Shortest.Of(plan.Contents, plan.Outputs, forCards: true).Steps : shortest, Target.Cuda);
            whole = cards.Whole ?? cards.Solved;
        }

        forCards = whole is null ? null : StateMinimizing.Apply(whole);
        return RowClasses.Apply(StateMinimizing.Apply(solved));
    }

    /// <returns>The solution for processors, the one in which every rule that can be is in the general form, and whether lists meet. The second is null if it would be the first.</returns>
    static (Pipeline Solved, Pipeline? Whole, bool Meets) SolveFrom(Pipeline plan, IReadOnlyList<PlanStep> shortest, Target target)
    {
        var found = General.Find([.. shortest.OfType<RunRule>().Select(s => s.Rule)], [.. shortest.OfType<Repeat>()], plan.Contents);
        var (solver, solved, whole) = Solve([]);

        // Computing a fact again joins the pass that makes it with the one that uses it. Where they are apart all the same, and it
        // is stored for others anyway, reading it is less. It takes no more passes: those there are stay right, because the fact is finished
        // before the pass that reads it, and what it is made from is needed by one rule less.
        if (solver.atHand.Count > 0) (solver, solved, whole) = Solve([.. solver.atHand]);
        return (solved, whole, solver.meets);

        (Solver Solver, Pipeline Solved, Pipeline? Whole) Solve(HashSet<(string, string)> kept)
        {
            var solver = new Solver(plan, shortest, found, kept) { target = target };
            solver.Tile();
            solver.Eliminate();
            solver.PassThrough();
            solver.Share();
            var (solved, whole) = solver.Combined();
            return (solver, solved, whole);
        }
    }

    // What steps read and produce.

    static IEnumerable<Rule> RulesOf(PlanStep step) => step switch
    {
        Repeat repeat => repeat.Rules,
        RunRule run => [run.Rule],
        _ => [],
    };

    static IEnumerable<string> Produces(Step step) =>
        (step.General is { } general ? [general.Output] : RulesOf(step.Plan).Select(r => r.Output)).OfType<Emit>().Select(e => e.Fact).Distinct();

    /// <summary>Puts all steps into the tables that Canopy's own rules read.</summary>
    FlatTables Fill(
        FlatTables names, (TableBuilder<Node>, TableBuilder<Inside>, TableBuilder<Together>, TableBuilder<Owner>) into, TableBuilder<Equation> equations, TableBuilder<HeldByStep> parts, TableBuilder<GivenOut> given)
    {
        foreach (var fact in plan.Outputs) names.LearnTable(fact);
        var plain = steps.Index().Where(s => s.Item.General is null).ToList();
        var solved = steps.Index().Where(s => s.Item.General is not null).ToList();
        IReadOnlyList<(IReadOnlyList<Rule>, bool)> groups = [.. plain.Select(s => ((IReadOnlyList<Rule>)[.. RulesOf(s.Item.Plan)], s.Item.Plan is Repeat))];
        var flat = new Flat(names, into, groups, [.. solved.Select(s => s.Item.General!.AsSolution())], name => functions[name], out var owners);
        var all = equations.AddRange([.. steps.Select((_, i) => new Equation(i, -1))]);
        var stepOf = plain.SelectMany(s => RulesOf(s.Item.Plan).Select(_ => s.Index)).Concat(solved.Select(s => s.Index)).ToList();
        parts.AddRange([.. flat.Owners.Index().Where(o => o.Item is Rule or Solved).Zip(stepOf, (owner, step) => new HeldByStep(owners[owner.Index], all[step]))]);
        given.AddRange([.. plan.Outputs.Select(f => new GivenOut(names.TableOf(f)))]);
        return names;
    }

    FlatTables NamesFor(TableBuilder<byte> bytes, TableBuilder<Name> names, TableBuilder<Typed> typed, TableBuilder<Field> fields, TableBuilder<Declared> declared)
    {
        var types = plan.Contents.Types.ToDictionary(t => t.Name);
        return new(bytes, names, typed, fields, declared, name => tables[name], name => types.GetValueOrDefault(name));
    }

    /// <summary>Which steps need which others, and the tables that something needs which is not in the general form.</summary>
    (List<List<int>> Needs, HashSet<string> Plainly) UsesOf()
    {
        var input = new StepUses.Input();
        var names = Fill(NamesFor(input.Bytes, input.Name, input.Typed, input.Field, input.Declared), (input.Node, input.Inside, input.Together, input.Owner), input.Equation, input.HeldByStep, input.GivenOut);
        var result = OwnRules.Finish(options => StepUses.Run(input, Device.SingleCore, options));
        var output = result.Output ?? throw new InvalidOperationException($"Canopy's own rules did not finish: {result.Status} {result.Problem}");
        return (NeedsIn(output.StepNeeds), [.. output.IsNeededPlainly.Select(n => names.Tables[n.Table.Index].Name)]);
    }

    /// <summary>For each step those that make what it reads.</summary>
    List<List<int>> NeedsIn(IEnumerable<StepNeeds> all)
    {
        var needs = all.ToLookup(n => n.Step.Index, n => n.For.Index);
        return [.. steps.Select((_, i) => needs[i].ToList())];
    }

    // Rows.

    /// <summary>Lets rules that go through a whole table do so along the ranges that cover it.</summary>
    void Tile()
    {
        var general = steps.Select(s => s.General).OfType<General>().ToList();
        foreach (var tiled in Cover(general, []).Said.TiledAlong)
        {
            var (rule, tiling) = (general[tiled.Step.Index], assumed[tiled.Tiling.Index]);
            var owner = new Numbers([rule.Rows, .. rule.Parts, rule.Condition, rule.Output]).New(new RefType(tiling.Owner));
            var column = tables[tiling.Owner].Columns.First(c => c.Name == tiling.Column);
            rule.Rows = new Expand(new Scan(tiling.Owner, owner), new ColumnOf(column.Type, owner, tiling.Owner, tiling.Column), ((Scan)rule.Rows).Row);
        }
    }

    /// <summary>
    /// Fills the tables that say what rows steps go over and what facts are made from, and has <see cref="Covering"/> say what of them.
    /// </summary>
    (StepCovering.Output Said, IReadOnlyList<TableDeclaration> Tables) Cover(IReadOnlyList<General> general, IReadOnlyList<(int Parts, int Columns, bool Plain)> made)
    {
        var input = new StepCovering.Input();
        var names = NamesFor(input.Bytes, input.Name, input.Typed, input.Field, input.Declared);
        foreach (var table in tables.Keys) names.LearnTable(table);
        names.Fill();
        foreach (var rule in general)
        {
            var scanned = rule.Rows is Scan scan ? names.TableOf(scan.Table) : null;
            var along = rule.Rows is Expand { Input: Scan owner, Range: ColumnOf { Row: Local row, Type: RangeType { Table: var rows } } column } && row.Equals(owner.Row)
                ? (names.TableOf(owner.Table), names.NameOf(column.Name), names.TableOf(rows))
                : ((Ref<Declared>?)null, (Ref<Name>?)null, (Ref<Declared>?)null);
            input.RowsOfStep.Add(new(scanned, along.Item1, along.Item2, along.Item3));
        }

        foreach (var tiling in assumed) input.GivenTiling.Add(new(names.TableOf(tiling.Owner), names.NameOf(tiling.Column), names.TableOf(tiling.Table)));
        foreach (var (parts, columns, plain) in made) input.MadeBy.Add(new(parts, columns, plain));
        var places = made.Select(m => Math.Max(m.Parts, m.Columns)).Append(0).Max();
        for (var i = 0; i < places; i++) input.StepPlace.Add(new(i));
        var result = OwnRules.Finish(options => StepCovering.Run(input, Device.SingleCore, options));
        return (result.Output ?? throw new InvalidOperationException($"Canopy's own rules did not finish: {result.Status} {result.Problem}"), names.Tables);
    }

    // Elimination.

    /// <summary>Lets rules compute the facts that they read, and leaves out the facts that no one needs then.</summary>
    void Eliminate()
    {
        var general = steps.Where(s => s.General is not null).ToList();
        var others = steps.Where(s => s.General is null).ToList();
        HashSet<string> madeOtherwise = [.. others.SelectMany(Produces)];

        // The variable that goes through each row of a table once and in order, and the table, if there is one.
        var rules = general.Select(s => s.General!).ToList();
        var whole = new Dictionary<Relation, (Local Row, string Table)?>();
        var (covered, declared) = Cover(rules, []);
        foreach (var at in covered.WholeAt) whole[rules[at.Step.Index].Rows] = (rules[at.Step.Index].RowVariables[at.Variable], declared[at.Table.Index].Name);
        var result = Passes.Eliminate(rules, plan.Contents, rows => whole.GetValueOrDefault(rows), madeOtherwise, UsesOf().Plainly, kept);
        replaced.UnionWith(result.Often);
        for (var i = 0; i < general.Count; i++) general[i].General = result.Rules[i];
        steps = [.. steps.Where(s => s.General is not null || others.Contains(s))];
    }

    /// <summary>Lets repeats go over the rows that facts are made from, and not over the facts. See <see cref="Bypassing"/>.</summary>
    void PassThrough()
    {
        if (!steps.Any(s => s.Plan is Repeat))
        {
            needs = UsesOf().Needs;
            return;
        }

        var input = new FactBypassing.Input();
        var names = Fill(NamesFor(input.Bytes, input.Name, input.Typed, input.Field, input.Declared), (input.Node, input.Inside, input.Together, input.Owner), input.Equation, input.HeldByStep, input.GivenOut);
        var result = OwnRules.Finish(options => FactBypassing.Run(input, Device.SingleCore, options));
        var output = result.Output ?? throw new InvalidOperationException($"Canopy's own rules did not finish: {result.Status} {result.Problem}");
        needs = NeedsIn(output.StepNeeds);
        if (output.IsBypassed.Count == 0) return;
        foreach (var fact in output.IsBypassed.Select(f => (FactTable)names.Tables[f.Fact.Index]))
        {
            var producers = steps.Where(s => Produces(s).Contains(fact.Name)).ToList();
            var around = Cover([], [.. producers.Select(p => (p.General!.Parts.Count, fact.Columns.Count, p.General!.Condition.Equals(General.True)))]).Said.Around.ToLookup(a => a.Of.Index);
            foreach (var step in steps)
                if (step.Plan is Repeat repeat)
                    step.Plan = repeat with { Rules = repeat.Rules.SelectMany(rule => producers.Select((p, i) => Through(fact, rule, p.General!, around[i])).Distinct()).ToSeq() };
            steps = [.. steps.Except(producers)];
        }

        needs = UsesOf().Needs;
    }

    /// <summary>A rule that goes over what one rule makes a fact from, and not over the fact.</summary>
    static Rule Through(FactTable fact, Rule rule, General general, IEnumerable<Around> around)
    {
        if (Nodes.All(rule).OfType<Scan>().FirstOrDefault(s => s.Table == fact.Name) is not { } scan) return rule;
        var numbers = new Numbers(rule);
        var from = general.Renamed(numbers);
        var rows = from.Rows;
        var columns = new Dictionary<string, Expr>();
        foreach (var next in around.OrderBy(a => a.Place))
            switch (next.Kind)
            {
                case AroundKind.Let:
                    var named = (Named)from.Parts[next.Number];
                    rows = new Let(rows, named.Variable, named.Value);
                    break;
                case AroundKind.Filter:
                    rows = new Filter(rows, from.Condition);
                    break;
                default:
                    var made = numbers.New(fact.Columns[next.Number].Type);
                    columns.Add(fact.Columns[next.Number].Name, made);
                    rows = new Let(rows, made, ((Emit)from.Output).Columns[next.Number]);
                    break;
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
        var input = new RepeatSharing.Input();
        var flat = new Flat(
            NamesFor(input.Bytes, input.Name, input.Typed, input.Field, input.Declared), (input.Node, input.Inside, input.Together, input.Owner),
            [.. pairs.Select(p => ((IReadOnlyList<Rule>)[.. RulesOf(steps[p.One].Plan), .. RulesOf(steps[p.Other].Plan)], true))], [], name => functions[name], out _);
        var all = input.Equation.AddRange([.. steps.Select((_, i) => new Equation(i, -1))]);
        for (var i = 0; i < steps.Count; i++) input.Need.AddRange([.. needs[i].Select(n => new Need(all[i], all[n]))]);
        input.Pair.AddRange([.. pairs.Select((p, i) => new Pair(all[p.One], all[p.Other], flat.Groups[i]))]);
        var result = OwnRules.Finish(options => RepeatSharing.Run(input, Device.SingleCore, options));
        var output = result.Output ?? throw new InvalidOperationException($"Canopy's own rules did not finish: {result.Status} {result.Problem}");
        var groups = output.StepWithin.GroupBy(w => w.First.Index).ToDictionary(g => g.Key, g => g.Select(w => w.Step.Index).Order().ToList());
        foreach (var (first, members) in groups.Where(g => g.Value.Count > 1))
        {
            var repeats = members.Select(i => (Repeat)steps[i].Plan).ToList();
            steps[first].Plan = new Repeat(
                string.Join(" with ", repeats.Select(r => r.Name)), string.Join("; ", repeats.Select(r => r.BoundedBy)),
                repeats.SelectMany(r => r.Grows).Distinct().OrderBy(f => f, StringComparer.Ordinal).ToSeq(), repeats.SelectMany(r => r.Rules).ToSeq());
        }

        var placeOf = output.NewPlace.ToDictionary(p => p.Step.Index, p => p.Number);
        var needed = output.NeedsAfter.ToLookup(n => n.Step.Index, n => placeOf[n.For.Index]);
        List<int> order = [.. placeOf.OrderBy(p => p.Value).Select(p => p.Key)];
        (steps, needs) = ([.. order.Select(i => steps[i])], [.. order.Select(i => needed[i].Order().ToList())]);
    }

    // Combination.

    /// <summary>
    /// Puts rules over the same rows into one step wherever neither needs anything that waits for the other.
    /// </summary>
    /// <returns>The solution in which rules stay as they were if solving left them so, and, if there are such, the one in which they are in the general form too.</returns>
    (Pipeline Solved, Pipeline? Whole) Combined()
    {
        var alike = Likeness.Of([.. steps.Where(s => s.General is not null).Select(s => s.General!.Rows)], plan.Contents);
        var next = 0;
        var over = steps.Select(s => s.General is null ? -1 : alike[next++]).ToList();
        List<(string Rule, string Fact)> again = [.. replaced];
        var (ruleNames, factNames) = (again.Select(a => a.Rule).Distinct().ToList(), again.Select(a => a.Fact).Distinct().ToList());
        var computations = new Fused.Computations(
            [.. steps.Index().Where(s => s.Item.General is not null).Select(s => (s.Index, ruleNames.IndexOf(s.Item.General!.Rule))).Where(r => r.Item2 >= 0)],
            [.. steps.Index().SelectMany(s => Produces(s.Item).Select(f => (s.Index, factNames.IndexOf(f)))).Where(f => f.Item2 >= 0)],
            [.. again.Select(a => (ruleNames.IndexOf(a.Rule), factNames.IndexOf(a.Fact)))]);
        var (_, order, toRead, with, stays) = Fused.Levels(
            [.. over.Zip(needs, (rows, others) => (rows, (IReadOnlyList<int>)others))], computations, [.. steps.Index().Where(s => s.Item.IsUnchanged).Select(s => (s.Index, s.Item.IsOfEvery))]);
        atHand = [.. toRead.Select(i => again[i])];

        var single = steps.Where(s => s.General is null && s.Plan is RunRule).ToList();
        var joined = Joins.Plan([.. single.Select(s => ((RunRule)s.Plan).Rule).Select(r => (r, r.Output is Emit emit && ((FactTable)tables[emit.Fact]).Combine == Combining.Sum, (Seq<string>?)null))], plan.Contents, name => functions[name], target)
            .Zip(single).ToDictionary(j => j.Second, j => j.First);
        meets = joined.Values.SelectMany(rules => rules).SelectMany(r => Nodes.All(r.Rows)).Any(part => part is Join { Meets: true });
        var repeats = steps.Where(s => s.Plan is Repeat).ToList();
        var ordered = new Queue<Rule>(Joins.Plan([.. repeats.SelectMany(s => RulesOf(s.Plan).Select(r => (r, true, (Seq<string>?)((Repeat)s.Plan).Grows)))], plan.Contents, name => functions[name], target).Select(r => r.Single()));
        foreach (var step in repeats) step.Plan = (Repeat)step.Plan with { Rules = ((Repeat)step.Plan).Rules.Select(_ => ordered.Dequeue()).ToSeq() };

        // Steps that are no pass stay what they are.
        var (solved, passes, asTheyWere) = (new List<PlanStep?>(), new List<List<General>>(), new Dictionary<int, PlanStep>());
        foreach (var i in order)
        {
            var step = steps[i];
            if (step.General is null)
            {
                solved.AddRange(joined.TryGetValue(step, out var rules) ? rules.Select(r => new RunRule(r)) : [step.Plan]);
            }
            else if (with[i] == i)
            {
                if (stays.Contains(i)) asTheyWere.Add(solved.Count, step.Plan);
                passes.Add([step.General]);
                solved.Add(null);
            }
            else
            {
                passes[^1].Add(step.General);
            }
        }

        var together = new Queue<Solved>(Passes.Together(passes, plan.Contents));
        List<PlanStep> all = [.. solved.Select(s => s ?? together.Dequeue())];
        return asTheyWere.Count == 0 ? (With(all), null) : (With([.. all.Select((step, i) => asTheyWere.GetValueOrDefault(i, step))]), With(all));

        Pipeline With(List<PlanStep> all)
        {
            var made = all.SelectMany(s => s is Solved one ? one.Results.Select(r => r.Output) : RulesOf(s).Select(r => r.Output)).OfType<Emit>().Select(e => e.Fact).Distinct().ToList();
            var stage = new Stage(StageName, plan.Contents.Tables.Where(t => t is InputTable).Select(t => t.Name).ToSeq(), made.ToSeq(), all.ToSeq());
            var contents = plan.Contents with
            {
                Tables = plan.Contents.Tables.Where(t => t is InputTable || made.Contains(t.Name) || plan.Outputs.Contains(t.Name)).ToSeq(),
                Stages = Seq.Of(stage),
            };
            return plan with { Assumes = assumed.ToSeq(), Contents = Knowledge.Of(contents, assumed) };
        }
    }
}
