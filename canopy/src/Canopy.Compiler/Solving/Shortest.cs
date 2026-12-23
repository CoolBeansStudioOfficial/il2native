using Canopy.Compiler.Plan;

namespace Canopy.Compiler.Solving;

/// <summary>
/// Finds the shortest way to say what the rules say, as far as it can be proven to be the same. Whether two sets of rules that
/// repeat mean the same cannot be decided in general (Shmueli, "Equivalence of Datalog Queries is Undecidable", 1993). What can
/// be is whether each fact of one follows from the rules of the other, by induction over how it was found (Sagiv, "Optimizing
/// Datalog Programs", 1988).
/// </summary>
/// <remarks>
/// Shorter is also faster: a fact that spreads takes at most about twice as long as over the best tree (see <c>Limits</c>), so
/// what a tree or a group finds first only costs time.
/// </remarks>
sealed class Shortest(Func<string, TableDeclaration> tables, IReadOnlyList<string> outputs)
{
    /// <summary>How many cases one rule may have, and how many ways to bring rows together are tried.</summary>
    const int MostCases = 16, MostWays = 256;

    static readonly PrimitiveType Bool = new(Primitive.Bool);

    readonly Numbers numbers = new();
    List<PlanStep> steps = [];

    public List<PlanStep> Of(IEnumerable<PlanStep> given)
    {
        steps = [.. given];
        numbers.Skip([.. steps]);
        for (var isChanged = true; isChanged;) isChanged = WithoutGroups() || WithoutDetour() || WithoutUnread();
        return steps;
    }

    static IEnumerable<Rule> RulesOf(PlanStep step) => step switch
    {
        Repeat repeat => repeat.Rules,
        RunRule run => [run.Rule],
        _ => [],
    };

    static bool Makes(PlanStep step, string fact) => RulesOf(step).Any(r => r.Output is Emit emit && emit.Fact == fact);

    /// <summary>Whether a step has to do with a fact in any way but making it.</summary>
    bool Uses(PlanStep step, string fact) =>
        RulesOf(step).Any(r => r.Reads.Contains(fact)
            || Nodes.All(r).Any(n => n is Expr e && (e.Type is OptionalType optional ? optional.Of : e.Type) is RefType row && row.Table == fact));

    /// <summary>A fact that only says that something is so of one row.</summary>
    bool IsFlag(string fact) => tables(fact) is FactTable { HasValue: false, Combine: Combining.Any, Keys: 1, Nesting: 0, Columns: [{ Type: RefType }] };

    FactOf Flag(string fact, Expr row) => new(Bool, row, fact);

    // Steps whose facts nobody needs.

    bool WithoutUnread()
    {
        var unread = steps.FirstOrDefault(s =>
        {
            var made = RulesOf(s).Select(r => (r.Output as Emit)?.Fact).ToList();
            return made.Count > 0 && made.All(f => f is not null && !outputs.Contains(f) && !steps.Any(other => other != s && Uses(other, f)));
        });
        return unread is not null && steps.Remove(unread);
    }

    // Cases.

    /// <summary>
    /// All cases of a rule, in which facts of earlier rules are replaced by what they were made from. Facts that have no cases stay.
    /// </summary>
    List<Case>? CasesOf(Rule rule, ICollection<string> kept)
    {
        return Case.Of(rule, numbers) is { } first ? AllOf(first, kept) : null;
    }

    List<Case>? AllOf(Case first, ICollection<string> kept)
    {
        var (open, done) = (new Stack<Case>([first]), new List<Case>());
        while (open.Count > 0)
        {
            var next = open.Pop();
            if (Unfolded(next, kept) is not { } ways) done.Add(next);
            else
                foreach (var way in ways) open.Push(way);
            if (open.Count + done.Count > MostCases) return null;
        }

        return done;
    }

