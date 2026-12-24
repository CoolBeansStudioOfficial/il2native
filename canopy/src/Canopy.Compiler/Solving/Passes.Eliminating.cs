using Canopy.Compiler.Plan;
using Canopy.Compiler.Rules;

namespace Canopy.Compiler.Solving;

sealed partial class Passes
{
    static readonly PrimitiveType Bool = new(Primitive.Bool), I64 = new(Primitive.I64);

    /// <summary>What became of a pipeline's rules.</summary>
    /// <param name="Rules">Each rule in the end, or null if no one needs its fact any more.</param>
    /// <param name="Often">The facts that rules compute although that looks at several columns or facts.</param>
    public sealed record Elimination(IReadOnlyList<General?> Rules, HashSet<(string Rule, string Fact)> Often);

    /// <summary>
    /// Puts what facts are made from in the place of facts, wherever that is certainly the same and no more to do. Rules over a fact's rows
    /// go over what the fact is made from.
    /// </summary>
    /// <param name="laws">The rules in the general form. A rule comes after those that make what it reads.</param>
    /// <param name="wholeOf">The variable that goes through each row of a table once and in order, and the table, if there is one.</param>
    /// <param name="madeOtherwise">The facts that other rules make.</param>
    /// <param name="needed">The facts that must be there for something else than these rules.</param>
    /// <param name="kept">Facts that a rule is to read although it could compute them.</param>
    public static Elimination Eliminate(
        IReadOnlyList<General> laws, Library contents, Func<Relation, (Local Row, string Table)?> wholeOf, HashSet<string> madeOtherwise, HashSet<string> needed, HashSet<(string Rule, string Fact)> kept)
    {
        if (laws.Count == 0) return new([], []);
        var facts = contents.Tables.OfType<FactTable>().ToDictionary(f => f.Name);
        var numbers = new Numbers();
        var firstPart = new int[laws.Count];
        for (var i = 1; i < laws.Count; i++) firstPart[i] = firstPart[i - 1] + laws[i - 1].Parts.Count + 1;

        var relations = new Solver.RelationNumbers();
        var wholes = laws.Select(law => wholeOf(law.Rows)).ToList();
        var found = Reach(laws, contents, facts, madeOtherwise, wholes, relations);

        // Rules that go over the same rows have the same variables for them. The one that goes through a whole table is the same however
        // that is gone through.
        var rowOf = new Dictionary<string, Local>();
        Local RowOf(string table) => rowOf.TryGetValue(table, out var row) ? row : rowOf[table] = numbers.New(new RefType(table));
        var routes = new List<(Relation Rows, IReadOnlyList<Local> Variables, Local? Whole)>();
        var routeOf = new Dictionary<int, int>();
        var kinds = found.RowKindAt.ToDictionary(r => (r.Rule.Index, r.Number), r => r.Kind);
        var places0 = found.OuterPlace.ToDictionary(r => (r.Rule.Index, r.Number), r => r.Place);
        foreach (var first in found.FirstOver.Select(f => f.Rule.Index).Order())
        {
            var (law, whole, variables) = (laws[first], wholes[first], laws[first].RowVariables);
            List<Local> own = [.. variables.Select((v, i) => kinds[(first, i)] switch
            {
                RowKind.Table => RowOf(whole!.Value.Table),
                RowKind.Outer => new Local(v.Type, TermMaking.OuterVariables + places0[(first, i)]),
                _ => numbers.New(v.Type),
            })];
            routeOf.Add(relations[law.Rows], routes.Count);
            routes.Add((Nodes.Replace(law.Rows, variables.Zip(own).ToDictionary(v => v.First.Id, v => (Expr)v.Second)), own, whole is var (_, name) ? RowOf(name) : null));
        }

        var over = laws.Select(law => routeOf[relations[law.Rows]]).ToList();
        var plain = laws.Select((law, i) =>
        {
            var own = law.Renamed(numbers, routes[over[i]].Variables);
            own.Rows = routes[over[i]].Rows;
            return own;
        }).ToList();
        var makers = laws.Select((law, i) => (Law: i, (law.Output as Emit)?.Fact)).Where(l => l.Fact is not null && !madeOtherwise.Contains(l.Fact)).ToLookup(l => l.Fact!, l => l.Law);

        // Each condition and column of a rule by a name of its own, so that others can say what they do with it.
        var names = new Dictionary<(int Law, int Column), Local>();
        Local NameOf(int law, int column) => names.TryGetValue((law, column), out var name) ? name
            : names[(law, column)] = numbers.New(column < 0 ? Bool : ((Emit)plain[law].Output).Columns[column].Type);
        var placed = found.HasPlace.ToLookup(p => p.Rule.Index, p => p.Column);
        foreach (var fact in makers)
            foreach (var maker in fact)
                foreach (var column in placed[maker].Order()) NameOf(maker, column);

        var lines = found.Reworded.ToLookup(l => l.Part.Index, l => l);
        var reaches = found.ReachesTo.ToDictionary(r => r.Rule.Index, r => r.Maker.Index);
        var direct = plain.Select((law, i) => reaches.TryGetValue(i, out var from) ? Reworded(law, i, from) : null).ToList();

        var solving = new Passes(
            contents, [.. plain.SelectMany(ExpressionsOf), .. direct.OfType<General>().SelectMany(ExpressionsOf), .. makers.Select(m => new None(new OptionalType(TypeOfValue(facts[m.Key])))), .. names.Values, .. rowOf.Values], makers.Select(m => m.Key));
        var input = solving.input;
        var routePlaces = input.Route.AddRange([.. routes.Select(r => new Route(r.Whole is { } row ? solving.Of(row) : null))]);
        foreach (var law in plain.Concat(direct.OfType<General>()))
            foreach (var part in law.Parts) solving.Define(part);
        var places = input.Law.Reserve(laws.Count);
        for (var i = 0; i < laws.Count; i++)
        {
            var (law, other) = (plain[i], direct[i]);
            var (scanned, row) = law.Rows is Scan scan && makers.Contains(scan.Table) ? (scan.Table, scan.Row) : ((string?)null, null);
            input.Law[places[i]] = new(
                law.Output is Emit emit && makers.Contains(emit.Fact) ? solving.tables.TableOf(emit.Fact) : null, routePlaces[over[i]], scanned is null ? null : solving.tables.TableOf(scanned),
                row is null ? null : solving.Of(row), solving.Of(law.Condition), solving.Of(law.Output), other is null ? null : places[makers[scanned!].First()], other is null ? null : solving.Of(other.Condition), other is null ? null : solving.Of(other.Output));
            if (law.Output is not Emit { Columns: var columns }) continue;
            for (var c = 0; c < columns.Count; c++) input.LawColumn.Add(new(places[i], c, solving.Of(columns[c]), other is null ? null : solving.Of(((Emit)other.Output).Columns[c])));
        }

        foreach (var ((law, column), name) in names) input.Placeholder.Add(new(solving.Of(name), places[law], column));
        var steps = input.ValueStep.AddRange([.. Enumerable.Range(0, Weighing.ValueSteps).Select(i => new ValueStep(i))]);
        foreach (var fact in makers.Select(m => facts[m.Key]))
            input.Removable.Add(new(
                solving.tables.TableOf(fact.Name), fact.AtMostOnePerRow ? solving.Of(RowOf(((RefType)fact.Columns[0].Type).Table)) : null, needed.Contains(fact.Name),
                solving.TypeOf(Bool), solving.TypeOf(TypeOfValue(fact)), solving.TypeOf(new OptionalType(TypeOfValue(fact))), solving.TypeOf(I64), solving.tables.NameOf("0"), steps));
        foreach (var (rule, fact) in kept)
            for (var i = 0; i < laws.Count; i++)
                if (laws[i].Rule == rule && makers.Contains(fact)) input.Keeping.Add(new(places[i], solving.tables.TableOf(fact)));
        for (var i = 0; i < laws.Count; i++) input.Making.Add(new(input.Merged.Add(new(i)), places[i], null, null));

        var made = solving.Run();
        var gone = made.IsDissolved.Where(d => d.Is).Select(d => solving.tables.Tables[d.Fact.Index].Name).ToHashSet();
        var along = made.Along.ToDictionary(a => a.Law.Index, a => a.Route.Index);
        return new(
            [.. laws.Select((law, i) =>
            {
                if (law.Output is Emit { Fact: var fact } && gone.Contains(fact)) return null;
                var (parts, results) = solving.Written(i, [i], made, numbers);
                return law.With(routes[along[i]].Rows, parts, results[0].Condition, results[0].Output);
            })],
            [.. made.ComputesOften.Select(c => (laws[c.Reader.Index].Rule, solving.tables.Tables[c.Fact.Index].Name))]);

        // A rule over a fact's rows as one over the rows of the first rule that makes the fact: what each line of its parts says.
        General Reworded(General law, int number, int from)
        {
            var scan = (Scan)law.Rows;
            var copy = law.Renamed(numbers, law.RowVariables);
            var fact = facts[scan.Table];
            Expr In(Expr expr) => Nodes.Rewrite(expr, node => node is ColumnOf column && column.Row.Equals(scan.Row) ? NameOf(from, fact.Columns.ToList().FindIndex(c => c.Name == column.Name)) : node);
            var condition = NameOf(from, Weighing.OfCondition);
            var (parts, given) = (new List<Plan.Part>(), copy.Parts);
            var first = firstPart[number];
            for (var place = 0; place <= given.Count; place++)
            {
                var said = new Dictionary<int, Expr>();
                Expr Of(int line) => said[line];
                foreach (var line in lines[first + place].OrderBy(l => l.Number))
                {
                    var sentence = new Dictation(line.Number, line.Does, null, line.A, line.B, line.C, line.D);
                    if (sentence.Expression(Of, numbers) is { } expression)
                    {
                        said.Add(line.Number, expression);
                        continue;
                    }

                    switch (line.Does)
                    {
                        case Does.Property:
                            said.Add(line.Number, PropertyOf(given[place], line.A));
                            break;
                        case Does.Over:
                            said.Add(line.Number, In(Of(line.A)));
                            break;
                        case Does.Made:
                            said.Add(line.Number, condition);
                            break;
                        case Does.Test:
                            said.Add(line.Number, copy.Condition);
                            break;
                        case Does.Name:
                            parts.Add(new Named((Local)Of(line.A), Of(line.B)));
                            break;
                        case Does.Total:
                            parts.Add(new CarriedTotal((Local)Of(line.A), Of(line.B)));
                            break;
                        case Does.State or Does.StateAnew:
                            var state = (CarriedState)given[place];
                            parts.Add(new CarriedState((Local)Of(line.A), (Local)Of(line.B), Of(line.C), Of(line.D), state.States, line.Does == Does.StateAnew));
                            break;
                        case Does.Keep:
                            parts.Add(given[place]);
                            break;
                        case Does.Condition:
                            copy.Condition = Of(line.A);
                            break;
                        case Does.Results:
                            copy.Output = Nodes.Rewrite(copy.Output, node => node is Expr expr and ColumnOf ? In(expr) : node);
                            break;
                        default: throw new NotSupportedException(line.Does.ToString());
                    }
                }
            }

            copy.Parts = parts;
            return copy;
        }
    }

