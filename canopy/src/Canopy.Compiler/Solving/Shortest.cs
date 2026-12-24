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
    readonly bool forCards;
    bool cardsDiffer;
    List<PlanStep> steps;

    Shortest(Library contents, IReadOnlyList<string> outputs, bool forCards)
    {
        (this.contents, this.outputs, this.forCards) = (contents, outputs, forCards);
        tables = contents.Tables.ToDictionary(t => t.Name);
        steps = [.. contents.Stages.SelectMany(s => s.Steps)];
        numbers = new([.. steps]);
    }

    /// <param name="forCards">Whether the steps are for graphics cards.</param>
    /// <returns>The steps, and whether those for graphics cards can be others.</returns>
    public static (IReadOnlyList<PlanStep> Steps, bool CardsDiffer) Of(Library contents, IReadOnlyList<string> outputs, bool forCards)
    {
        var shortest = new Shortest(contents, outputs, forCards);
        while (shortest.steps.Count > 0 && shortest.Shorten(shortest.LookAt()))
        {
        }

        return (shortest.steps, shortest.cardsDiffer);
    }

    static IReadOnlyList<Rule> RulesOf(PlanStep step) => step is Repeat repeat ? repeat.Rules : [((RunRule)step).Rule];

    static string? MadeBy(Rule rule) => (rule.Output as Emit)?.Fact;

    // What there is to say.

    /// <summary>What rules find of the steps before anything is said of them. See <see cref="Sayings"/>.</summary>
    /// <param name="Mentions">For each step the tables that it has to do with in any way but making them.</param>
    /// <param name="Kinds">How much of each rule clauses say.</param>
    /// <param name="Asked">For a rule that one clause says its rows and tests.</param>
    /// <param name="Known">For such a rule the columns that are a row itself.</param>
    /// <param name="Spreads">For a rule that finds groups the repeats that find something of the rows in them.</param>
    /// <param name="Lines">For a rule of a tree or of groups the lines of the clauses that say it.</param>
    sealed record Look(
        IReadOnlyList<IReadOnlyList<string>> Mentions, IReadOnlyDictionary<object, SayingKind> Kinds, ILookup<object, Laying> Asked, ILookup<object, (object Column, object Scan)> Known, ILookup<object, int> Spreads,
        IReadOnlyDictionary<object, IReadOnlyList<Dictation>> Lines);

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
            made.Laid.Select(l => (Rule: flat.Owners[l.Rule.Index], Line: new Laying(l.At.Index, l.Place, l.What, flat.Parts[l.Node.Index], l.Wrap, l.Other is { } other ? flat.Parts[other.Index] : null)))
                .OrderBy(l => l.Line.At).ThenBy(l => l.Line.Place).ToLookup(l => l.Rule, l => l.Line, ReferenceEqualityComparer.Instance),
            made.IsKnownRow.ToLookup(k => flat.Owners[k.Rule.Index], k => (flat.Parts[k.Column.Index], flat.Parts[k.Scan.Index]), ReferenceEqualityComparer.Instance), made.IsSpreadInGroups.Where(g => placeOf.ContainsKey(g.Repeat.Index)).ToLookup(g => flat.Owners[g.Groups.Index], g => placeOf[g.Repeat.Index], ReferenceEqualityComparer.Instance),
            made.Dictated.GroupBy(l => l.Rule.Index).ToDictionary(
                g => flat.Owners[g.Key], g => Dictation.InOrder(g.Select(l => new Dictation(l.Number, l.Does, l.Node is { } node ? flat.Parts[node.Index] : null, l.A, l.B, l.C, l.D))), ReferenceEqualityComparer.Instance));
    }

    // Clauses.

    /// <summary>A rule as rows and tests. All its variables are different from those of other rules.</summary>
    /// <param name="Named">What the other variables stand for.</param>
    sealed record Parts(List<(Local Row, string Table)> Rows, List<Expr> Tests, Dictionary<Local, Expr> Named, Emit Made);

    /// <summary>A line that <see cref="RowsAndTests"/> wrote, with the parts of a plan that it names, and its place.</summary>
    sealed record Laying(int At, long Place, Lay What, object Node, Wrapping Wrap, object? Other);

    /// <summary>Writes a rule that brings rows together and looks at them as the rows and tests that rules found.</summary>
    /// <param name="lines">What it asks, in order.</param>
    /// <param name="known">Columns of rows of flags, and the scans of those rows.</param>
    Parts PartsOf(Rule given, IReadOnlyList<Laying> lines, IReadOnlyList<(object Column, object Scan)> known)
    {
        var names = Nodes.All(given).OfType<Local>().Distinct().ToDictionary(l => l.Id, l => (Expr)numbers.New(l.Type));
        T Renamed<T>(T node) where T : class => Nodes.Replace(node, names);

        // Going over a fact that something is so of rows is going over these rows.
        var flags = new HashSet<object>(lines.Where(l => l.What == Lay.FlagRow).Select(l => l.Node));
        var flagged = new Dictionary<Local, Local>();
        foreach (var scan in Nodes.All(given.Rows).OfType<Scan>().Where(flags.Contains))
            flagged.TryAdd((Local)Renamed(scan).Row, numbers.New(tables[scan.Table].Columns[0].Type));
        var instead = known.Select(k => (Column: Renamed((Expr)k.Column), Row: flagged[(Local)Renamed((Scan)k.Scan).Row])).ToDictionary(k => k.Column, k => k.Row);
        T Written<T>(T node) where T : class => instead.Count == 0 ? Renamed(node) : Nodes.Rewrite(Renamed(node), n => n is Expr e && instead.TryGetValue(e, out var row) ? row : n);

        var parts = new Parts([], [], [], Written((Emit)given.Output));
        foreach (var line in lines)
            switch (line.What)
            {
                case Lay.Row: var scan = Written((Scan)line.Node); parts.Rows.Add(((Local)scan.Row, scan.Table)); break;
                case Lay.FlagRow:
                    var flag = Renamed((Scan)line.Node);
                    var row = flagged[(Local)flag.Row];
                    parts.Rows.Add((row, ((RefType)row.Type).Table));
                    parts.Tests.Add(new FactOf(Bool, row, flag.Table));
                    break;
                case Lay.Test: parts.Tests.Add(Wrapped(Written((Expr)line.Node), line.Wrap)); break;
                case Lay.Name: var let = Written((Let)line.Node); parts.Named.Add(let.Variable, let.Value); break;
                case Lay.Inside: var present = Written((Present)line.Node); parts.Named.Add(present.Value, new ValueOf(present.Value.Type, present.Optional)); break;
                case Lay.Equal: parts.Tests.Add(new Binary(Bool, BinaryKind.Equal, Written((Expr)line.Node), Written((Expr)line.Other!))); break;
                case Lay.Expand:
                    var expand = Written((Expand)line.Node);
                    parts.Rows.Add((expand.Row, ((RefType)expand.Row.Type).Table));
                    parts.Tests.Add(new RangeContains(Bool, expand.Range, expand.Row));
                    break;
                default: throw new NotSupportedException(line.What.ToString());
            }

        return parts;

        static Expr Wrapped(Expr node, Wrapping wrap) => wrap switch
        {
            Wrapping.Itself => node,
            Wrapping.Inside => new ValueOf(((OptionalType)node.Type).Of, node),
            Wrapping.Has => new HasValue(Bool, node),
            _ => new HasValue(Bool, new ValueOf(((OptionalType)node.Type).Of, node)),
        };
    }

    /// <summary>What there is to say of a clause, before its formulas are in tables.</summary>
    /// <param name="Rule">Its rule's place in the step.</param>
    sealed record Said(int Step, int Rule, ClauseKind Kind, string Makes, Emit Made, IReadOnlyList<(Expr Is, string? Table)> Items, IReadOnlyDictionary<Local, Expr> Named, Expr? Begins = null, Expr? Becomes = null);

    static Said SaidOf(int step, int rule, Parts parts) =>
        new(step, rule, ClauseKind.Rule, parts.Made.Fact, parts.Made, [.. parts.Rows.Select(r => ((Expr)r.Row, (string?)r.Table)), .. parts.Tests.Select(t => (t, (string?)null))], parts.Named);

    static readonly Dictionary<Local, Expr> NoNames = [];

    /// <summary>The clauses that <see cref="Equating"/> wrote for a rule of a tree or of groups.</summary>
    /// <param name="made">What the rule makes.</param>
    /// <param name="group">For groups the fact of them, and the one that spreads.</param>
    Said[] ClausesOf(int step, IReadOnlyList<Dictation> lines, string made, string? group, string? spread)
    {
        var said = new Dictionary<int, Expr>();
        var clauses = new List<(Said Clause, List<(Expr Is, string? Table)> Items)>();
        Expr Of(int line) => said[line];
        foreach (var line in lines)
        {
            if (line.Expression(Of, numbers) is { } expression)
            {
                said.Add(line.Number, expression);
                continue;
            }

            switch (line.Does)
            {
                case Does.Here:
                    said.Add(line.Number, new Local(Bool, Weighing.Here));
                    break;
                case Does.AsRow:
                    said.Add(line.Number, new ValueOf(new RefType(((Collapse)line.Node!).Table), Of(line.A)));
                    break;
                case Does.GroupOf:
                    said.Add(line.Number, new FactOf(new OptionalType(new RefType(((Collapse)line.Node!).Table)), Of(line.A), group!));
                    break;
                case Does.Unwrap:
                    said.Add(line.Number, new ValueOf(((OptionalType)Of(line.A).Type).Of, Of(line.A)));
                    break;
                case Does.Spread or Does.Own:
                    said.Add(line.Number, new FactOf(Bool, Of(line.A), line.Does == Does.Spread ? spread! : made));
                    break;
                case Does.Clause:
                    var fact = spread ?? made;
                    var items = new List<(Expr Is, string? Table)>();
                    clauses.Add((new(step, 0, (ClauseKind)line.A, fact, new(fact, Seq.Of(Of(line.B))), items, NoNames, line.C < 0 ? null : Of(line.C), line.D < 0 ? null : Of(line.D)), items));
                    break;
                case Does.RowItem:
                    clauses[^1].Items.Add((Of(line.A), line.Node is SolveDown down ? down.Table : ((Collapse)line.Node!).Links));
                    break;
                case Does.Item:
                    clauses[^1].Items.Add((Of(line.A), null));
                    break;
                default: throw new NotSupportedException(line.Does.ToString());
            }
        }

        return [.. clauses.Select(c => c.Clause)];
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
                if (kind == SayingKind.Whole) said.Add(SaidOf(i, place, PartsOf(rule, [.. look.Asked[rule]], [.. look.Known[rule]])));
                else if (kind == SayingKind.Tree) said.AddRange(ClausesOf(i, look.Lines[rule], MadeBy(rule)!, null, null));
                else if (kind == SayingKind.Groups)
                    foreach (var repeat in look.Spreads[rule])
                    {
                        links.Add((kinds.Count, repeat, ((Collapse)rule.Rows).Table, said.Count));
                        said.AddRange(ClausesOf(i, look.Lines[rule], MadeBy(rule)!, MadeBy(rule), ((Repeat)steps[repeat]).Grows[0]));
                    }

                kinds.Add((i, MadeBy(rule), kind));
            }

        var types = contents.Types.ToDictionary(t => t.Name);
        var input = new DetourFinding.Input();
        var names = new FlatTables(input.Bytes, input.Name, input.Typed, input.Field, input.Declared, name => tables[name], name => types.GetValueOrDefault(name));
        foreach (var fact in kinds.Select(k => k.Makes).Concat(outputs).Concat(look.Mentions.SelectMany(m => m))) if (fact is not null) names.LearnTable(fact);
        var formulas = new Formulas(names, input.Formula, said.SelectMany(s => s.Items.Select(i => i.Is).Concat(s.Named.Keys).Concat(s.Named.Values).Concat<object?>([s.Made, s.Begins]).OfType<object>()));

        var whole = input.AllOfIt.Add(new(forCards));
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
        cardsDiffer |= made.TreeTakenOver.Count > 0;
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
        readonly ILookup<int, NewCondition> conditionsOf = made.NewCondition.OrderBy(c => c.Last).ThenBy(c => c.Depth).ThenBy(c => c.Test.Index).ThenBy(c => c.Place).ThenBy(c => c.Source.Index).ToLookup(c => c.In.Index);

        public IEnumerable<Rule> RulesFor(int clause, string name, string fact) => made.NewRule.Where(r => r.For.Index == clause).Select(rule => RuleOf(rule, name, fact));

        Rule RuleOf(NewRule rule, string name, string fact)
        {
            var (basis, by) = (made.Basis[rule.By.Index], rule.By.Index);
            var type = (RefType)formulas.TypeOf(made.Term[made.At[basis.Row.Index].Term.Index]);
            var row = numbers.New(type);
            var written = new Dictionary<int, Expr>();

            List<Expr> all =
            [
                .. conditionsOf[by].Select(c => c.Kind switch
                {
                    TestKind.Plain => Itself(c.Is.Index),
                    TestKind.OfRow => new FactOf(Bool, Itself(c.Is.Index), fact),
                    _ => new Binary(Bool, BinaryKind.Equal, Itself(c.Source.Index), Itself(c.Is.Index)),
                }).Distinct(),
            ];
            var about = Of(rule.About.Index);
            return new(name, all.Aggregate((Relation)new Scan(type.Table, row), (rows, condition) => new Filter(rows, condition)), new Emit(fact, Seq.Of(about)), ReadsOf(type.Table, all.Append(about)));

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
