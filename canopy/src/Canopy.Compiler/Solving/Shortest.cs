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
        do shortest.LeaveUnneeded(); while (shortest.Shorten());
        return shortest.steps;
    }

    static IReadOnlyList<Rule> RulesOf(PlanStep step) => step is Repeat repeat ? repeat.Rules : [((RunRule)step).Rule];

    static string? MadeBy(Rule rule) => (rule.Output as Emit)?.Fact;

    readonly Dictionary<Rule, HashSet<string>> mentions = new(ReferenceEqualityComparer.Instance);

    /// <summary>The tables that a rule has to do with in any way but making them.</summary>
    HashSet<string> MentionsOf(Rule rule)
    {
        if (mentions.TryGetValue(rule, out var known)) return known;
        var all = rule.Reads.ToHashSet();
        foreach (var expr in Nodes.All(rule).OfType<Expr>())
            if ((expr.Type is OptionalType optional ? optional.Of : expr.Type) is RefType row) all.Add(row.Table);
        return mentions[rule] = all;
    }

    // Steps whose facts nobody needs.

    void LeaveUnneeded()
    {
        if (steps.Count == 0) return;
        var input = new UseFinding.Input();
        var all = input.Equation.AddRange([.. steps.Select((_, i) => new Equation(i, -1))]);
        var makers = steps.SelectMany((s, i) => RulesOf(s).Select(r => (Fact: MadeBy(r), Step: i))).Distinct().ToLookup(m => m.Fact ?? "", m => m.Step);
        for (var i = 0; i < steps.Count; i++)
        {
            input.Need.AddRange([.. RulesOf(steps[i]).SelectMany(MentionsOf).Distinct().SelectMany(f => makers[f]).Distinct().Where(m => m != i).Select(m => new Need(all[i], all[m]))]);
            if (RulesOf(steps[i]).Any(r => MadeBy(r) is not { } fact || outputs.Contains(fact))) input.Final.Add(new(all[i]));
        }

        var result = UseFinding.Run(input, Device.SingleCore);
        var used = (result.Output ?? throw new InvalidOperationException($"Canopy's own rules did not finish: {result.Status} {result.Problem}")).IsOfUse.Select(s => s.Step.Index).ToHashSet();
        steps = [.. steps.Where((_, i) => used.Contains(i))];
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

    /// <summary>The fact of a rule that only says that something is so of rows.</summary>
    bool IsFlag(string fact) => tables[fact] is FactTable { HasValue: false, Combine: Combining.Any, Keys: 1, Nesting: 0, Columns: [{ Type: RefType }] };

    /// <summary>A rule as rows and tests, or null if it does more than bring rows together and look at them.</summary>
    Parts? PartsOf(Rule given)
    {
        if (given.Output is not Emit) return null;
        var rule = Nodes.Replace(given, Nodes.All(given).OfType<Local>().Distinct().ToDictionary(l => l.Id, l => (Expr)numbers.New(l.Type)));

        // Going over a fact that something is so of rows is going over these rows.
        var flagged = new Dictionary<Local, Local>();
        foreach (var scan in Nodes.All(rule.Rows).OfType<Scan>())
            if (tables[scan.Table] is FactTable && IsFlag(scan.Table) && !Nodes.All(rule).Any(n => n is not (ColumnOf or Scan) && Nodes.Children(n).Any(c => c.Equals(scan.Row)))) flagged.Add(scan.Row, numbers.New(tables[scan.Table].Columns[0].Type));
        if (flagged.Count > 0) rule = Nodes.Rewrite(rule, node => node is ColumnOf { Row: Local row } && flagged.TryGetValue(row, out var known) ? known : node);
        var parts = new Parts([], [], [], (Emit)rule.Output);
        return Take(rule.Rows) ? parts : null;

        bool Take(Relation rows)
        {
            switch (rows)
            {
                case Unit: return true;

                case Scan scan when flagged.TryGetValue(scan.Row, out var row):
                    parts.Rows.Add((row, ((RefType)row.Type).Table));
                    parts.Tests.Add(new FactOf(Bool, row, scan.Table));
                    return true;

                case Scan scan:
                    parts.Rows.Add((scan.Row, scan.Table));
                    return true;

                case Filter filter when Take(filter.Input):
                    parts.Require(filter.Condition);
                    return true;

                case Let let when Take(let.Input):
                    parts.Named.Add(let.Variable, let.Value);
                    return true;

                case Present present when Take(present.Input):
                    parts.Require(new HasValue(Bool, present.Optional));
                    parts.Named.Add(present.Value, new ValueOf(present.Value.Type, present.Optional));
                    return true;

                case Join join when Take(join.Left) && Take(join.Right): return AreEqual(join.LeftKeys, join.RightKeys);
                case Exists exists when Take(exists.Input) && Take(exists.Other): return AreEqual(exists.Keys, exists.OtherKeys);

                case Expand expand when Take(expand.Input):
                    parts.Rows.Add((expand.Row, ((RefType)expand.Row.Type).Table));
                    parts.Tests.Add(new RangeContains(Bool, expand.Range, expand.Row));
                    return true;

                default: return false;
            }
        }

        bool AreEqual(Seq<Expr> ones, Seq<Expr> others)
        {
            foreach (var (one, other) in ones.Zip(others)) parts.Tests.Add(new Binary(Bool, BinaryKind.Equal, one, other));
            return true;
        }
    }

    /// <summary>What there is to say of a clause, before its formulas are in tables.</summary>
    /// <param name="Rule">Its rule's place in the step.</param>
    sealed record Said(int Step, int Rule, ClauseKind Kind, string Makes, Emit Made, IReadOnlyList<(Expr Is, string? Table)> Items, IReadOnlyDictionary<Local, Expr> Named, Expr? Begins = null, Expr? Becomes = null);

    static Said SaidOf(int step, int rule, Parts parts) =>
        new(step, rule, ClauseKind.Rule, parts.Made.Fact, parts.Made, [.. parts.Rows.Select(r => ((Expr)r.Row, (string?)r.Table)), .. parts.Tests.Select(t => (t, (string?)null))], parts.Named);

    static readonly Dictionary<Local, Expr> NoNames = [];

    /// <summary>What is so of rows of a tree: from the start, and because it is so of a parent. Null if a rule is something else.</summary>
    Said[]? TreeOf(int step, Rule rule)
    {
        if (rule.Rows is not Filter { Input: SolveDown down } only || !only.Condition.Equals(down.After) || rule.Output is not Emit { Columns: [var about] } made || !about.Equals(down.Row)
            || !down.After.Type.Equals(Bool) || !IsFlag(made.Fact)) return null;
        var row = numbers.New(down.Row.Type);
        var parent = Nodes.Replace(down.Parent, new Dictionary<int, Expr> { [down.ParentRow.Id] = row });
        var becomes = Nodes.Replace(down.Step.Result, new Dictionary<int, Expr> { [down.Step.Row.Id] = row, [down.Step.State.Id] = new Local(Bool, Weighing.Here) });
        (Expr, string?)[] items = [(row, down.Table), (becomes, null)];
        var start = new Said(step, 0, ClauseKind.Start, made.Fact, new(made.Fact, Seq.Of<Expr>(row)), items, NoNames, down.Start, becomes);
        return [start, start with { Kind = ClauseKind.Next, Items = [.. items, (new HasValue(Bool, parent), null), (new FactOf(Bool, new ValueOf(((OptionalType)parent.Type).Of, parent), made.Fact), null)] }];
    }

    /// <summary>What it takes for a fact of groups to reach everyone in one: that it spreads along each link, or against each.</summary>
    Said[] LinksOf(int step, Collapse collapse, string group, string spread)
    {
        var link = numbers.New(collapse.Link.Type);
        var row = new RefType(collapse.Table);
        var (from, to) = (End(collapse.From), End(collapse.To));
        Expr[] ends = [new HasValue(Bool, from), new HasValue(Bool, to)];
        return [Reaching(ClauseKind.Along, GroupOf(from), GroupOf(to)), Reaching(ClauseKind.Back, GroupOf(to), GroupOf(from))];

        Expr End(Expr end) => Nodes.Replace(end, new Dictionary<int, Expr> { [collapse.Link.Id] = link });

        Expr GroupOf(Expr end) => new ValueOf(row, new FactOf(new OptionalType(row), new ValueOf(row, end), group));

        Said Reaching(ClauseKind kind, Expr giver, Expr taker) => new(
            step, 0, kind, spread, new(spread, Seq.Of(taker)),
            [(link, collapse.Links), .. ends.Append(new FactOf(Bool, giver, spread)).Append(new Binary(Bool, BinaryKind.NotEqual, giver, taker)).Append(new Binary(Bool, BinaryKind.NotEqual, taker, giver)).Select(t => (t, (string?)null))], NoNames);
    }

    /// <summary>The steps that something said of the facts of repeats can depend on, or be needed for.</summary>
    HashSet<int> StepsToSay(IReadOnlyList<int> repeats)
    {
        var makers = steps.SelectMany((s, i) => RulesOf(s).Select(r => (Fact: MadeBy(r), Step: i))).Distinct().ToLookup(m => m.Fact ?? "", m => m.Step);
        var grown = repeats.SelectMany(r => ((Repeat)steps[r]).Grows).ToHashSet();
        var waiting = new Stack<int>(repeats.Concat(steps.Index().Where(s => s.Item is RunRule run && MentionsOf(run.Rule).Overlaps(grown)).Select(s => s.Index)));
        var all = new HashSet<int>();
        while (waiting.TryPop(out var step))
            if (all.Add(step))
                foreach (var maker in RulesOf(steps[step]).SelectMany(MentionsOf).Distinct().SelectMany(f => makers[f])) waiting.Push(maker);
        return all;
    }

    // What is found.

    /// <summary>Leaves out what the steps are found not to need, and says whether that was anything.</summary>
    bool Shorten()
    {
        var repeats = steps.Index().Where(s => s.Item is Repeat repeat && repeat.Grows.Any(IsFlag)).Select(s => s.Index).ToList();
        if (repeats.Count == 0) return false;
        var toSay = StepsToSay(repeats);
        var said = new List<Said>();
        var kinds = new List<(int Step, string? Makes, SayingKind Kind)>();
        var links = new List<(int Saying, int Repeat, string Table, int First)>();
        for (var i = 0; i < steps.Count; i++)
            foreach (var (place, rule) in RulesOf(steps[i]).Index())
            {
                var kind = SayingKind.More;
                if (toSay.Contains(i))
                    if (PartsOf(rule) is { } parts)
                    {
                        said.Add(SaidOf(i, place, parts));
                        kind = SayingKind.Whole;
                    }
                    else if (steps[i] is RunRule && TreeOf(i, rule) is { } tree)
                    {
                        said.AddRange(tree);
                        kind = SayingKind.Tree;
                    }
                    else if (rule is { Rows: Collapse collapse, Output: Emit { Fact: var group, Columns: [var member, var first] } } && member.Equals(collapse.Row) && first.Equals(collapse.Group))
                    {
                        kind = SayingKind.Groups;
                        foreach (var repeat in repeats)
                            if (steps[repeat] is Repeat { Grows: [var spread] } && tables[spread].Columns is [{ Type: RefType { Table: var about } }] && about == collapse.Table)
                            {
                                links.Add((kinds.Count, repeat, collapse.Table, said.Count));
                                said.AddRange(LinksOf(i, collapse, group, spread));
                            }
                    }

                kinds.Add((i, MadeBy(rule), kind));
            }

        var types = contents.Types.ToDictionary(t => t.Name);
        var input = new DetourFinding.Input();
        var names = new FlatTables(input.Bytes, input.Name, input.Typed, input.Field, input.Declared, name => tables[name], name => types.GetValueOrDefault(name));
        foreach (var fact in kinds.Select(k => k.Makes).Concat(outputs).Concat(steps.SelectMany(RulesOf).SelectMany(MentionsOf))) if (fact is not null) names.LearnTable(fact);
        var formulas = new Formulas(names, input.Formula, said.SelectMany(s => s.Items.Select(i => i.Is).Concat(s.Named.Keys).Concat(s.Named.Values).Concat<object?>([s.Made, s.Begins]).OfType<object>()));

        var turns = input.Turn.AddRange([.. steps.Select(s => new Turn(s is Repeat, RulesOf(s).Count))]);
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
        for (var i = 0; i < steps.Count; i++) input.Mention.AddRange([.. RulesOf(steps[i]).SelectMany(MentionsOf).Distinct().Select(t => new Mention(turns[i], names.TableOf(t)))]);
        input.IsOutput.AddRange([.. outputs.Select(o => new IsOutput(names.TableOf(o)))]);
        var result = DetourFinding.Run(input, Device.SingleCore);
        var made = result.Output ?? throw new InvalidOperationException($"Canopy's own rules did not finish: {result.Status} {result.Problem}");
        if (made.GoesByRows.Count == 0 && made.FirstSpare.Count == 0) return false;

        var writing = new Writing(made, formulas, numbers);
        var gone = new HashSet<int>();
        foreach (var way in made.GoesByRows)
        {
            var (at, reader) = (links[way.Of.Index].Repeat, said[way.Reader.Index]);
            var repeat = (Repeat)steps[at];
            steps[at] = new Repeat(repeat.Name, repeat.BoundedBy, Seq.Of(reader.Makes), repeat.Rules.Index().SelectMany(r => writing.RulesFor(said.FindIndex(s => s.Step == at && s.Rule == r.Index), r.Item.Name, reader.Makes)).ToSeq());
            gone.Add(reader.Step);
        }

        if (gone.Count == 0)
            foreach (var spare in made.FirstSpare)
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
