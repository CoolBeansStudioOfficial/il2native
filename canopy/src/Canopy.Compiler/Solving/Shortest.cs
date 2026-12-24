using Canopy.Compiler.Plan;
using Canopy.Compiler.Rules;

namespace Canopy.Compiler.Solving;

/// <summary>
/// Has Canopy's own rules find the shortest way to say what the rules of a pipeline say, as far as it can be proven to be the same. See
/// <see cref="Shortening"/>.
/// </summary>
sealed class Shortest
{
    static readonly PrimitiveType Bool = new(Primitive.Bool);

    readonly Library contents;
    readonly IReadOnlyList<string> outputs;
    readonly Dictionary<string, TableDeclaration> tables;
    readonly Numbers numbers;
    List<PlanStep> steps;

    Shortest(Library contents, IReadOnlyList<string> outputs)
    {
        (this.contents, this.outputs) = (contents, outputs);
        tables = contents.Tables.ToDictionary(t => t.Name);
        steps = [.. contents.Stages.SelectMany(s => s.Steps)];
        numbers = new([.. steps]);
    }

    public static IReadOnlyList<PlanStep> Of(Library contents, IReadOnlyList<string> outputs)
    {
        var shortest = new Shortest(contents, outputs);
        while (shortest.steps.Count > 0 && shortest.Shorten(shortest.LookAt()))
        {
        }

        return shortest.steps;
    }

    static IReadOnlyList<Rule> RulesOf(PlanStep step) => step is Repeat repeat ? repeat.Rules : [((RunRule)step).Rule];

    static string? MadeBy(Rule rule) => (rule.Output as Emit)?.Fact;

    // What there is to say.

    /// <summary>What rules find of the steps before anything is said of them. See <see cref="Sayings"/>.</summary>
    /// <param name="Mentions">For each step the tables that it has to do with in any way but making them.</param>
    /// <param name="Kinds">How much of each rule clauses say.</param>
    /// <param name="Flagged">The rows of facts that are gone over as the rows that these are about.</param>
    /// <param name="Spreads">For a rule that finds groups the repeats that find something of the rows in them.</param>
    /// <param name="Items">For a rule of a tree or of groups what the clauses that say it are made of.</param>
    sealed record Look(
        IReadOnlyList<IReadOnlyList<string>> Mentions, IReadOnlyDictionary<object, SayingKind> Kinds, HashSet<object> Flagged, ILookup<object, int> Spreads,
        ILookup<object, (ClauseKind Clause, ItemForm Form)> Items);

    /// <summary>Leaves out the steps that nobody needs, and looks at the others.</summary>
    Look LookAt()
    {
        var types = contents.Types.ToDictionary(t => t.Name);
        var functions = contents.Functions.Concat<RowFunction>(contents.Descriptions).ToDictionary(f => f.Name);
        var input = new SayingFinding.Input();
        var names = new FlatTables(input.Bytes, input.Name, input.Typed, input.Field, input.Declared, name => tables[name], name => types.GetValueOrDefault(name));
        foreach (var output in outputs) names.LearnTable(output);
        var flat = new Flat(names, (input.Node, input.Inside, input.Together, input.Owner), [.. steps.Select(s => (RulesOf(s), s is Repeat))], [], name => functions[name], out var owners);
        var all = input.Equation.AddRange([.. steps.Select((_, i) => new Equation(i, -1))]);
        var stepOf = steps.SelectMany((s, i) => RulesOf(s).Select(_ => i));
        input.HeldByStep.AddRange([.. flat.Owners.Index().Where(o => o.Item is Rule).Zip(stepOf, (owner, step) => new HeldByStep(owners[owner.Index], all[step]))]);
        input.GivenOut.AddRange([.. outputs.Select(o => new GivenOut(names.TableOf(o)))]);
        var result = OwnRules.Finish(options => SayingFinding.Run(input, Device.SingleCore, options));
        var made = result.Output ?? throw new InvalidOperationException($"Canopy's own rules did not finish: {result.Status} {result.Problem}");

        List<int> used = [.. made.IsOfUse.Select(s => s.Step.Index).Order()];
        steps = [.. used.Select(i => steps[i])];
        var placeOf = used.Index().ToDictionary(u => u.Item, u => u.Index);
        var mentions = made.StepMentions.ToLookup(m => m.Step.Index, m => names.Tables[m.Table.Index].Name);
        return new(
            [.. used.Select(i => (IReadOnlyList<string>)[.. mentions[i]])], made.SaidAs.ToDictionary(k => flat.Owners[k.Rule.Index], k => k.Kind, ReferenceEqualityComparer.Instance),
            new(made.IsOverRows.Select(o => flat.Parts[o.Scan.Index])), made.IsSpreadInGroups.Where(g => placeOf.ContainsKey(g.Repeat.Index)).ToLookup(g => flat.Owners[g.Groups.Index], g => placeOf[g.Repeat.Index], ReferenceEqualityComparer.Instance),
            made.SaidItem.OrderBy(i => i.Place).ToLookup(i => flat.Owners[i.Rule.Index], i => (i.Clause, i.Form), ReferenceEqualityComparer.Instance));
    }

