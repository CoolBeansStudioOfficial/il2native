using Target = Canopy.Compiler.Division.Target;
using Canopy.Compiler.Plan;
using Canopy.Compiler.Rules;

namespace Canopy.Compiler.Solving;

/// <summary>Has Canopy's own rules put the steps of rules that go over more than one table, or over ranges or sets, in the order in which they do the least. See <see cref="Joining"/>.</summary>
sealed class Joins
{
    Looked looked = null!;
    Walked walked = null!;
    Target target;
    Seq<TableDeclaration> tables = null!;

    /// <summary>The expressions that keys have on the left side, by their numbers.</summary>
    readonly Dictionary<Expr, int> shapes = [];

    /// <summary>The key of each join that meets that is late.</summary>
    Dictionary<int, int> met = [];

    /// <summary>What a rule does with some rows.</summary>
    /// <param name="First">The rows that it begins with.</param>
    sealed record Rows(Ref<Walk> At, Func<Relation> First, List<Link> Steps);

    /// <summary>One step of a rule, after the rows it begins with.</summary>
    /// <param name="On">The step over some rows, if it is no join.</param>
    sealed record Link(Ref<WalkStep> At, Func<Relation, Relation> On, Join? Join = null, Rows? Other = null);

    readonly JoinPlacing.Input input = new();
    readonly Dictionary<Relation, Rows> others = new(ReferenceEqualityComparer.Instance);
    readonly List<Link> links = [];
    readonly Dictionary<Rows, Relation> built = new(ReferenceEqualityComparer.Instance), plain = new(ReferenceEqualityComparer.Instance);
    readonly Dictionary<Link, Relation> kept = new(ReferenceEqualityComparer.Instance);

    /// <summary>Other rows of joins. Those that are equal are one, so that what finds them is made once for all rules.</summary>
    readonly Dictionary<Relation, Relation> same = [];

    Relation Same(Relation rows) => same.TryAdd(rows, rows) ? rows : same[rows];

    /// <summary>What rules say of the parts of rules. Equal parts are one, and so is what is said of them.</summary>
    sealed class Looked
    {
        public Dictionary<object, SortedSet<int>> Offered { get; } = [];
        public Dictionary<object, bool> GoesOver { get; } = [];
        public HashSet<object> OrdersInside { get; } = [];

        /// <summary>By the number of the rule, what reads what becomes more, and the steps that do so themselves.</summary>
        public HashSet<(int Rule, object Node)> ReadsMore { get; } = [];

        public HashSet<(int Rule, object Node)> StepReadsMore { get; } = [];

        /// <summary>The rules, by their numbers, whose steps have an order to be found.</summary>
        public HashSet<int> NeedsPlacing { get; } = [];

        /// <summary>The expressions whose values are ordered by one word.</summary>
        public HashSet<object> OneWord { get; } = [];
    }

