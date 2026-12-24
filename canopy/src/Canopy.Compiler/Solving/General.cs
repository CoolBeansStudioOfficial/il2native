using Canopy.Compiler.Plan;
using Canopy.Compiler.Rules;
using Part = Canopy.Compiler.Plan.Part;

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

    /// <summary>The same as a step of a plan.</summary>
    public Solved AsSolution() => new(Rule, Rows, Parts.ToSeq(), Seq.Of(new Result(Rule, Condition, Output)));

    /// <summary>The variables of the rows, the outer one first.</summary>
    public IReadOnlyList<Local> RowVariables => VariablesOf(Rows);

    public static IReadOnlyList<Local> VariablesOf(Relation rows) => rows switch
    {
        Scan scan => [scan.Row],
        Expand expand => [.. VariablesOf(expand.Input), expand.Row],
        _ => throw new NotSupportedException(rows.GetType().Name),
    };

    /// <summary>What there is to know of rules before they are solved. See <see cref="Generalizing"/>.</summary>
    /// <param name="Others">The rules, by their numbers, that need more than one pass over rows in their order.</param>
    /// <param name="Tilings">The columns of ranges that rules had better go through tables along.</param>
    /// <param name="WithValues">The repeats, by their numbers, that find values.</param>
    /// <param name="Forms">For each rule, by its number, its steps in the general form, the first one first.</param>
    public sealed record Finding(HashSet<int> Others, IReadOnlyList<Tiling> Tilings, HashSet<int> WithValues, ILookup<int, (Relation Step, StepForm Form)> Forms);

    /// <param name="rules">The rules that are in no repeat.</param>
    public static Finding Find(IReadOnlyList<Rule> rules, IReadOnlyList<Repeat> repeats, Library contents)
    {
        var (tables, types) = (contents.Tables.ToDictionary(t => t.Name), contents.Types.ToDictionary(t => t.Name));
        var functions = contents.Functions.Concat<RowFunction>(contents.Descriptions).ToDictionary(f => f.Name);
        var input = new GeneralFinding.Input();
        var names = new FlatTables(input.Bytes, input.Name, input.Typed, input.Field, input.Declared, name => tables[name], name => types.GetValueOrDefault(name));
        var flat = new Flat(names, (input.Node, input.Inside, input.Together, input.Owner), [(rules, false), .. repeats.Select(r => ((IReadOnlyList<Rule>)r.Rules, true))], [], name => functions[name], out _);
        var result = OwnRules.Finish(options => GeneralFinding.Run(input, Device.SingleCore, options));
        var made = result.Output ?? throw new InvalidOperationException($"Canopy's own rules did not finish: {result.Status} {result.Problem}");

        // The rules come first among all owners, and are the first that belong together.
        return new(
            [.. made.IsNotGeneral.Select(n => n.Rule.Index)],
            [.. made.TiledBy.Select(t => new Tiling(names.Tables[t.Owner.Index].Name, names.Names[t.Column.Index], names.Tables[t.Table.Index].Name))],
            [.. made.FindsValues.Select(f => f.Repeat.Index - 1)],
            made.Formed.OrderBy(f => f.Before).ToLookup(f => f.Rule.Index, f => ((Relation)flat.Parts[f.Step.Index], f.Form)));
    }

    /// <summary>A rule in the general form, as <see cref="Generalizing"/> says each of its steps is in that.</summary>
    public static General From(Rule rule, IEnumerable<(Relation Step, StepForm Form)> steps, Func<string, TableDeclaration> tables)
    {
        var numbers = new Numbers(rule);
        General general = null!;
        foreach (var (step, form) in steps)
            switch (form)
            {
                case StepForm.Rows:
                    general = new((Scan)step, tables);
                    break;

                case StepForm.Over:
                    var expand = (Expand)step;
                    general.Rows = new Expand(general.Rows, general.Inline(expand.Range), expand.Row);
                    break;

                case StepForm.Test:
                    general.Condition = And(general.Condition, ((Filter)step).Condition);
                    break;

                case StepForm.Name:
                    var let = (Let)step;
                    general.Parts.Add(new Named(let.Variable, let.Value));
                    break;

                case StepForm.Present:
                    var present = (Present)step;
                    var optional = numbers.New(present.Optional.Type);
                    general.Parts.Add(new Named(optional, present.Optional));
                    general.Parts.Add(new Named(present.Value, new ValueOf(present.Value.Type, optional)));
                    general.Condition = And(general.Condition, new HasValue(Bool, optional));
                    break;

                case StepForm.Sequence:
                    var sequence = (SolveSequence)step;
                    general = new(new Scan(((RefType)sequence.Row.Type).Table, sequence.Row), tables);
                    general.Parts.Add(StateOf(sequence, sequence.Start, false));
                    break;

                case StepForm.SequenceOver:
                    var along = (SolveSequence)step;
                    general.Rows = new Expand(general.Rows, general.Inline(along.Range!), along.Row);
                    general.Parts.Add(StateOf(along, general.Inline(along.Start), true));
                    break;

                case StepForm.Numbered:
                    var count = numbers.New(I64);
                    general.Parts.Add(new CarriedTotal(count, new Choose(I64, general.Condition, new Const(I64, "1"), Zero)));
                    general.Parts.Add(new Named(((Number)step).Position, new Plan.Convert(I32, count)));
                    break;

                case StepForm.Totaled:
                    var running = (RunningTotal)step;
                    general.Parts.Add(new CarriedTotal(running.Before, general.Condition.Equals(True) ? running.Amount : new Choose(I64, general.Condition, running.Amount, Zero)));
                    break;

                case StepForm.Climbed or StepForm.Visited:
                    var (table, row) = step switch
                    {
                        SolveDown down => (down.Table, down.Row),
                        SolveUp up => (up.Table, up.Row),
                        Follow follow => (follow.Table, follow.Row),
                        Collapse collapse => (collapse.Table, collapse.Row),
                        _ => (((Visit)step).Table, ((Visit)step).Row),
                    };
                    IReadOnlyList<Local> values = form == StepForm.Visited ? [numbers.New(Bool)] : ValuesOf(step);
                    var own = Nodes.All(step).OfType<Local>().Distinct().Select((l, i) => (l, i)).ToDictionary(l => l.l.Id, l => (Expr)new Local(l.l.Type, -1 - l.i));
                    general = new(new Scan(table, row), tables) { Parts = { new Climbed(Nodes.Replace(step, own), values.ToSeq()) }, Condition = form == StepForm.Visited ? values[0] : True };
                    break;
            }

        (general.Output, general.Rule) = (rule.Output, rule.Name);
        return general;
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

    /// <summary>An expression over the variables of the rows alone.</summary>
    Expr Inline(Expr expr)
    {
        // A name only uses those before it.
        foreach (var named in Parts.OfType<Named>().Reverse()) expr = Nodes.Replace(expr, new Dictionary<int, Expr> { [named.Variable.Id] = named.Value });
        return expr;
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
