using Canopy.Compiler.Plan;

namespace Canopy.Compiler.Solving;

/// <summary>One rule in the general form, while its pipeline is being solved.</summary>
/// <param name="Rows">See <see cref="Solved.Rows"/>.</param>
sealed class General(Relation rows, Func<string, TableDeclaration> tables)
{
    static readonly PrimitiveType Bool = new(Primitive.Bool);
    static readonly PrimitiveType I32 = new(Primitive.I32);
    static readonly PrimitiveType I64 = new(Primitive.I64);
    public static readonly Const True = new(Bool, "true");
    static readonly Const Zero = new(I64, "0");

    public Relation Rows { get; set; } = rows;

    public List<Part> Parts { get; set; } = [];

    public Expr Condition { get; set; } = True;

    /// <summary>What the rule makes, once all of it has been read.</summary>
    public Output Output { get; set; } = null!;

    public string Rule { get; set; } = "";

    /// <summary>Whether a row's results need anything that other rows give, so that they cannot be computed for one row alone.</summary>
    public bool Carries => Parts.Any(p => p is not Named);

    /// <summary>
    /// Whether what a row does to what is carried is the same whatever the totals before it are. Only then do two rows
    /// together do the same kind of thing as one, so that rows can be combined in any grouping.
    /// </summary>
    public bool IsClosed => Parts.All(p => p switch
    {
        CarriedState state => !DependsOnTotal(Parts, state.Next) && !DependsOnTotal(Parts, state.Start),
        CarriedTotal total => !DependsOnTotal(Parts, total.Amount),
        _ => true,
    });

    public static bool DependsOnTotal(IReadOnlyList<Part> parts, Expr expr)
    {
        var from = new Dictionary<int, Part>();
        foreach (var part in parts)
            foreach (var variable in Defined(part)) from[variable.Id] = part;
        var (seen, waiting) = (new HashSet<Part>(), new Stack<object>([expr]));
        while (waiting.Count > 0)
            foreach (var local in Nodes.All(waiting.Pop()).OfType<Local>())
            {
                if (!from.TryGetValue(local.Id, out var part) || !seen.Add(part)) continue;
                if (part is CarriedTotal) return true;
                waiting.Push(part);
            }

        return false;
    }

    /// <summary>The variables of the rows, the outer one first.</summary>
    public IReadOnlyList<Local> RowVariables => VariablesOf(Rows);

    public static IReadOnlyList<Local> VariablesOf(Relation rows) => rows switch
    {
        Scan scan => [scan.Row],
        Expand expand => [.. VariablesOf(expand.Input), expand.Row],
        _ => throw new NotSupportedException(rows.GetType().Name),
    };

    /// <summary>A rule in the general form, or null if it needs more than one pass over rows in their order.</summary>
    public static General? From(Rule rule, Func<string, TableDeclaration> tables)
    {
        var numbers = new Numbers(rule);
        if (From(rule.Rows, numbers, tables) is not { } general) return null;
        if ((rule.Output is WriteBytes write && !general.IsNatural(write.Order)) || !general.IsClosed) return null;
        (general.Output, general.Rule) = (rule.Output, rule.Name);
        return general;
    }