    /// <summary>The cases in which one fact of a case can be there, or null if there is none to look into.</summary>
    List<Case>? Unfolded(Case from, ICollection<string> kept)
    {
        foreach (var (row, table) in from.Rows)
        {
            if (tables(table) is not FactTable { Nesting: 0 } fact || fact.Combine is Combining.Sum or Combining.Union or Combining.All) continue;
            if (IsFlag(table))
            {
                // Which row of the fact it is says nothing but what it is about.
                var about = new ColumnOf(fact.Columns[0].Type, row, table, fact.Columns[0].Name);
                var plain = from.Copy();
                plain.Rows.Remove((row, table));
                plain.Name(numbers.New(about.Type), about);
                plain.Require(Flag(table, about));
                return [plain];
            }

            if (kept.Contains(table) || fact.Combine != Combining.Any || WaysOf(fact) is not { } makers) continue;
            return makers.ConvertAll(made =>
            {
                var way = from.Copy();
                way.Rows.Remove((row, table));
                way.Add(made);
                for (var i = 0; i < fact.Columns.Count; i++) way.Equate(new ColumnOf(fact.Columns[i].Type, row, table, fact.Columns[i].Name), made.Head[i]);
                return way;
            });
        }

        foreach (var condition in from.True)
        {
            var read = condition as FactOf ?? (condition as HasValue)?.Optional as FactOf;
            if (read is null || kept.Contains(read.Fact) || tables(read.Fact) is not FactTable { Keys: 1, Nesting: 0 } fact) continue;
            if (condition is FactOf ? !IsFlag(read.Fact) : fact.Combine is not (Combining.Only or Combining.Min or Combining.Max)) continue;
            if (WaysOf(fact) is not { } makers) continue;
            return makers.ConvertAll(made =>
            {
                var way = from.Copy();
                way.True.Remove(condition);
                way.Add(made);
                way.Equate(read.Row, made.Head[0]);
                if (condition is HasValue) way.Equate(new ValueOf(fact.Columns[1].Type, read), made.Head[1]);
                return way;
            });
        }

        return null;
    }

    /// <summary>A case for each rule that makes a fact, or null if one of them has none.</summary>
    List<Case>? WaysOf(FactTable fact)
    {
        var makers = steps.Where(s => Makes(s, fact.Name)).ToList();
        if (makers.Count == 0 || makers.Any(m => m is not RunRule)) return null;
        var ways = makers.ConvertAll(m => Case.Of(((RunRule)m).Rule, numbers));
        return ways.Contains(null) ? null : ways.ConvertAll(w => w!);
    }

    // Proofs.

    /// <summary>What a rule makes of a row: the fact, and when.</summary>
    sealed record Way(string Fact, Case When);

    /// <param name="isAll">Whether all rules must have cases. Otherwise those without are left out, and less can be shown.</param>
    List<Way>? WaysOf(IEnumerable<Rule> rules, ICollection<string> kept, bool isAll)
    {
        var ways = new List<Way>();
        foreach (var rule in rules)
        {
            if (rule.Output is not Emit emit || CasesOf(rule, kept) is not { } cases)
            {
                if (isAll) return null;
                continue;
            }

            ways.AddRange(cases.Select(c => new Way(emit.Fact, c)));
        }

        return ways;
    }

    /// <summary>Whether one of some rules makes a fact of a row where a case holds.</summary>
    bool Follows(Case given, string fact, Expr row, IReadOnlyList<Way> rules)
    {
        if (given.Has(Flag(fact, row))) return true;
        foreach (var rule in rules.Where(r => r.Fact == fact))
        {
            var left = MostWays;
            if (Match(0, new())) return true;

            // Finds rows of the case for those of the rule, one after another.
            bool Match(int at, Dictionary<int, Expr> chosen)
            {
                if (at == rule.When.Rows.Count)
                {
                    if (left-- <= 0) return false;
                    Expr In(Expr expr) => Nodes.Replace(rule.When.Plain(expr), chosen);
                    return given.Plain(In(rule.When.Head[0])).Equals(given.Plain(row)) && rule.When.True.All(c => given.Has(In(c)))
                        && rule.When.Equal.All(e => given.Plain(Nodes.Replace(e.One, chosen)).Equals(given.Plain(Nodes.Replace(e.Other, chosen))));
                }

                var (own, table) = rule.When.Rows[at];
                foreach (var candidate in given.Rows.Where(r => r.Table == table).Select(r => (Expr)r.Row).Concat(NamedRows(given, table, row)))
                    if (Match(at + 1, new(chosen) { [own.Id] = candidate })) return true;
                return false;
            }
        }

        return false;
    }

    /// <summary>A row that is not gone over is there too if something refers to it.</summary>
    static IEnumerable<Expr> NamedRows(Case given, string table, Expr row) =>
        row.Type is RefType of && of.Table == table && !given.Rows.Any(r => r.Row.Equals(given.Plain(row))) ? [given.Plain(row)] : [];