    // Clauses.

    /// <summary>A rule as rows and tests. All its variables are different from those of other rules.</summary>
    /// <param name="Named">What the other variables stand for.</param>
    sealed record Parts(List<(Local Row, string Table)> Rows, List<Expr> Tests, Dictionary<Local, Expr> Named, Emit Made)
    {
        /// <summary>What a test says if it is only a name, or asks whether there is something in one.</summary>
        public Expr Plain(Expr test) => test switch
        {
            Local local when Named.TryGetValue(local, out var value) => Plain(value),
            HasValue { Optional: Local local } asked when Named.TryGetValue(local, out var value) => Plain(asked with { Optional = value }),
            _ => test,
        };

        public void Require(Expr condition)
        {
            if (Plain(condition) is Binary { Kind: BinaryKind.And, Type: PrimitiveType { Kind: Primitive.Bool } } both)
            {
                Require(both.Left);
                Require(both.Right);
            }
            else
            {
                Tests.Add(Plain(condition));
            }
        }
    }

    /// <summary>A rule that brings rows together and looks at them, as rows and tests.</summary>
    Parts PartsOf(Rule given, HashSet<object> overRows)
    {
        var rule = Nodes.Replace(given, Nodes.All(given).OfType<Local>().Distinct().ToDictionary(l => l.Id, l => (Expr)numbers.New(l.Type)));

        // Going over a fact that something is so of rows is going over these rows.
        var flagged = new Dictionary<Local, Local>();
        foreach (var (scan, own) in Nodes.All(given.Rows).OfType<Scan>().Zip(Nodes.All(rule.Rows).OfType<Scan>()))
            if (overRows.Contains(scan)) flagged.TryAdd(own.Row, numbers.New(tables[own.Table].Columns[0].Type));
        if (flagged.Count > 0) rule = Nodes.Rewrite(rule, node => node is ColumnOf { Row: Local row } && flagged.TryGetValue(row, out var known) ? known : node);
        var parts = new Parts([], [], [], (Emit)rule.Output);
        Take(rule.Rows);
        return parts;

        void Take(Relation rows)
        {
            switch (rows)
            {
                case Unit: break;

                case Scan scan when flagged.TryGetValue(scan.Row, out var row):
                    parts.Rows.Add((row, ((RefType)row.Type).Table));
                    parts.Tests.Add(new FactOf(Bool, row, scan.Table));
                    break;

                case Scan scan: parts.Rows.Add((scan.Row, scan.Table)); break;

                case Filter filter:
                    Take(filter.Input);
                    parts.Require(filter.Condition);
                    break;

                case Let let:
                    Take(let.Input);
                    parts.Named.Add(let.Variable, let.Value);
                    break;

                case Present present:
                    Take(present.Input);
                    parts.Require(new HasValue(Bool, present.Optional));
                    parts.Named.Add(present.Value, new ValueOf(present.Value.Type, present.Optional));
                    break;

                case Join join:
                    Take(join.Left);
                    Take(join.Right);
                    AreEqual(join.LeftKeys, join.RightKeys);
                    break;

                case Exists exists:
                    Take(exists.Input);
                    Take(exists.Other);
                    AreEqual(exists.Keys, exists.OtherKeys);
                    break;

                case Expand expand:
                    Take(expand.Input);
                    parts.Rows.Add((expand.Row, ((RefType)expand.Row.Type).Table));
                    parts.Tests.Add(new RangeContains(Bool, expand.Range, expand.Row));
                    break;

                default: throw new NotSupportedException(rows.GetType().Name);
            }
        }

        void AreEqual(Seq<Expr> ones, Seq<Expr> others)
        {
            foreach (var (one, other) in ones.Zip(others)) parts.Tests.Add(new Binary(Bool, BinaryKind.Equal, one, other));
        }
    }

