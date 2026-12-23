using Canopy.Compiler.Plan;

namespace Canopy.Compiler.Solving;

/// <summary>
/// Puts the steps of a rule in the order in which they do the least. A condition is tested as soon as all it needs is
/// known. Rows that are only asked whether there are any are looked up and not gone over. And rows that will meet none
/// further on are dropped before they meet others, so what a rule goes over is as much as what it reads and makes, and no
/// more (Yannakakis 1981). Where rows meet in a circle there is no such order. There each row goes over the shorter of two
/// lists and looks up in the other, which no order of whole tables can do as well (Ngo, Porat, Ré and Rudra 2012).
/// </summary>
static class Joins
{
    /// <summary>How many circles of a rule are split. Each doubles its kernels.</summary>
    const int MostCircles = 2;

    /// <summary>One step of a rule, after the rows it begins with.</summary>
    /// <param name="On">The step over some rows.</param>
    /// <param name="Needs">The variables it uses of the rows before it.</param>
    /// <param name="Gives">The variables it defines.</param>
    sealed record Link(Func<Relation, Relation> On, HashSet<int> Needs, HashSet<int> Gives, Join? Join = null);

    /// <summary>The rules that together do what one did.</summary>
    /// <param name="isCounted">Whether it matters how often the rule makes a fact.</param>
    public static IEnumerable<Rule> Plan(Rule rule, bool isCounted)
    {
        if (!Nodes.All(rule.Rows).Any(n => n is Join)) return [rule];
        var (first, links) = Taken(rule.Rows);
        first = Inside(first);
        links = Early(links, ref first);
        if (rule.Output is not Emit) return [rule with { Rows = Whole(first, links) }];
        return Split(links, MostCircles).Select(way =>
        {
            var begin = first;
            if (!isCounted) way = Asked(way, rule.Output, ref begin);
            (begin, way) = Reduced(begin, way);
            return rule with { Rows = Whole(begin, way) };
        });
    }

    /// <summary>The same for rows that something needs all of before the rest of the rule goes on.</summary>
    static Relation Inside(Relation rows)
    {
        Relation Of(Relation input)
        {
            var (first, links) = Taken(input);
            first = Inside(first);
            (first, links) = Reduced(first, Early(links, ref first));
            return Whole(first, links);
        }

        return rows switch
        {
            Group group => group with { Input = Of(group.Input) },
            Number number => number with { Input = Of(number.Input) },
            RunningTotal running => running with { Input = Of(running.Input) },
            _ => rows,
        };
    }

    static HashSet<int> VariablesOf(params object[] parts) => 
        [.. parts.SelectMany(p => p as IEnumerable<object> ?? [p]).SelectMany(Nodes.All).OfType<Local>().Select(l => l.Id)];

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

    static Relation Whole(Relation first, IEnumerable<Link> links) => links.Aggregate(first, (rows, link) => link.On(rows));

    /// <summary>Takes a relation apart into the rows it begins with and what happens to them.</summary>
    static (Relation First, List<Link> Links) Taken(Relation rows)
    {
        var links = new List<Link>();
        while (true)
        {
            Link? link = rows switch
            {
                Filter filter => FilterOf(filter.Condition),
                Let let => new(r => let with { Input = r }, VariablesOf(let.Value), [let.Variable.Id]),
                Present present => new(r => present with { Input = r }, VariablesOf(present.Optional), [present.Value.Id]),
                Expand expand => new(r => expand with { Input = r }, VariablesOf(expand.Range), [expand.Row.Id]),
                Members members => new(r => members with { Input = r }, VariablesOf(members.Set), [members.Member.Id]),
                Join join => LinkOf(join),
                _ => null,
            };
            if (link is null) break;
            links.Insert(0, link);
            rows = rows switch { Filter f => f.Input, Let l => l.Input, Present p => p.Input, Expand e => e.Input, Members m => m.Input, var other => ((Join)other).Left };
        }

        return (rows, links);

        static Link FilterOf(Expr condition) => new(r => new Filter(r, condition), VariablesOf(condition), []);
    }

    static Link LinkOf(Join join) => new(r => join with { Left = r }, VariablesOf(join.LeftKeys), GivenBy(join.Right), join);

    static bool IsJoin(Link link) => link.Join is not null;

    /// <summary>Moves what goes over nothing to where all it needs is known, and into the other rows of a join if it needs only those.</summary>
    static List<Link> Early(List<Link> links, ref Relation first)
    {
        var result = new List<Link>();
        foreach (var link in links)
        {
            var next = link;
            if (IsJoin(link))
            {
                // Steps inside the other rows have an order too.
                var (inner, steps) = Taken(link.Join!.Right);
                steps = Early(steps, ref inner);
                next = LinkOf(link.Join with { Right = Whole(inner, steps) });
            }

            var goesOver = link.On(new Unit()) is Join or Expand or Members;
            var at = result.Count;
            while (!goesOver && at > 0 && !result[at - 1].Gives.Overlaps(next.Needs)) at--;
            if (!goesOver && at > 0 && result[at - 1] is { Join: { } join } before && next.Needs.Count > 0 && next.Needs.IsSubsetOf(before.Gives))
            {
                result[at - 1] = LinkOf(join with { Right = next.On(join.Right) });
                continue;
            }

            result.Insert(at, next);
        }

        return result;
    }