    /// <summary>What a part has, by its number: its variables first, then what it says.</summary>
    static Expr PropertyOf(Plan.Part part, int number) => part switch
    {
        Named named => number == 0 ? named.Variable : named.Value,
        CarriedTotal total => number == 0 ? total.Before : total.Amount,
        CarriedState state => number switch { 0 => state.Before, 1 => state.After, 2 => state.Start, _ => state.Next },
        _ => throw new NotSupportedException(part.GetType().Name),
    };

    /// <summary>Fills the tables that say which rules there are, and has them said what to do. See <see cref="Rewording"/>.</summary>
    static LawRewording.Output Reach(
        IReadOnlyList<General> laws, Library contents, Dictionary<string, FactTable> facts, HashSet<string> madeOtherwise, List<(Local Row, string Table)?> wholes,
        Solver.RelationNumbers relations)
    {
        var (tables, types) = (contents.Tables.ToDictionary(t => t.Name), contents.Types.ToDictionary(t => t.Name));
        var input = new LawRewording.Input();
        var names = new FlatTables(input.Bytes, input.Name, input.Typed, input.Field, input.Declared, name => tables[name], name => types.GetValueOrDefault(name));
        foreach (var fact in facts.Keys) names.LearnTable(fact);
        names.Fill();
        var shapes = 0;
        for (var i = 0; i < laws.Count; i++)
        {
            var law = laws[i];
            var (emitted, scanned) = ((law.Output as Emit)?.Fact, (law.Rows as Scan)?.Table);
            var whole = wholes[i] is var (row, _) ? law.RowVariables.ToList().IndexOf(row) : -1;
            var reached = input.Reached.Add(new(
                emitted is not null && facts.ContainsKey(emitted) ? names.TableOf(emitted) : null, emitted is not null && madeOtherwise.Contains(emitted),
                scanned is not null && facts.ContainsKey(scanned) ? names.TableOf(scanned) : null, relations[law.Rows], law.RowVariables.Count, whole,
                law.Condition.Equals(General.True)));
            foreach (var part in law.Parts)
                input.ReachedPart.Add(new(reached, shapes++, part switch
                {
                    Named => PartShape.Named,
                    CarriedTotal => PartShape.Total,
                    CarriedState state => state.Restarts ? PartShape.StateAnew : PartShape.State,
                    _ => PartShape.Tree,
                }));
            input.ReachedPart.Add(new(reached, shapes++, law.Condition.Equals(General.True) ? PartShape.PlainEnd : PartShape.End));
        }

        for (var i = 0; i < laws.Max(l => l.RowVariables.Count); i++) input.PlaceInRows.Add(new(i));
        var result = OwnRules.Finish(options => LawRewording.Run(input, Device.SingleCore, options));
        return result.Output ?? throw new InvalidOperationException($"Canopy's own rules did not finish: {result.Status} {result.Problem}");
    }

    static PlanType TypeOfValue(FactTable fact) => fact.HasValue ? fact.Columns[fact.Keys].Type : Bool;
}