    /// <summary>What there is to say of a clause, before its formulas are in tables.</summary>
    /// <param name="Rule">Its rule's place in the step.</param>
    sealed record Said(int Step, int Rule, ClauseKind Kind, string Makes, Emit Made, IReadOnlyList<(Expr Is, string? Table)> Items, IReadOnlyDictionary<Local, Expr> Named, Expr? Begins = null, Expr? Becomes = null);

    static Said SaidOf(int step, int rule, Parts parts) =>
        new(step, rule, ClauseKind.Rule, parts.Made.Fact, parts.Made, [.. parts.Rows.Select(r => ((Expr)r.Row, (string?)r.Table)), .. parts.Tests.Select(t => (t, (string?)null))], parts.Named);

    static readonly Dictionary<Local, Expr> NoNames = [];

    /// <summary>What is so of rows of a tree: from the start, and because it is so of a parent, as <see cref="Sayings"/> says.</summary>
    Said[] TreeOf(int step, Rule rule, IEnumerable<(ClauseKind Clause, ItemForm Form)> items)
    {
        var (down, made) = ((SolveDown)((Filter)rule.Rows).Input, (Emit)rule.Output);
        var row = numbers.New(down.Row.Type);
        var parent = Nodes.Replace(down.Parent, new Dictionary<int, Expr> { [down.ParentRow.Id] = row });
        var becomes = Nodes.Replace(down.Step.Result, new Dictionary<int, Expr> { [down.Step.Row.Id] = row, [down.Step.State.Id] = new Local(Bool, Weighing.Here) });
        return [.. items.GroupBy(i => i.Clause).OrderBy(c => c.Key).Select(clause => new Said(
            step, 0, clause.Key, made.Fact, new(made.Fact, Seq.Of<Expr>(row)), [.. clause.Select(item => Item(item.Form))], NoNames, down.Start, becomes))];

        (Expr, string?) Item(ItemForm form) => form switch
        {
            ItemForm.TreeRow => (row, down.Table),
            ItemForm.TreeBecomes => (becomes, null),
            ItemForm.HasParent => (new HasValue(Bool, parent), null),
            _ => (new FactOf(Bool, new ValueOf(((OptionalType)parent.Type).Of, parent), made.Fact), null),
        };
    }

    /// <summary>What it takes for a fact of groups to reach everyone in one: that it spreads along each link, or against each.</summary>
    Said[] LinksOf(int step, Collapse collapse, string group, string spread, IEnumerable<(ClauseKind Clause, ItemForm Form)> items)
    {
        var link = numbers.New(collapse.Link.Type);
        var row = new RefType(collapse.Table);
        var (from, to) = (End(collapse.From), End(collapse.To));
        return [.. items.GroupBy(i => i.Clause).OrderBy(c => c.Key).Select(clause =>
        {
            var (giver, taker) = clause.Key == ClauseKind.Along ? (GroupOf(from), GroupOf(to)) : (GroupOf(to), GroupOf(from));
            return new Said(step, 0, clause.Key, spread, new(spread, Seq.Of(taker)), [.. clause.Select(item => Item(item.Form, giver, taker))], NoNames);
        })];

        (Expr, string?) Item(ItemForm form, Expr giver, Expr taker) => form switch
        {
            ItemForm.LinkRow => (link, collapse.Links),
            ItemForm.HasFrom => (new HasValue(Bool, from), null),
            ItemForm.HasTo => (new HasValue(Bool, to), null),
            ItemForm.GiverFact => (new FactOf(Bool, giver, spread), null),
            ItemForm.Differ => (new Binary(Bool, BinaryKind.NotEqual, giver, taker), null),
            _ => (new Binary(Bool, BinaryKind.NotEqual, taker, giver), null),
        };

        Expr End(Expr end) => Nodes.Replace(end, new Dictionary<int, Expr> { [collapse.Link.Id] = link });

        Expr GroupOf(Expr end) => new ValueOf(row, new FactOf(new OptionalType(row), new ValueOf(row, end), group));
    }

    // What is found.