    /// <summary>Only asks whether there are rows, where nothing further on uses them and it does not matter how many there are.</summary>
    static List<Link> Asked(List<Link> links, Output output, ref Relation first)
    {
        for (var i = links.Count - 1; i >= 0; i--)
        {
            if (links[i].Join is not { } join) continue;
            var used = VariablesOf([output, .. links.Skip(i + 1).Select(l => (object)l.On(new Unit()))]);
            if (!used.Overlaps(links[i].Gives)) links[i] = Ask(join.Right, join.LeftKeys, join.RightKeys);
        }

        return Early(links, ref first);
    }

    static Link Ask(Relation other, Seq<Expr> keys, Seq<Expr> otherKeys) => new(r => new Exists(r, other, keys, otherKeys), VariablesOf(keys), []);

    /// <summary>
    /// Drops rows that will meet none. Every join looks for rows by what one of the tables before it has. So tables form a
    /// tree, and from its leaves up each keeps only rows that meet some of every table below it.
    /// </summary>
    static (Relation, List<Link>) Reduced(Relation first, List<Link> links)
    {
        var joins = links.Select((l, i) => (Link: l, At: i)).Where(l => IsJoin(l.Link)).ToList();
        if (joins.Count < 2) return (first, links);

        // What each table gives, with what is computed from that alone. Table zero is what the rule begins with.
        var given = new List<HashSet<int>> { GivenBy(first) };
        foreach (var link in links)
        {
            if (IsJoin(link)) given.Add([.. link.Gives]);
            else if (link.Needs.Count > 0 && given.FirstOrDefault(link.Needs.IsSubsetOf) is { } owner) owner.UnionWith(link.Gives);
            else if (link.Gives.Count > 0) given[0].ExceptWith(link.Gives);
        }

        var result = links.ToList();
        var asked = new Dictionary<int, List<Join>>();
        for (var i = joins.Count - 1; i >= 0; i--)
        {
            var join = result[joins[i].At].Join!;
            if (asked.TryGetValue(i + 1, out var below))
                join = join with { Right = below.Aggregate(join.Right, (rows, b) => new Exists(rows, b.Right, b.LeftKeys, b.RightKeys)) };
            result[joins[i].At] = LinkOf(join);
            var needs = links[joins[i].At].Needs;
            if (needs.Count == 0 || given.FindIndex(needs.IsSubsetOf) is not (>= 0 and var parent) || parent > i) continue;

            // The other rows of the parent must define all that the keys use, and not something computed from them later.
            if (parent > 0 && !needs.IsSubsetOf(GivenBy(links[joins[parent - 1].At].Join!.Right))) continue;
            if (!asked.TryGetValue(parent, out var list)) asked.Add(parent, list = []);
            list.Insert(0, join);
        }

        // The first table's rows are asked about all but the join that comes first, which finds out by itself. Each question is put where
        // all that it needs is known, and then goes to the first such place.
        if (asked.TryGetValue(0, out var all))
            foreach (var join in all.Where(j => !ReferenceEquals(j, result[joins[0].At].Join)))
                result.Insert(result.FindIndex(l => ReferenceEquals(l.Join, join)), Ask(join.Right, join.LeftKeys, join.RightKeys));
        return (first, Early(result, ref first));
    }

    /// <summary>
    /// Where a join looks for rows by what two tables have, one of which was just joined, some rows had better meet the
    /// other table first. Each row takes the way that is shorter for it.
    /// </summary>
    static IEnumerable<List<Link>> Split(List<Link> links, int left)
    {
        for (var i = 0; left > 0 && i + 1 < links.Count; i++)
        {
            if (links[i].Join is not { } near || links[i + 1].Join is not { } far) continue;

            // The keys of the second that the first does not give are enough to find some of its rows.
            var isEarly = far.LeftKeys.Select(k => !VariablesOf(k).Overlaps(links[i].Gives)).ToList();
            if (isEarly.All(e => e) || !isEarly.Contains(true) || VariablesOf(near.LeftKeys).Count == 0) continue;
            Seq<Expr> Some(Seq<Expr> keys, bool early) => keys.Where((_, k) => isEarly[k] == early).ToSeq();
            if (!Some(far.LeftKeys, true).SelectMany(Nodes.All).OfType<Local>().Any()) continue;
            var turned = near with
            {
                Left = far with { LeftKeys = Some(far.LeftKeys, true), RightKeys = Some(far.RightKeys, true) },
                LeftKeys = near.LeftKeys.Concat(Some(far.RightKeys, false)).ToSeq(),
                RightKeys = near.RightKeys.Concat(Some(far.LeftKeys, false)).ToSeq(),
            };
            Link Choice(bool isFirst) => new(
                r => new Fewer(r, near.Right, near.LeftKeys, near.RightKeys, far.Right, Some(far.LeftKeys, true), Some(far.RightKeys, true), isFirst), VariablesOf(near.LeftKeys, Some(far.LeftKeys, true)), []);
            var (before, after) = (links.Take(i).ToList(), links.Skip(i + 2).ToList());
            var other = (Join)turned.Left;
            foreach (var rest in Split(after, left - 1))
            {
                yield return [.. before, Choice(true), links[i], links[i + 1], .. rest];
                yield return [.. before, Choice(false), LinkOf(other), LinkOf(turned), .. rest];
            }

            yield break;
        }

        yield return links;
    }
}