    /// <summary>
    /// How a fact is found, with another one in its place: from other rows that have it, or from none. Null if that cannot be said.
    /// </summary>
    List<(Case When, bool IsStart)>? FoundAs(string fact, string other)
    {
        if (!IsFlag(fact) || !((RefType)((FactTable)tables(fact)).Columns[0].Type).Equals(((FactTable)tables(other)).Columns[0].Type)) return null;
        var result = new List<(Case, bool)>();
        foreach (var maker in steps.Where(s => Makes(s, fact)))
        {
            if (maker is Repeat repeat)
            {
                if (WaysOf(repeat.Rules.Where(r => r.Output is Emit e && e.Fact == fact), [.. repeat.Grows], isAll: true) is not { } ways) return null;
                foreach (var way in ways)
                {
                    var known = way.When.True.OfType<FactOf>().Where(f => f.Fact == fact).ToList();
                    way.When.True.RemoveAll(c => c is FactOf of && of.Fact == fact);
                    foreach (var one in known) way.When.Require(Flag(other, one.Row));
                    result.Add((way.When, known.Count == 0));
                }
            }
            else if (DownOf(((RunRule)maker).Rule, other) is { } down)
            {
                result.AddRange(down);
            }
            else
            {
                return null;
            }
        }

        return result;
    }

    /// <summary>
    /// The same for a state of two values that goes down a tree and never does harm: what is so from the start, and what is so of a
    /// parent and so leads to its child.
    /// </summary>
    List<(Case, bool)>? DownOf(Rule rule, string other)
    {
        if (rule.Rows is not Filter { Input: SolveDown down } only || !only.Condition.Equals(down.After) || rule.Output is not Emit { Columns: [var about] } || !about.Equals(down.Row)
            || !down.After.Type.Equals(Bool) || !OnlyHelps(down.Step.Result, down.Step.State)) return null;
        var result = new List<(Case, bool)>();
        foreach (var isStart in (bool[])[true, false])
        {
            var row = numbers.New(down.Row.Type);
            var parent = Nodes.Replace(down.Parent, new Dictionary<int, Expr> { [down.ParentRow.Id] = row });

            // Whether there is a parent is only left out where it makes no difference.
            if (isStart && down.Start is not Const { Value: "false" }) return null;
            var state = new Const(Bool, isStart ? "false" : "true");
            var gives = Simplify.All(Nodes.Replace(down.Step.Result, new Dictionary<int, Expr> { [down.Step.Row.Id] = row, [down.Step.State.Id] = state }));
            if (gives is Const { Value: "false" }) continue;
            var next = new Case { Head = [row] };
            next.Rows.Add((row, down.Table));
            next.Require(gives);
            if (!isStart)
            {
                next.Require(new HasValue(Bool, parent));
                next.Require(Flag(other, new ValueOf(((OptionalType)parent.Type).Of, parent)));
            }

            if (AllOf(next, [other]) is not { } ways) return null;
            result.AddRange(ways.Select(w => (w, isStart)));
        }

        return result;
    }

    /// <summary>Whether something that is true with a state stays true if the state becomes true.</summary>
    static bool OnlyHelps(Expr expr, Local state) => expr switch
    {
        Local local when local.Equals(state) => true,
        Binary { Kind: BinaryKind.And or BinaryKind.Or } both => OnlyHelps(both.Left, state) && OnlyHelps(both.Right, state),
        Choose choose => !Nodes.All(choose.Condition).Contains(state) && OnlyHelps(choose.IfTrue, state) && OnlyHelps(choose.IfFalse, state),
        _ => !Nodes.All(expr).Contains(state),
    };

    // Detours.