    static Looked Look(IReadOnlyList<(Rule Rule, bool IsCounted, Seq<string>? Grows)> rules, Library contents, Func<string, RowFunction> functions)
    {
        var (tables, types) = (contents.Tables.ToDictionary(t => t.Name), contents.Types.ToDictionary(t => t.Name));
        var given = new Offers.Input();
        var names = new FlatTables(given.Bytes, given.Name, given.Typed, given.Field, given.Declared, name => tables[name], name => types.GetValueOrDefault(name));
        foreach (var fact in rules.SelectMany(r => r.Grows?.ToList() ?? [])) names.LearnTable(fact);
        var flat = new Flat(
            names, (given.Node, given.Inside, given.Together, given.Owner), [.. rules.Select(r => ((IReadOnlyList<Rule>)[r.Rule], false))], [], functions, out var owners);
        var numbers = flat.Owners.Index().Where(o => o.Item is Rule).Select((o, i) => (Owner: owners[o.Index].Index, Rule: i)).ToDictionary(o => o.Owner, o => o.Rule);
        foreach (var (owner, rule) in flat.Owners.Index().Where(o => o.Item is Rule).Zip(rules, (o, r) => (o.Index, r)))
            foreach (var fact in rule.Grows?.ToList() ?? []) given.GrownBy.Add(new(owners[owner], names.TableOf(fact)));
        var result = OwnRules.Finish(options => Offers.Run(given, Device.SingleCore, options));
        var said = result.Output ?? throw new InvalidOperationException($"Canopy's own rules did not finish: {result.Status} {result.Problem}");
        var looked = new Looked();
        foreach (var one in said.OffersVariable)
        {
            var rows = flat.Parts[one.Rows.Index];
            if (!looked.Offered.TryGetValue(rows, out var variables)) looked.Offered.Add(rows, variables = []);
            variables.Add(((Local)flat.Parts[one.Variable.Index]).Id);
        }

        foreach (var step in said.IsRowStep) looked.GoesOver[flat.Parts[step.Relation.Index]] = step.GoesOver;
        foreach (var one in said.OrdersInside) looked.OrdersInside.Add(flat.Parts[one.Relation.Index]);
        foreach (var one in said.ReadsMore)
            if (numbers.TryGetValue(one.Rule.Index, out var rule)) looked.ReadsMore.Add((rule, flat.Parts[one.Node.Index]));
        foreach (var one in said.StepReadsMore)
            if (numbers.TryGetValue(one.Rule.Index, out var rule)) looked.StepReadsMore.Add((rule, flat.Parts[one.Step.Index]));
        foreach (var one in said.NeedsPlacing) looked.NeedsPlacing.Add(numbers[one.Rule.Index]);
        foreach (var one in said.IsOneWordKey) looked.OneWord.Add(flat.Parts[one.Node.Index]);
        return looked;
    }

    // What was found out, by the numbers of steps and rows.
    Dictionary<int, Link> by = [];
    ILookup<int, BuiltLine> builtLines = Array.Empty<BuiltLine>().ToLookup(_ => 0);
    ILookup<int, PlainLine> plainLines = Array.Empty<PlainLine>().ToLookup(_ => 0);
    ILookup<int, Link> meeting = Array.Empty<Link>().ToLookup(_ => 0);

    /// <summary>For each rule the rules that together do what it did.</summary>
    /// <param name="rules">
    /// The rules, whether it matters how often they make a fact, and for those of a repeat the facts that grow in it. Those go over rows that become
    /// more, so nothing is asked of rows ahead of time there, and each stays one rule. Its tests and values come as early as they can.
    /// </param>
    /// <param name="functions">The row functions by name.</param>
    /// <param name="target">What the rules are placed for, which says whether joins may meet. See <see cref="Join.Meets"/>.</param>
    public static IReadOnlyList<IReadOnlyList<Rule>> Plan(IReadOnlyList<(Rule Rule, bool IsCounted, Seq<string>? Grows)> rules, Library contents, Func<string, RowFunction> functions, Target target)
    {
        var result = rules.Select(r => (IReadOnlyList<Rule>)[r.Rule]).ToArray();
        if (rules.Count == 0) return result;
        var looked = Look(rules, contents, functions);
        var joining = rules.Index().Where(r => looked.NeedsPlacing.Contains(r.Index)).ToList();
        if (joining.Count == 0) return result;
        var first = Placed([.. joining.Select(r => (r.Item, r.Index))], looked, isFirstRound: true, target, contents);

        // Where some rows had better take joins the other way round there are several rules, each for some of the rows.
        var turned = joining.Zip(first).Where(r => r.Second.Turned.Count > 0).ToList();
        List<(Rule Rule, bool IsCounted, Seq<string>? Grows)> ways = [.. turned.SelectMany(r => r.Second.Turned.Select(rule => (rule, r.First.Item.IsCounted, r.First.Item.Grows)))];
        var second = turned.Count == 0 ? [] : Placed([.. ways.Select((w, i) => (w, i))], Look(ways, contents, functions), isFirstRound: false, target, contents);
        var next = 0;
        foreach (var ((index, _), (placed, turns)) in joining.Zip(first))
        {
            result[index] = turns.Count == 0 ? [placed] : [.. second.Skip(next).Take(turns.Count).Select(w => w.Rule)];
            next += turns.Count;
        }

        return result;
    }