    static General? From(Relation relation, Numbers numbers, Func<string, TableDeclaration> tables)
    {
        switch (relation)
        {
            case Scan scan: return new(scan, tables);

            case Filter filter when From(filter.Input, numbers, tables) is { } general:
                general.Condition = And(general.Condition, filter.Condition);
                return general;

            case Let let when From(let.Input, numbers, tables) is { } general:
                general.Parts.Add(new Named(let.Variable, let.Value));
                return general;

            case Present present when From(present.Input, numbers, tables) is { } general:
                var optional = numbers.New(present.Optional.Type);
                general.Parts.Add(new Named(optional, present.Optional));
                general.Parts.Add(new Named(present.Value, new ValueOf(present.Value.Type, optional)));
                general.Condition = And(general.Condition, new HasValue(Bool, optional));
                return general;

            case Expand expand when From(expand.Input, numbers, tables) is { Rows: Scan scan, Carries: false } general:
                // Where a condition fails the range may be anything, so only one that always means something can be gone over.
                if (general.Inline(expand.Range) is not { } range || (!general.Condition.Equals(True) && Nodes.All(range).Any(n => n is ValueOf))) return null;
                general.Rows = new Expand(scan, range, expand.Row);
                return general;

            case SolveSequence { Input: Unit, Range: null } sequence:
                return new(new Scan(((RefType)sequence.Row.Type).Table, sequence.Row), tables) { Parts = { StateOf(sequence, sequence.Start, false) } };

            case SolveSequence { Range: { } along } sequence when From(sequence.Input, numbers, tables) is { Rows: Scan scan, Carries: false } general && general.Condition.Equals(True):
                if (general.Inline(along) is not { } rows || general.Inline(sequence.Start) is not { } start) return null;
                general.Rows = new Expand(scan, rows, sequence.Row);
                general.Parts.Add(StateOf(sequence, start, true));
                return general;

            case Number number when From(number.Input, numbers, tables) is { } general && general.IsNatural(number.Order):
                var count = numbers.New(I64);
                general.Parts.Add(new CarriedTotal(count, new Choose(I64, general.Condition, new Const(I64, "1"), Zero)));
                general.Parts.Add(new Named(number.Position, new Plan.Convert(I32, count)));
                return general;

            case RunningTotal running when From(running.Input, numbers, tables) is { } general && general.IsNatural(running.Order):
                general.Parts.Add(new CarriedTotal(running.Before, general.Condition.Equals(True) ? running.Amount : new Choose(I64, general.Condition, running.Amount, Zero)));
                return general;

            case SolveDown or SolveUp or Follow or Collapse or Visit:
                var (table, row) = relation switch
                {
                    SolveDown down => (down.Table, down.Row),
                    SolveUp up => (up.Table, up.Row),
                    Follow follow => (follow.Table, follow.Row),
                    Collapse collapse => (collapse.Table, collapse.Row),
                    _ => (((Visit)relation).Table, ((Visit)relation).Row),
                };
                IReadOnlyList<Local> values = relation is Visit ? [numbers.New(Bool)] : ValuesOf(relation);
                var own = Nodes.All(relation).OfType<Local>().Distinct().Select((l, i) => (l, i)).ToDictionary(l => l.l.Id, l => (Expr)new Local(l.l.Type, -1 - l.i));
                return new(new Scan(table, row), tables) { Parts = { new Climbed(Nodes.Replace(relation, own), values.ToSeq()) }, Condition = relation is Visit ? values[0] : True };

            default: return null;
        }
    }

    /// <summary>What a tree or a graph gives each row.</summary>
    public static IReadOnlyList<Local> ValuesOf(Relation from) => from switch
    {
        SolveDown down => [down.Before, down.After],
        SolveUp up => [up.Before, up.After],
        Follow follow => [follow.End, follow.Steps],
        Collapse collapse => [collapse.Group],
        _ => [],
    };

    static CarriedState StateOf(SolveSequence sequence, Expr start, bool restarts) => new(
        sequence.Before, sequence.After, start,
        Nodes.Replace(sequence.Step.Result, new Dictionary<int, Expr> { [sequence.Step.Row.Id] = sequence.Row, [sequence.Step.State.Id] = sequence.Before }),
        sequence.Step.States, restarts);

    public static Expr And(Expr left, Expr right) => left.Equals(True) ? right : right.Equals(True) ? left : new Binary(Bool, BinaryKind.And, left, right);

    /// <summary>An expression over the variables of the rows alone, or null if that would make it too large.</summary>
    public Expr? Inline(Expr expr)
    {
        const int Most = 64;
        var named = Parts.OfType<Named>().ToDictionary(n => n.Variable.Id, n => n.Value);
        for (var i = 0; i < named.Count + 1; i++)
        {
            if (Nodes.All(expr).OfType<Local>().All(l => !named.ContainsKey(l.Id))) return expr;
            expr = Nodes.Replace(expr, named);
            if (Nodes.All(expr).Skip(Most).Any()) return null;
        }

        return null;
    }