    /// <summary>
    /// Drops a rule of a repeat if everything it finds is found by the others too. If it only takes over what was found before in
    /// another way, along a tree for example, it is enough that the repeat begins with the same and finds the rest itself.
    /// </summary>
    bool WithoutDetour()
    {
        for (var at = 0; at < steps.Count; at++)
        {
            if (steps[at] is not Repeat repeat || repeat.Rules.Count < 2) continue;
            foreach (var rule in repeat.Rules)
            {
                if (rule.Output is not Emit emit || !IsFlag(emit.Fact)) continue;
                var others = repeat.Rules.Where(r => !ReferenceEquals(r, rule)).ToList();
                if (CasesOf(rule, [.. repeat.Grows]) is not { } cases || Ways(others) is not { } ways) continue;
                if (cases.All(c => Follows(c, emit.Fact, c.Head[0], ways)) || Taken(rule, cases, emit.Fact, others, Ways))
                {
                    steps[at] = repeat with { Rules = others.ToSeq() };
                    return true;
                }
            }

            List<Way>? Ways(IEnumerable<Rule> rules) => WaysOf(rules.Where(r => r.Output is Emit e && IsFlag(e.Fact)), [.. repeat.Grows], isAll: false);
        }

        return false;
    }

    /// <summary>Whether a repeat can find for itself what a rule takes over. Adds what it must begin with to its other rules.</summary>
    bool Taken(Rule rule, List<Case> cases, string fact, List<Rule> others, Func<IEnumerable<Rule>, List<Way>?> ways)
    {
        if (cases is not [{ Rows.Count: 0, True: [FactOf known] } only] || only.Equal.Any() || known.Fact == fact || !only.Plain(only.Head[0]).Equals(only.Plain(known.Row)) || FoundAs(known.Fact, fact) is not { } found) return false;
        var more = new List<Rule>();
        foreach (var (start, _) in found.Where(f => f.IsStart))
        {
            if (Follows(start, fact, start.Head[0], ways(others)!)) continue;
            if (RuleOf(start, fact, more.Count == 0 ? rule.Name : $"{rule.Name} {more.Count + 1}") is not { } next) return false;
            more.Add(next);
        }

        if (ways(others.Concat(more)) is not { } all || !found.All(f => Follows(f.When, fact, f.When.Head[0], all))) return false;
        others.AddRange(more);
        return true;
    }

    /// <summary>A case as a rule, if it is about one row and what can be read of it.</summary>
    static Rule? RuleOf(Case case_, string fact, string name)
    {
        if (case_.Rows is not [var (row, table)]) return null;
        var about = case_.Plain(case_.Head[0]);
        if (case_.Equal.Any(e => e.One.Type is not (PrimitiveType or RefType))) return null;
        var conditions = case_.True.Select(case_.Plain).Where(c => c is not Const { Value: "true" }).Concat(case_.Equal.Select(e => new Binary(Bool, BinaryKind.Equal, e.One, e.Other))).Distinct().ToList();
        if (conditions.Append(about).SelectMany(Nodes.All).OfType<Local>().Any(l => !l.Equals(row))) return null;
        var rows = conditions.Aggregate((Relation)new Scan(table, row), (rows, condition) => new Filter(rows, condition));
        return new(name, rows, new Emit(fact, Seq.Of(about)), ReadsOf(table, conditions.Append(about)));
    }

    // Groups.

    /// <summary>
    /// Lets a fact spread from row to row, and not between groups of rows that lead to each other. In such a group all rows get the
    /// fact if one does, provided that it spreads along each of the links that made the groups. Then it is the same.
    /// </summary>
    bool WithoutGroups()
    {
        foreach (var grouping in steps.OfType<RunRule>())
        {
            if (grouping.Rule is not { Rows: Collapse collapse, Output: Emit { Fact: var group, Columns: [var member, var first] } } || !member.Equals(collapse.Row) || !first.Equals(collapse.Group)
                || tables(group) is not FactTable { Combine: Combining.Only } || steps.Any(s => s != grouping && Makes(s, group))) continue;
            foreach (var repeat in steps.OfType<Repeat>())
            {
                if (repeat.Grows is not [var spread] || !IsFlag(spread) || outputs.Contains(spread) || steps.Any(s => s != repeat && Makes(s, spread))) continue;
                if (steps.Where(s => s != repeat && Uses(s, spread)).ToList() is not [RunRule { Rule.Output: Emit { Fact: var own } } reader] || !IsFlag(own) || steps.Any(s => s != reader && Makes(s, own))) continue;
                if (Ungrouped(repeat, spread, reader.Rule, own, group, collapse) is not { } direct) continue;
                steps[steps.IndexOf(repeat)] = new Repeat(repeat.Name, repeat.BoundedBy, Seq.Of(own), direct.ToSeq());
                steps.Remove(reader);
                return true;
            }
        }

        return false;
    }