    static List<(Rule Rule, IReadOnlyList<Rule> Turned)> Placed(IReadOnlyList<((Rule Rule, bool IsCounted, Seq<string>? Grows) Given, int Number)> rules, Looked looked, bool isFirstRound, Target target, Library contents)
    {
        var joins = new Joins { looked = looked, target = target, tables = contents.Tables };
        var all = rules.Select(r =>
        {
            var (rule, isCounted, grows) = r.Given;
            var variables = new Dictionary<int, Ref<WalkVariable>>();
            joins.walked = new(r.Number, rule.Output is Emit, isCounted, isFirstRound, grows is not null);
            var rows = joins.Add(rule.Rows, null, variables, WalkPlace.Rule);
            joins.input.EndUse.AddRange([.. VariablesOf(rule.Output).Where(variables.ContainsKey).Select(v => new EndUse(variables[v]))]);
            return rows;
        }).ToList();
        var result = OwnRules.Finish(options => JoinPlacing.Run(joins.input, Device.SingleCore, options));
        var made = result.Output ?? throw new InvalidOperationException($"Canopy's own rules did not finish: {result.Status} {result.Problem}");
        joins.Learn(made);
        return [.. rules.Zip(all, (rule, rows) => (rule.Given.Rule with { Rows = joins.Built(rows) }, joins.Turned(rule.Given.Rule, rows, made)))];
    }

    // From the plan.

    static HashSet<int> VariablesOf(params IEnumerable<object> parts) => [.. parts.SelectMany(Nodes.All).OfType<Local>().Select(l => l.Id)];

    /// <summary>What there is to say of the rule that is gone through.</summary>
    sealed record Walked(int Number, bool IsEmitted, bool IsCounted, bool IsFirstRound, bool IsRepeated);

    Rows Add(Relation relation, Ref<WalkStep>? inside, Dictionary<int, Ref<WalkVariable>> variables, WalkPlace walkPlace, bool isInner = false)
    {
        var steps = new Stack<Relation>();
        while (looked.GoesOver.ContainsKey(relation))
        {
            steps.Push(relation);
            relation = (Relation)Nodes.Children(relation).First();
        }

        isInner |= walkPlace == WalkPlace.Inner;
        var at = input.Walk.Add(new(
            inside, walkPlace, walked.IsEmitted, walked.IsCounted, walked.IsFirstRound, walked.IsRepeated && !isInner, !isInner && looked.ReadsMore.Contains((walked.Number, relation)), target, walked.IsRepeated));
        foreach (var variable in looked.Offered.GetValueOrDefault(relation) ?? []) variables[variable] = input.WalkVariable.Add(new(at, null));
        var rows = new Rows(at, FirstOf(relation), []);
        while (steps.TryPop(out var step)) rows.Steps.Add(Add(step, at, rows.Steps.Count, variables, isInner));
        return rows;
    }

    /// <summary>The rows that all begins with. What needs all of some rows has an order of its own for those.</summary>
    Func<Relation> FirstOf(Relation relation)
    {
        Rows Inner(Relation given) => Add(given, null, [], WalkPlace.Inner);
        if (!looked.OrdersInside.Contains(relation)) return () => relation;
        var inner = Inner((Relation)Nodes.Children(relation).First());
        return () => relation switch
        {
            Group group => group with { Input = Built(inner) },
            Number number => number with { Input = Built(inner) },
            RunningTotal running => running with { Input = Built(inner) },
            _ => throw new NotSupportedException(relation.GetType().Name),
        };
    }

