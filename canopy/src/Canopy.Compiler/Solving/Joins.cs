using Canopy.Compiler.Plan;
using Canopy.Compiler.Rules;

namespace Canopy.Compiler.Solving;

/// <summary>Has Canopy's own rules put the steps of rules that join tables in the order in which they do the least. See <see cref="Joining"/>.</summary>
sealed class Joins
{
    /// <summary>How many circles of a rule are split. Each doubles its kernels.</summary>
    const int MostCircles = 2;

    /// <summary>What a rule does with some rows.</summary>
    /// <param name="First">The rows that it begins with.</param>
    sealed record Rows(Ref<Walk> At, Func<Relation> First, List<Link> Steps);

    /// <summary>One step of a rule, after the rows it begins with.</summary>
    /// <param name="On">The step over some rows, if it is no join.</param>
    sealed record Link(Ref<WalkStep> At, Func<Relation, Relation> On, bool GoesOver, Join? Join = null, Rows? Other = null);

    readonly JoinPlacing.Input input = new();
    readonly Dictionary<Relation, Rows> others = new(ReferenceEqualityComparer.Instance);
    readonly List<Link> links = [];
    readonly Dictionary<Rows, Relation> built = new(ReferenceEqualityComparer.Instance), plain = new(ReferenceEqualityComparer.Instance);
    readonly Dictionary<Link, Relation> kept = new(ReferenceEqualityComparer.Instance);

    /// <summary>Other rows of joins. Those that are equal are one, so that what finds them is made once for all rules.</summary>
    readonly Dictionary<Relation, Relation> same = [];

    Relation Same(Relation rows) => same.TryAdd(rows, rows) ? rows : same[rows];

    // What was found out, by the numbers of steps and rows.
    ILookup<int, Link> homes = Array.Empty<Link>().ToLookup(_ => 0);
    ILookup<int, Link> meeting = Array.Empty<Link>().ToLookup(_ => 0), begin = Array.Empty<Link>().ToLookup(_ => 0);
    Dictionary<int, (int After, int Rank)> places = [];
    HashSet<int> asking = [];

    /// <summary>For each rule the rules that together do what it did.</summary>
    /// <param name="rules">The rules, and whether it matters how often they make a fact.</param>
    public static IReadOnlyList<IReadOnlyList<Rule>> Plan(IReadOnlyList<(Rule Rule, bool IsCounted)> rules)
    {
        var joining = rules.Index().Where(r => Nodes.All(r.Item.Rule.Rows).Any(n => n is Join)).ToList();
        var result = rules.Select(r => (IReadOnlyList<Rule>)[r.Rule]).ToArray();
        if (joining.Count == 0) return result;
        var first = Placed([.. joining.Select(r => r.Item)], mayTurn: true);

        // Where some rows had better take joins the other way round there are several rules, each for some of the rows.
        var turned = joining.Zip(first).Where(r => r.Second.Turned.Count > 0).ToList();
        var second = turned.Count == 0 ? [] : Placed([.. turned.SelectMany(r => r.Second.Turned.Select(rule => (rule, r.First.Item.IsCounted)))], mayTurn: false);
        var next = 0;
        foreach (var ((index, _), (placed, ways)) in joining.Zip(first))
        {
            result[index] = ways.Count == 0 ? [placed] : [.. second.Skip(next).Take(ways.Count).Select(w => w.Rule)];
            next += ways.Count;
        }

        return result;
    }

    static List<(Rule Rule, IReadOnlyList<Rule> Turned)> Placed(IReadOnlyList<(Rule Rule, bool IsCounted)> rules, bool mayTurn)
    {
        var joins = new Joins();
        var all = rules.Select(r =>
        {
            var isMade = r.Rule.Output is Emit;
            var variables = new Dictionary<int, Ref<WalkVariable>>();
            var rows = joins.Add(r.Rule.Rows, null, variables, isMade, isMade && !r.IsCounted, isMade && mayTurn);
            joins.input.EndUse.AddRange([.. VariablesOf(r.Rule.Output).Where(variables.ContainsKey).Select(v => new EndUse(variables[v]))]);
            return rows;
        }).ToList();
        var result = JoinPlacing.Run(joins.input, Device.SingleCore);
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

    Rows Add(Relation relation, Ref<WalkStep>? inside, Dictionary<int, Ref<WalkVariable>> variables, bool isReduced, bool mayAsk, bool mayTurn)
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

        var at = input.Walk.Add(new(inside, isReduced, mayAsk, mayTurn));
        foreach (var variable in GivenBy(relation)) variables[variable] = input.WalkVariable.Add(new(at, null));
        var rows = new Rows(at, FirstOf(relation), []);
        while (steps.TryPop(out var step)) rows.Steps.Add(Add(step, at, rows.Steps.Count, variables));
        return rows;
    }