    /// <summary>Leaves out what the steps are found not to need, and says whether that was anything.</summary>
    bool Shorten(Look look)
    {
        if (look.Kinds.Count == 0) return false;
        var said = new List<Said>();
        var kinds = new List<(int Step, string? Makes, SayingKind Kind)>();
        var links = new List<(int Saying, int Repeat, string Table, int First)>();
        for (var i = 0; i < steps.Count; i++)
            foreach (var (place, rule) in RulesOf(steps[i]).Index())
            {
                var kind = look.Kinds.GetValueOrDefault(rule, SayingKind.More);
                if (kind == SayingKind.Whole) said.Add(SaidOf(i, place, PartsOf(rule, look.Flagged)));
                else if (kind == SayingKind.Tree) said.AddRange(TreeOf(i, rule, look.Items[rule]));
                else if (kind == SayingKind.Groups)
                    foreach (var repeat in look.Spreads[rule])
                    {
                        var collapse = (Collapse)rule.Rows;
                        links.Add((kinds.Count, repeat, collapse.Table, said.Count));
                        said.AddRange(LinksOf(i, collapse, MadeBy(rule)!, ((Repeat)steps[repeat]).Grows[0], look.Items[rule]));
                    }

                kinds.Add((i, MadeBy(rule), kind));
            }

        var types = contents.Types.ToDictionary(t => t.Name);
        var input = new DetourFinding.Input();
        var names = new FlatTables(input.Bytes, input.Name, input.Typed, input.Field, input.Declared, name => tables[name], name => types.GetValueOrDefault(name));
        foreach (var fact in kinds.Select(k => k.Makes).Concat(outputs).Concat(look.Mentions.SelectMany(m => m))) if (fact is not null) names.LearnTable(fact);
        var formulas = new Formulas(names, input.Formula, said.SelectMany(s => s.Items.Select(i => i.Is).Concat(s.Named.Keys).Concat(s.Named.Values).Concat<object?>([s.Made, s.Begins]).OfType<object>()));

        var whole = input.AllOfIt.Add(new(0));
        var turns = input.Turn.AddRange([.. steps.Select(s => new Turn(s is Repeat, RulesOf(s).Count, whole))]);
        var sayings = input.Saying.AddRange([.. kinds.Select(k => new Saying(turns[k.Step], k.Makes is null ? null : names.TableOf(k.Makes), k.Kind))]);
        var sayingOf = kinds.Select((k, i) => (k.Step, i)).GroupBy(k => k.Step).ToDictionary(g => g.Key, g => g.First().i);
        var makers = new Dictionary<string, int>();
        var clauses = input.Clause.Reserve(said.Count);
        for (var i = 0; i < said.Count; i++)
        {
            var one = said[i];
            var place = one.Kind == ClauseKind.Rule ? makers[one.Makes] = makers.GetValueOrDefault(one.Makes, -1) + 1 : -1;
            input.Clause[clauses[i]] = new(
                sayings[sayingOf[one.Step] + one.Rule], one.Kind, names.TableOf(one.Makes), place, formulas.Of(one.Made), one.Items.Count(item => item.Table is not null), one.Items.Count,
                one.Begins is null ? null : formulas.Of(one.Begins), one.Becomes is null ? null : formulas.Of(one.Becomes));
            input.Item.AddRange([.. one.Items.Select((item, at) => new Item(clauses[i], at, formulas.Of(item.Is), item.Table is null ? null : names.TableOf(item.Table)))]);
            input.Meaning.AddRange([.. one.Named.Select(n => new Meaning(formulas.Of(n.Key), formulas.Of(n.Value)))]);
        }

        input.Grouping.AddRange([.. links.Select(l => new Grouping(sayings[l.Saying], turns[l.Repeat], names.TableOf(l.Table), clauses[l.First], clauses[l.First + 1]))]);
        for (var i = 0; i < steps.Count; i++) input.Mention.AddRange([.. look.Mentions[i].Select(t => new Mention(turns[i], names.TableOf(t)))]);
        input.IsOutput.AddRange([.. outputs.Select(o => new IsOutput(names.TableOf(o)))]);
        var result = OwnRules.Finish(options => DetourFinding.Run(input, Device.SingleCore, options));
        var made = result.Output ?? throw new InvalidOperationException($"Canopy's own rules did not finish: {result.Status} {result.Problem}");
        if (made.GoesByRows.Count == 0 && made.SpareNow.Count == 0) return false;

        var writing = new Writing(made, formulas, numbers);
        var gone = new HashSet<int>();
        foreach (var way in made.GoesByRows)
        {
            var (at, reader) = (links[way.Of.Index].Repeat, said[way.Reader.Index]);
            var repeat = (Repeat)steps[at];
            steps[at] = new Repeat(repeat.Name, repeat.BoundedBy, Seq.Of(reader.Makes), repeat.Rules.Index().SelectMany(r => writing.RulesFor(said.FindIndex(s => s.Step == at && s.Rule == r.Index), r.Item.Name, reader.Makes)).ToSeq());
            gone.Add(reader.Step);
        }

        foreach (var spare in made.SpareNow)
        {
            var (at, clause) = (spare.Step.Index, said[spare.Clause.Index]);
            var repeat = (Repeat)steps[at];
            steps[at] = repeat with { Rules = repeat.Rules.Where((_, i) => i != clause.Rule).Concat(writing.RulesFor(spare.Clause.Index, repeat.Rules[clause.Rule].Name, clause.Makes)).ToSeq() };
        }

        steps = [.. steps.Where((_, i) => !gone.Contains(i))];
        return true;
    }