    Link Add(Relation step, Ref<Walk> of, int number, Dictionary<int, Ref<WalkVariable>> variables, bool isInner)
    {
        var place = input.WalkStep.Reserve(1)[0];
        Rows? other = null;
        if (step is Join { Right: var right })
        {
            other = Add(right, place, variables, WalkPlace.Other, isInner);
            others[right] = other;
        }

        IEnumerable<object> own = step switch
        {
            Filter filter => [filter.Condition],
            Let let => [let.Value],
            Present present => [present.Optional],
            Expand expand => [expand.Range],
            Members members => [members.Set],
            Fewer fewer => [.. fewer.OneKeys, .. fewer.TwoKeys],
            var join => ((Join)join).LeftKeys,
        };
        var used = VariablesOf(own).Where(variables.ContainsKey).ToList();
        var readsGrowing = !isInner && looked.StepReadsMore.Contains((walked.Number, step));
        for (var i = 0; i < used.Count; i++) input.StepUse.Add(new(place, i, variables[used[i]]));
        if (step is Join { LeftKeys: var keys })
            for (var k = 0; k < keys.Count; k++) input.KeyUse.AddRange([.. VariablesOf(keys[k]).Where(variables.ContainsKey).Select(v => new KeyUse(place, k, variables[v]))]);
        var over = looked.GoesOver[step];
        if (step is Join { LeftKeys: var all } looking)
        {
            var (table, columns) = ColumnsOf(looking);
            input.KeyList.AddRange([.. Enumerable.Range(0, all.Count).Select(k => new KeyList(place, k, table, IsInTable(looking, table, columns, k)))]);
            input.JoinKey.AddRange([.. Enumerable.Range(0, all.Count).Select(k => new JoinKey(place, k))]);
            input.KeyShape.AddRange([.. all.Select((key, k) => new KeyShape(place, k, looked.OneWord.Contains(key) ? Shape(key) : -1))]);
        }
        input.WalkStep[place] = new(of, number, over, other?.At, used.Count, readsGrowing);
        if (step switch { Let let => let.Variable, Present present => present.Value, Expand expand => expand.Row, Members members => members.Member, _ => null } is { } given)
            variables[given.Id] = input.WalkVariable.Add(new(of, place));
        Link link = new(place, rows => step switch
        {
            Filter filter => filter with { Input = rows },
            Let let => let with { Input = rows },
            Present present => present with { Input = rows },
            Expand expand => expand with { Input = rows },
            Members members => members with { Input = rows },
            Fewer fewer => fewer with { Input = rows, One = Built(others[fewer.One]), Two = Built(others[fewer.Two]) },
            _ => throw new NotSupportedException(step.GetType().Name),
        }, step as Join, other);
        links.Add(link);
        return link;
    }

    /// <summary>The number of the table that the other rows of a join are of, or -1, and for each of its keys which column of that it is, or -1.</summary>
    (int Table, int[] Columns) ColumnsOf(Join join)
    {
        var rows = join.Right;
        while (rows is Filter or Let or Present) rows = (Relation)Nodes.Children(rows).First();
        if (rows is not Scan scan) return (-1, []);
        var table = tables.Index().Where(t => t.Item.Name == scan.Table).Select(t => t.Index).DefaultIfEmpty(-1).First();
        if (table < 0) return (-1, []);
        return (table, [.. join.RightKeys.Select(key => key is ColumnOf { Row: Local row } column && row.Id == scan.Row.Id
            ? tables[table].Columns.Index().Where(c => c.Item.Name == column.Name).Select(c => c.Index).DefaultIfEmpty(-1).First() : -1)]);
    }

    /// <summary>Whether a table has rows with the same values of all keys but one together, in the order of that one: facts are in the order of their columns.</summary>
    bool IsInTable(Join join, int table, int[] columns, int last) =>
        table >= 0 && join.Right is Scan && tables[table] is FactTable { Nesting: 0, Limit: 0 } fact && fact.Columns[0].Type is RefType && columns[last] == columns.Length - 1
        && columns.Where((_, k) => k != last).Order().SequenceEqual(Enumerable.Range(0, columns.Length - 1));

    int Shape(Expr key) => shapes.TryGetValue(key, out var number) ? number : shapes[key] = shapes.Count;

    /// <summary>A join that goes over other rows, with the late key last if it meets.</summary>
    Join Ordered(Join join, int step, Relation on, Relation other)
    {
        if (!met.TryGetValue(step, out var late) || on is not Join) return join with { Left = on, Right = other };
        Seq<Expr> Last(Seq<Expr> keys) => keys.Where((_, i) => i != late).Append(keys[late]).ToSeq();
        return join with { Left = on, Right = other, LeftKeys = Last(join.LeftKeys), RightKeys = Last(join.RightKeys), Meets = true };
    }

    // Back to a plan.