    /// <summary>The rows that all begins with. What needs all of some rows has an order of its own for those.</summary>
    Func<Relation> FirstOf(Relation relation)
    {
        Rows Inner(Relation given) => Add(given, null, [], isReduced: true, mayAsk: false, mayTurn: false);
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

    Link Add(Relation step, Ref<Walk> of, int number, Dictionary<int, Ref<WalkVariable>> variables)
    {
        var place = input.WalkStep.Reserve(1)[0];
        Rows? other = null;
        if (step is Join { Right: var right })
        {
            other = Add(right, place, variables, false, false, false);
            others[right] = other;
        }

        var used = (step switch
        {
            Filter filter => VariablesOf(filter.Condition),
            Let let => VariablesOf(let.Value),
            Present present => VariablesOf(present.Optional),
            Expand expand => VariablesOf(expand.Range),
            Members members => VariablesOf(members.Set),
            Fewer fewer => VariablesOf([.. fewer.OneKeys, .. fewer.TwoKeys]),
            var join => VariablesOf(((Join)join).LeftKeys),
        }).Where(variables.ContainsKey).ToList();
        for (var i = 0; i < used.Count; i++) input.StepUse.Add(new(place, i, variables[used[i]]));
        if (step is Join { LeftKeys: var keys })
            for (var k = 0; k < keys.Count; k++) input.KeyUse.AddRange([.. VariablesOf(keys[k]).Where(variables.ContainsKey).Select(v => new KeyUse(place, k, variables[v]))]);
        var goesOver = step is Join or Expand or Members;
        input.WalkStep[place] = new(of, number, goesOver, other?.At, used.Count);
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
        }, goesOver, step as Join, other);
        links.Add(link);
        return link;
    }

    // Back to a plan.

    void Learn(JoinPlacing.Output made)
    {
        var by = links.ToDictionary(l => l.At.Index);
        asking = [.. made.OnlyAsks.Select(a => a.Join.Index)];
        var ranks = made.Rank.ToDictionary(r => r.Step.Index, r => r.Number);
        places = made.ComesAfter.ToDictionary(c => c.Step.Index, c => (c.Number, ranks[c.Step.Index]));
        homes = made.HomeOf.Where(h => !by[h.Step.Index].GoesOver || asking.Contains(h.Step.Index)).ToLookup(h => h.Walk.Index, h => by[h.Step.Index]);
        meeting = made.KeepsWhatMeets.Where(k => k.Join is not null).ToLookup(k => k.Join!.Index, k => by[k.Later.Index]);
        begin = made.KeepsWhatMeets.Where(k => k.Join is null).ToLookup(k => input.WalkStep[by[k.Later.Index].At].Of.Index, k => by[k.Later.Index]);
    }

    static Exists Asks(Relation rows, Link join, Relation other) => new(rows, other, join.Join!.LeftKeys, join.Join.RightKeys);

    /// <summary>Rows with their steps in order.</summary>
    Relation Built(Rows rows)
    {
        if (built.TryGetValue(rows, out var known)) return known;

        // What takes a look into other rows comes after what is known at once.
        var between = homes[rows.At.Index].Concat(begin[rows.At.Index])
            .OrderBy(l => places[l.At.Index].After).ThenBy(l => places[l.At.Index].Rank).ThenBy(l => l.Join is not null).ThenBy(l => l.At.Index).ToLookup(l => places[l.At.Index].After);
        var result = between[-1].Aggregate(rows.First(), Between);
        foreach (var (number, step) in rows.Steps.Index())
        {
            if (!step.GoesOver || asking.Contains(step.At.Index)) continue;
            result = step.Join is { } join ? join with { Left = result, Right = Kept(step) } : step.On(result);
            result = between[number].Aggregate(result, Between);
        }

        return built[rows] = Same(result);

        Relation Between(Relation on, Link step) => step.Join is null ? step.On(on) : Asks(on, step, Kept(step));
    }

    /// <summary>The other rows of a join, without those that will meet none.</summary>
    Relation Kept(Link join) => kept.TryGetValue(join, out var known) ? known
        : kept[join] = Same(meeting[join.At.Index].OrderBy(l => l.At.Index).Aggregate(Built(join.Other!), (rows, later) => Asks(rows, later, Kept(later))));

    /// <summary>Rows as they were given, with the steps that belong to them now.</summary>
    Relation Plain(Rows rows) => plain.TryGetValue(rows, out var known) ? known
        : plain[rows] = homes[rows.At.Index].Where(l => !l.GoesOver && !rows.Steps.Contains(l)).OrderBy(l => l.At.Index)
            .Aggregate(rows.Steps.Where(l => StaysIn(rows, l)).Aggregate(rows.First(), PlainOn), (on, step) => step.On(on));

    Relation PlainOn(Relation rows, Link step) => step.Join is { } join ? join with { Left = rows, Right = Plain(step.Other!) } : step.On(rows);

    bool StaysIn(Rows rows, Link step) => step.GoesOver || homes[rows.At.Index].Contains(step);

    /// <summary>
    /// The rules that take some joins one way and the other way round, or none if there is no gain. Where a join looks for rows by what two
    /// tables have, one of which was just joined, some rows had better meet the other table first. Each row takes the way that is shorter for it.
    /// </summary>
    IReadOnlyList<Rule> Turned(Rule rule, Rows rows, JoinPlacing.Output made)
    {
        var numbers = rows.Steps.Index().ToDictionary(s => s.Item.At.Index, s => s.Index);
        var pairs = new List<(int Near, int Far)>();
        foreach (var (near, far) in made.CanTurn.Where(c => numbers.ContainsKey(c.Near.Index)).Select(c => (Near: numbers[c.Near.Index], Far: numbers[c.Far.Index])).Order())
            if (pairs.Count < MostCircles && (pairs.Count == 0 || near > pairs[^1].Far)) pairs.Add((near, far));
        if (pairs.Count == 0) return [];
        var early = made.IsEarlyKey.ToLookup(k => k.Join.Index, k => k.Key);
        return [.. Enumerable.Range(0, 1 << pairs.Count).Select(way =>
        {
            var result = rows.First();
            foreach (var (number, step) in rows.Steps.Index())
            {
                // Nothing between the two joins needs the first, so both can be done where the second is.
                if (pairs.Any(p => p.Near == number) || !StaysIn(rows, step)) continue;
                var at = pairs.FindIndex(p => p.Far == number);
                if (at < 0)
                {
                    result = PlainOn(result, step);
                    continue;
                }

                Join JoinOf(Link link) => link.Join! with { Right = Plain(link.Other!) };
                var (near, far, isFirst) = (JoinOf(rows.Steps[pairs[at].Near]), JoinOf(step), (way >> (pairs.Count - 1 - at) & 1) == 0);
                var isEarly = early[step.At.Index].ToHashSet();
                Seq<Expr> Some(Seq<Expr> keys, bool areEarly) => keys.Where((_, k) => isEarly.Contains(k) == areEarly).ToSeq();
                result = new Fewer(result, near.Right, near.LeftKeys, near.RightKeys, far.Right, Some(far.LeftKeys, true), Some(far.RightKeys, true), isFirst);
                result = isFirst
                    ? far with { Left = near with { Left = result } }
                    : near with
                    {
                        Left = far with { Left = result, LeftKeys = Some(far.LeftKeys, true), RightKeys = Some(far.RightKeys, true) },
                        LeftKeys = near.LeftKeys.Concat(Some(far.RightKeys, false)).ToSeq(),
                        RightKeys = near.RightKeys.Concat(Some(far.LeftKeys, false)).ToSeq(),
                    };
            }

            return rule with { Rows = result };
        })];
    }
}