    /// <summary>Writes the rules that come in the place of others.</summary>
    sealed class Writing(DetourFinding.Output made, Formulas formulas, Numbers numbers)
    {
        readonly Dictionary<(int Case, int Term), int> places = made.At.Index().ToDictionary(a => (a.Item.In.Index, a.Item.Term.Index), a => a.Index);
        readonly Dictionary<(int By, int At), int> saidAs = made.IsSaidAs.ToDictionary(s => (s.By.Index, s.At.Index), s => s.Other.Index);
        readonly ILookup<int, NewTest> tests = made.NewTest.ToLookup(t => t.In.Index);

        public IEnumerable<Rule> RulesFor(int clause, string name, string fact) => made.NewRule.Where(r => r.For.Index == clause).Select(rule => RuleOf(rule, name, fact));

        Rule RuleOf(NewRule rule, string name, string fact)
        {
            var (basis, by) = (made.Basis[rule.By.Index], rule.By.Index);
            var type = (RefType)formulas.TypeOf(made.Term[made.At[basis.Row.Index].Term.Index]);
            var row = numbers.New(type);
            var written = new Dictionary<int, Expr>();

            var (conditions, equal) = (new List<Expr>(), new List<Expr>());
            foreach (var test in tests[by].OrderBy(t => t.Depth).ThenBy(t => t.Test.Index))
                if (test.Kind == TestKind.OfRow) conditions.Add(new FactOf(Bool, Of(test.At.Index), fact));
                else if (test.Kind == TestKind.Plain) Require(Of(test.At.Index));
                else if (made.Term[made.At[test.At.Index].Term.Index].Kind != NodeKind.Local && Itself(test.At.Index) is var own && !own.Equals(Of(test.At.Index))) equal.Add(new Binary(Bool, BinaryKind.Equal, own, Of(test.At.Index)));
            var about = Of(rule.About.Index);
            List<Expr> all = [.. conditions.Concat(equal).Distinct()];
            return new(name, all.Aggregate((Relation)new Scan(type.Table, row), (rows, condition) => new Filter(rows, condition)), new Emit(fact, Seq.Of(about)), ReadsOf(type.Table, all.Append(about)));

            void Require(Expr condition)
            {
                if (condition is Binary { Kind: BinaryKind.And, Type: PrimitiveType { Kind: Primitive.Bool } } both)
                {
                    Require(both.Left);
                    Require(both.Right);
                }
                else
                {
                    conditions.Add(condition);
                }
            }

            // Everything is written as the shortest that is the same.
            Expr Of(int at) => written.TryGetValue(at, out var known) ? known : written[at] = Itself(saidAs[(by, at)]);

            Expr Itself(int at)
            {
                var term = made.Term[made.At[at].Term.Index];
                return term.Kind == NodeKind.Local ? row : (Expr)formulas.Written(term, i => made.Term[i], part => Of(places[(basis.In.Index, part)]));
            }
        }

        static Seq<string> ReadsOf(string table, IEnumerable<Expr> exprs) =>
            exprs.SelectMany(Nodes.All).Select(n => n switch { FactOf fact => fact.Fact, ColumnOf column => column.Table, _ => null }).OfType<string>()
                .Append(table).Distinct().OrderBy(t => t, StringComparer.Ordinal).ToSeq();
    }
}