    /// <summary>
    /// Whether an order is the one that the rows have already. Facts are kept in the order of their keys, so those say it as
    /// well as the row itself does.
    /// </summary>
    bool IsNatural(Seq<SortKey> order)
    {
        var keys = order.Select(k => k.Descending ? null : Inline(k.Value)).ToList();
        var at = 0;
        foreach (var row in RowVariables)
        {
            if (at < keys.Count && row.Equals(keys[at]))
            {
                at++;
                continue;
            }

            if (tables(((RefType)row.Type).Table) is not FactTable { Nesting: 0 } fact) return false;
            foreach (var column in fact.Columns.Take(fact.Combine == Combining.Union ? fact.Columns.Count : fact.Keys))
                if (at == keys.Count || !new ColumnOf(column.Type, row, fact.Name, column.Name).Equals(keys[at++]))
                    return false;
        }

        return true;
    }

    /// <summary>The same rule with other rows and what is computed for them.</summary>
    public General With(Relation rows, List<Part> parts, Expr condition, Output output) => new(rows, tables) { Rule = Rule, Parts = parts, Condition = condition, Output = output };

    /// <summary>
    /// The same rule with every variable numbered anew, and with other expressions in place of the rows' variables.
    /// </summary>
    public General Renamed(Numbers numbers, IReadOnlyList<Expr>? rows = null)
    {
        var map = new Dictionary<int, Expr>();
        for (var i = 0; i < RowVariables.Count; i++) map[RowVariables[i].Id] = rows is null ? numbers.New(RowVariables[i].Type) : rows[i];
        var copy = new General(rows is null ? Rename(Rows) : Rows, tables) { Rule = Rule };
        foreach (var part in Parts)
        {
            foreach (var variable in Defined(part)) map[variable.Id] = numbers.New(variable.Type);
            copy.Parts.Add(RenamePart(part, map));
        }

        copy.Condition = Nodes.Replace(Condition, map);
        copy.Output = Nodes.Replace(Output, map);
        return copy;

        Relation Rename(Relation relation) => relation switch
        {
            Scan scan => scan with { Row = (Local)map[scan.Row.Id] },
            Expand expand => new Expand(Rename(expand.Input), Nodes.Replace(expand.Range, map), (Local)map[expand.Row.Id]),
            _ => throw new NotSupportedException(relation.GetType().Name),
        };
    }

    public static IEnumerable<Local> Defined(Part part) => part switch
    {
        Named named => [named.Variable],
        CarriedState state => [state.Before, state.After],
        CarriedTotal total => [total.Before],
        Climbed climbed => climbed.Values,
        _ => throw new NotSupportedException(part.GetType().Name),
    };

    /// <summary>A part with other expressions in place of variables. Those it defines must have variables in their place.</summary>
    public static Part RenamePart(Part part, IReadOnlyDictionary<int, Expr> map)
    {
        Local Of(Local variable) => map.TryGetValue(variable.Id, out var known) ? (Local)known : variable;
        return part switch
        {
            Named named => new Named(Of(named.Variable), Nodes.Replace(named.Value, map)),
            CarriedState state => state with { Before = Of(state.Before), After = Of(state.After), Start = Nodes.Replace(state.Start, map), Next = Nodes.Replace(state.Next, map) },
            CarriedTotal total => new CarriedTotal(Of(total.Before), Nodes.Replace(total.Amount, map)),
            Climbed climbed => climbed with { Values = climbed.Values.Select(Of).ToSeq() },
            _ => throw new NotSupportedException(part.GetType().Name),
        };
    }
}

/// <summary>Gives out numbers for variables that nothing uses yet.</summary>
sealed class Numbers
{
    int next;

    public Numbers(params object[] used) =>
        next = used.SelectMany(Nodes.All).OfType<Local>().Select(l => l.Id + 1).Append(0).Max();

    public Local New(PlanType type) => new(type, next++);

    public void Skip(params object[] used) => next = Math.Max(next, new Numbers(used).next);
}
