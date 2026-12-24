using Canopy.Compiler.Plan;
using Canopy.Compiler.Rules;
using Part = Canopy.Compiler.Plan.Part;

namespace Canopy.Compiler.Solving;

/// <summary>One rule in the general form, while its pipeline is being solved.</summary>
/// <param name="Rows">See <see cref="Solved.Rows"/>.</param>
sealed class General(Relation rows, Func<string, TableDeclaration> tables)
{
    static readonly PrimitiveType Bool = new(Primitive.Bool);
    public static readonly Const True = new(Bool, "true");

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
    /// <param name="Steps">For each rule, by its number, the lines of its steps in the general form, the first step first.</param>
    public sealed record Finding(HashSet<int> Others, IReadOnlyList<Tiling> Tilings, HashSet<int> WithValues, ILookup<int, IReadOnlyList<Dictation>> Steps);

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
        var lines = made.Dictated.ToLookup(l => l.At.Index, l => new Dictation(l.Number, l.Does, l.Node is { } node ? flat.Parts[node.Index] : null, l.A, l.B, l.C, l.D));
        return new(
            [.. made.IsNotGeneral.Select(n => n.Rule.Index)],
            [.. made.TiledBy.Select(t => new Tiling(names.Tables[t.Owner.Index].Name, names.Names[t.Column.Index], names.Tables[t.Table.Index].Name))],
            [.. made.FindsValues.Select(f => f.Repeat.Index - 1)],
            made.Formed.OrderBy(f => f.Before).ToLookup(f => f.Rule.Index, f => Dictation.InOrder(lines[f.Step.Index])));
    }

    /// <summary>A rule in the general form, as <see cref="Equating"/> wrote each of its steps.</summary>
    public static General From(Rule rule, IEnumerable<IReadOnlyList<Dictation>> steps, Func<string, TableDeclaration> tables)
    {
        var numbers = new Numbers(rule);
        General general = null!;
        foreach (var lines in steps)
        {
            var said = new Dictionary<int, Expr>();
            Expr Of(int line) => line < 0 ? general.Condition : said[line];
            foreach (var line in lines)
            {
                if (line.Expression(Of, numbers) is { } expression)
                {
                    said.Add(line.Number, expression);
                    continue;
                }

                switch (line.Does)
                {
                    case Does.Inline:
                        said.Add(line.Number, general.Inline(Of(line.A)));
                        break;
                    case Does.Rows:
                        general = new(RowsOf((Relation)line.Node!), tables);
                        break;
                    case Does.Expand:
                        general.Rows = new Expand(general.Rows, Of(line.A), (Local)Of(line.B));
                        break;
                    case Does.Condition:
                        general.Condition = Of(line.A);
                        break;
                    case Does.Name:
                        general.Parts.Add(new Named((Local)Of(line.A), Of(line.B)));
                        break;
                    case Does.Total:
                        general.Parts.Add(new CarriedTotal((Local)Of(line.A), Of(line.B)));
                        break;
                    case Does.State or Does.StateAnew:
                        general.Parts.Add(new CarriedState((Local)Of(line.A), (Local)Of(line.B), Of(line.C), Of(line.D), ((SolveSequence)line.Node!).Step.States, line.Does == Does.StateAnew));
                        break;
                    case Does.Climb or Does.Walk:
                        var from = (Relation)line.Node!;
                        var own = Nodes.All(from).OfType<Local>().Distinct().Select((l, i) => (l, i)).ToDictionary(l => l.l.Id, l => (Expr)new Local(l.l.Type, -1 - l.i));
                        IReadOnlyList<Local> values = line.Does == Does.Walk ? [(Local)Of(line.A)] : ValuesOf(from);
                        general.Parts.Add(new Climbed(Nodes.Replace(from, own), values.ToSeq()));
                        break;
                    default: throw new NotSupportedException(line.Does.ToString());
                }
            }
        }

        (general.Output, general.Rule) = (rule.Output, rule.Name);
        return general;
    }

    /// <summary>The rows that a general form begins with, of the table that a step goes over.</summary>
    static Relation RowsOf(Relation step) => step switch
    {
        Scan scan => scan,
        SolveSequence sequence => new Scan(((RefType)sequence.Row.Type).Table, sequence.Row),
        SolveDown down => new Scan(down.Table, down.Row),
        SolveUp up => new Scan(up.Table, up.Row),
        Follow follow => new Scan(follow.Table, follow.Row),
        Collapse collapse => new Scan(collapse.Table, collapse.Row),
        Visit visit => new Scan(visit.Table, visit.Row),
        _ => throw new NotSupportedException(step.GetType().Name),
    };

    /// <summary>What a tree or a graph gives each row.</summary>
    public static IReadOnlyList<Local> ValuesOf(Relation from) => from switch
    {
        SolveDown down => [down.Before, down.After],
        SolveUp up => [up.Before, up.After],
        Follow follow => [follow.End, follow.Steps],
        Collapse collapse => [collapse.Group],
        _ => [],
    };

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