    void Learn(JoinPlacing.Output made)
    {
        by = links.ToDictionary(l => l.At.Index);
        met = made.Met.ToDictionary(m => m.Far.Index, m => m.Key);
        builtLines = made.BuiltLine.OrderBy(l => l.After).ThenBy(l => l.Phase).ThenBy(l => l.Rank).ThenBy(l => l.Step.Index).ToLookup(l => l.Of.Index);
        plainLines = made.PlainLine.OrderBy(l => l.Phase).ThenBy(l => l.Step.Index).ToLookup(l => l.Of.Index);
        meeting = made.KeepsWhatMeets.Where(k => k.Join is not null).ToLookup(k => k.Join!.Index, k => by[k.Later.Index]);
    }

    static Exists Asks(Relation rows, Link join, Relation other) => new(rows, other, join.Join!.LeftKeys, join.Join.RightKeys);

    /// <summary>Rows with their steps in order.</summary>
    Relation Built(Rows rows) => built.TryGetValue(rows, out var known) ? known
        : built[rows] = Same(builtLines[rows.At.Index].Aggregate(rows.First(), (on, line) =>
        {
            var step = by[line.Step.Index];
            return line.Do switch
            {
                WalkDeed.Over => step.Join is { } join ? Ordered(join, step.At.Index, on, Kept(step)) : step.On(on),
                WalkDeed.Ask => Asks(on, step, Kept(step)),
                _ => step.On(on),
            };
        }));

    /// <summary>The other rows of a join, without those that will meet none.</summary>
    Relation Kept(Link join) => kept.TryGetValue(join, out var known) ? known
        : kept[join] = Same(meeting[join.At.Index].OrderBy(l => l.At.Index).Aggregate(Built(join.Other!), (rows, later) => Asks(rows, later, Kept(later))));

    /// <summary>Rows as they were given, with the steps that belong to them now.</summary>
    Relation Plain(Rows rows) => plain.TryGetValue(rows, out var known) ? known
        : plain[rows] = plainLines[rows.At.Index].Aggregate(rows.First(), (on, line) => PlainOn(on, by[line.Step.Index]));

    Relation PlainOn(Relation rows, Link step) => step.Join is { } join ? join with { Left = rows, Right = Plain(step.Other!) } : step.On(rows);

    /// <summary>The rules that take some joins one way and the other way round, or none if there is no gain. See <see cref="Recipes"/>.</summary>
    IReadOnlyList<Rule> Turned(Rule rule, Rows rows, JoinPlacing.Output made)
    {
        var lines = made.TurnedLine.Where(l => l.Of.Index == rows.At.Index).GroupBy(l => l.Way).OrderBy(w => w.Key).ToList();
        if (lines.Count == 0) return [];
        var keys = made.TurnedKey.Where(k => k.Of.Index == rows.At.Index).OrderBy(k => k.Group).ThenBy(k => k.Key).ToLookup(k => (k.Way, k.At, k.Sub));
        return [.. lines.Select(way => rule with { Rows = way.OrderBy(l => l.At).ThenBy(l => l.Sub).Aggregate(rows.First(), On) })];

        Relation On(Relation result, TurnedLine line)
        {
            var step = by[line.Step.Index];
            if (line.What == TurnKind.Plain) return PlainOn(result, step);
            var its = keys[(line.Way, line.At, line.Sub)].ToList();
            if (line.What == TurnKind.Join) return step.Join! with { Left = result, Right = Plain(step.Other!), LeftKeys = Keys(its, false), RightKeys = Keys(its, true) };
            var near = by[line.Other!.Index];
            var (one, two) = (its.Where(k => k.Group == 0).ToList(), its.Where(k => k.Group == 1).ToList());
            return new Fewer(result, Plain(near.Other!), Keys(one, false), Keys(one, true), Plain(step.Other!), Keys(two, false), Keys(two, true), line.IsFirst);
        }

        Seq<Expr> Keys(List<TurnedKey> of, bool isRight) =>
            of.Select(k => by[k.From.Index].Join!).Zip(of).Select(j => isRight != j.Second.IsSwapped ? j.First.RightKeys[j.Second.Key] : j.First.LeftKeys[j.Second.Key]).ToSeq();
    }
}