    /// <summary>The rules of a repeat for rows and not for their groups, or null if that is something else.</summary>
    List<Rule>? Ungrouped(Repeat repeat, string spread, Rule reader, string own, string group, Collapse collapse)
    {
        // Every row must get what its group has, for no other reason.
        if (CasesOf(reader, [spread, group]) is not [{ Rows: [var (all, table)], Head: [var about] } only] || table != collapse.Table || only.Equal.Any() || !only.Plain(about).Equals(all)) return null;
        if (only.True.Select(c => Ungroup(only, c)).Any(c => c is null || (!IsTrue(c) && !c.Equals(Flag(own, all))))) return null;

        var rules = new List<Rule>();
        foreach (var rule in repeat.Rules)
        {
            if (CasesOf(rule, [spread, group]) is not { } cases) return null;
            foreach (var one in cases)
            {
                if (one.Rows is not [var (row, of)] || MemberOf(one.Plain(one.Head[0])) is not { } to) return null;
                var from = one.True.Select(c => one.Plain(c)).OfType<FactOf>().Where(f => f.Fact == spread).Select(f => f.Row).ToList();
                var direct = new Case { Head = [to] };
                direct.Rows.Add((row, of));
                foreach (var (left, right) in one.Equal)
                {
                    // What is the same as a group says nothing of its members.
                    if (Nodes.All(left).Concat(Nodes.All(right)).Any(n => n is FactOf read && (read.Fact == group || read.Fact == spread))) return null;
                    direct.Equate(left, right);
                }

                foreach (var condition in one.True)
                {
                    // A group that gives something to itself gives nothing, so whether it does makes no difference.
                    var plain = one.Plain(condition);
                    if (plain is Binary { Kind: BinaryKind.NotEqual } apart && from.Any(f => (f.Equals(apart.Left) && one.Plain(one.Head[0]).Equals(apart.Right)) || (f.Equals(apart.Right) && one.Plain(one.Head[0]).Equals(apart.Left)))) continue;
                    if (Ungroup(one, condition) is not { } next) return null;
                    direct.Require(next);
                }

                if (RuleOf(direct, own, cases.Count == 1 ? rule.Name : $"{rule.Name} {cases.IndexOf(one) + 1}") is not { } simple || simple.Reads.Contains(group) || simple.Reads.Contains(spread)) return null;
                rules.Add(simple);
            }
        }

        // The fact must reach everyone in a group: along each link, or against each.
        if (WaysOf(rules, [own], isAll: false) is not { } ways) return null;
        var link = numbers.New(collapse.Link.Type);
        var given = new Case();
        given.Rows.Add((link, collapse.Links));
        Expr End(Expr end)
        {
            var optional = Nodes.Replace(end, new Dictionary<int, Expr> { [collapse.Link.Id] = link });
            given.Require(new HasValue(Bool, optional));
            return new ValueOf(((OptionalType)optional.Type).Of, optional);
        }

        var (start, target) = (End(collapse.From), End(collapse.To));
        return Spreads(start, target) || Spreads(target, start) ? rules : null;

        bool Spreads(Expr from, Expr to)
        {
            var case_ = given.Copy();
            case_.Require(Flag(own, from));
            return Follows(case_, own, to, ways);
        }

        static bool IsTrue(Expr condition) => condition is Const { Value: "true" };

        // The row whose group something is.
        Expr? MemberOf(Expr expr) => expr is ValueOf { Optional: FactOf of } && of.Fact == group ? of.Row : null;

        // A condition about groups as one about their members. Every row has a group.
        Expr? Ungroup(Case in_, Expr condition)
        {
            var isKnown = true;
            var result = Simplify.All(Nodes.Rewrite(in_.Plain(condition), node =>
            {
                if (node is HasValue { Optional: FactOf of } && of.Fact == group) return new Const(Bool, "true");
                if (node is not FactOf read || read.Fact != spread) return node;
                if (MemberOf(read.Row) is { } one) return Flag(own, one);
                isKnown = false;
                return node;
            }));
            return isKnown ? result : null;
        }
    }

    static Seq<string> ReadsOf(string table, IEnumerable<Expr> exprs) =>
        exprs.SelectMany(Nodes.All).Select(n => n switch { FactOf fact => fact.Fact, ColumnOf column => column.Table, _ => null }).OfType<string>()
            .Append(table).Distinct().OrderBy(t => t, StringComparer.Ordinal).ToSeq();
}
