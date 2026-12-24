using Canopy.Compiler.Plan;
using Canopy.Compiler.Rules;

namespace Canopy.Compiler.Solving;

/// <summary>Has Canopy's own rules put the steps of rules that go over more than one table, or over ranges or sets, in the order in which they do the least. See <see cref="Joining"/>.</summary>
sealed class Joins(Func<string, RowFunction> functions)
{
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
    public static IReadOnlyList<IReadOnlyList<Rule>> Plan(IReadOnlyList<(Rule Rule, bool IsCounted, Seq<string>? Grows)> rules, Func<string, RowFunction> functions)
    {
        var joining = rules.Index().Where(r => Nodes.All(r.Item.Rule.Rows).Any(n => n is Join or Expand or Members)).ToList();
        var result = rules.Select(r => (IReadOnlyList<Rule>)[r.Rule]).ToArray();
        if (joining.Count == 0) return result;
        var first = Placed([.. joining.Select(r => r.Item)], functions, mayTurn: true);

        // Where some rows had better take joins the other way round there are several rules, each for some of the rows.
        var turned = joining.Zip(first).Where(r => r.Second.Turned.Count > 0).ToList();
        var second = turned.Count == 0 ? [] : Placed([.. turned.SelectMany(r => r.Second.Turned.Select(rule => (rule, r.First.Item.IsCounted, r.First.Item.Grows)))], functions, mayTurn: false);
        var next = 0;
        foreach (var ((index, _), (placed, ways)) in joining.Zip(first))
        {
            result[index] = ways.Count == 0 ? [placed] : [.. second.Skip(next).Take(ways.Count).Select(w => w.Rule)];
            next += ways.Count;
        }

        return result;
    }

    static List<(Rule Rule, IReadOnlyList<Rule> Turned)> Placed(IReadOnlyList<(Rule Rule, bool IsCounted, Seq<string>? Grows)> rules, Func<string, RowFunction> functions, bool mayTurn)
    {
        var joins = new Joins(functions);
        var all = rules.Select(r =>
        {
            var isMade = r.Rule.Output is Emit && r.Grows is null;
            var variables = new Dictionary<int, Ref<WalkVariable>>();
            var rows = joins.Add(r.Rule.Rows, null, variables, isMade, isMade && !r.IsCounted, isMade && mayTurn, r.Grows);
            joins.input.EndUse.AddRange([.. VariablesOf(r.Rule.Output).Where(variables.ContainsKey).Select(v => new EndUse(variables[v]))]);
            return rows;
        }).ToList();
        var result = OwnRules.Finish(options => JoinPlacing.Run(joins.input, Device.SingleCore, options));
        var made = result.Output ?? throw new InvalidOperationException($"Canopy's own rules did not finish: {result.Status} {result.Problem}");
        joins.Learn(made);
        return [.. rules.Zip(all, (rule, rows) => (rule.Rule with { Rows = joins.Built(rows) }, joins.Turned(rule.Rule, rows, made)))];
    }

    // From the plan.

    static HashSet<int> VariablesOf(params IEnumerable<object> parts) => [.. parts.SelectMany(Nodes.All).OfType<Local>().Select(l => l.Id)];

    /// <summary>The variables that rows have. Rows that were only asked about give none.</summary>
    public static HashSet<int> GivenBy(Relation rows) => rows switch
    {
        Exists exists => GivenBy(exists.Input),
        Fewer fewer => GivenBy(fewer.Input),
        Filter filter => GivenBy(filter.Input),
        Let let => [.. GivenBy(let.Input), let.Variable.Id],
        Present present => [.. GivenBy(present.Input), present.Value.Id],
        Expand expand => [.. GivenBy(expand.Input), expand.Row.Id],
        Members members => [.. GivenBy(members.Input), members.Member.Id],
        Join join => [.. GivenBy(join.Left), .. GivenBy(join.Right)],
        _ => VariablesOf(rows),
    };

    Rows Add(Relation relation, Ref<WalkStep>? inside, Dictionary<int, Ref<WalkVariable>> variables, bool isReduced, bool mayAsk, bool mayTurn, Seq<string>? grows)
    {
        var steps = new Stack<Relation>();
        while (relation is Filter or Let or Present or Expand or Members or Join or Fewer)
        {
            steps.Push(relation);
            relation = relation switch
            {
                Filter filter => filter.Input,
                Let let => let.Input,
                Present present => present.Input,
                Expand expand => expand.Input,
                Members members => members.Input,
                Fewer fewer => fewer.Input,
                var other => ((Join)other).Left,
            };
        }

        var at = input.Walk.Add(new(inside, isReduced, mayAsk, mayTurn, grows is not null, ReadsGrowing([relation], grows)));
        foreach (var variable in GivenBy(relation)) variables[variable] = input.WalkVariable.Add(new(at, null));
        var rows = new Rows(at, FirstOf(relation), []);
        while (steps.TryPop(out var step)) rows.Steps.Add(Add(step, at, rows.Steps.Count, variables, grows));
        return rows;
    }

    /// <summary>The rows that all begins with. What needs all of some rows has an order of its own for those.</summary>
    Func<Relation> FirstOf(Relation relation)
    {
        Rows Inner(Relation given) => Add(given, null, [], isReduced: true, mayAsk: false, mayTurn: false, grows: null);
        switch (relation)
        {
            case Group group:
                var grouped = Inner(group.Input);
                return () => group with { Input = Built(grouped) };
            case Number number:
                var numbered = Inner(number.Input);
                return () => number with { Input = Built(numbered) };
            case RunningTotal running:
                var totaled = Inner(running.Input);
                return () => running with { Input = Built(totaled) };
            default: return () => relation;
        }
    }

    /// <summary>Whether something reads what becomes more. How deep a row is nested never changes, so asking for that is no such thing.</summary>
    bool ReadsGrowing(IEnumerable<object> parts, Seq<string>? grows) => grows is not null
        && parts.SelectMany(part => Nodes.AllCalled(part, functions)).Any(node => ((node as FactOf)?.Fact ?? (node as Scan)?.Table) is { } read && grows.Contains(read));

    Link Add(Relation step, Ref<Walk> of, int number, Dictionary<int, Ref<WalkVariable>> variables, Seq<string>? grows)
    {
        var place = input.WalkStep.Reserve(1)[0];
        Rows? other = null;
        if (step is Join { Right: var right })
        {
            other = Add(right, place, variables, false, false, false, grows);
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
        var readsGrowing = ReadsGrowing(step is Join { Right: var looked } ? own.Append(looked) : own, grows);
        for (var i = 0; i < used.Count; i++) input.StepUse.Add(new(place, i, variables[used[i]]));
        if (step is Join { LeftKeys: var keys })
            for (var k = 0; k < keys.Count; k++) input.KeyUse.AddRange([.. VariablesOf(keys[k]).Where(variables.ContainsKey).Select(v => new KeyUse(place, k, variables[v]))]);
        var goesOver = step is Join or Expand or Members;
        if (step is Join { LeftKeys: var all }) input.JoinKey.AddRange([.. Enumerable.Range(0, all.Count).Select(k => new JoinKey(place, k))]);
        input.WalkStep[place] = new(of, number, goesOver, other?.At, used.Count, readsGrowing);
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

    // Back to a plan.

    void Learn(JoinPlacing.Output made)
    {
        by = links.ToDictionary(l => l.At.Index);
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
                WalkDeed.Over => step.Join is { } join ? join with { Left = on, Right = Kept(step) } : step.On(on),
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
