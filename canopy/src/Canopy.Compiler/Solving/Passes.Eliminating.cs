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

        // Rules that go over the same rows have the same variables for them. The one that goes through a whole table is the same however
        // that is gone through.
        var (rowOf, outer) = (new Dictionary<string, Local>(), TermMaking.OuterVariables);
        Local RowOf(string table) => rowOf.TryGetValue(table, out var row) ? row : rowOf[table] = numbers.New(new RefType(table));
        var routes = new List<(Relation Given, Relation Rows, IReadOnlyList<Local> Variables, Local? Whole)>();
        int RouteOf(General law)
        {
            var route = routes.FindIndex(r => Solver.AreSameRows(r.Given, law.Rows));
            if (route >= 0) return route;
            var (whole, variables) = (wholeOf(law.Rows), law.RowVariables);
            List<Local> own = [.. variables.Select((v, i) =>
                whole is var (row, table) && row.Equals(v) ? RowOf(table) : i < variables.Count - 1 ? new Local(v.Type, outer++) : numbers.New(v.Type))];
            routes.Add((law.Rows, Nodes.Replace(law.Rows, variables.Zip(own).ToDictionary(v => v.First.Id, v => (Expr)v.Second)), own, whole is var (_, name) ? RowOf(name) : null));
            return routes.Count - 1;
        }

        var over = laws.Select(RouteOf).ToList();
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
        var values = makers.ToDictionary(m => m.Key, m => ValueOf(facts[m.Key], [.. m], NameOf));
        var direct = plain.Select((law, i) => Through(law, i)).ToList();

        var solving = new Passes(
            contents, [.. plain.SelectMany(ExpressionsOf), .. direct.OfType<General>().SelectMany(ExpressionsOf), .. values.Values.OfType<Expr>(), .. names.Values, .. rowOf.Values], makers.Select(m => m.Key));
        var input = solving.input;
        var routePlaces = input.Route.AddRange([.. routes.Select(r => new Route(r.Whole is { } row ? solving.Of(row) : null))]);
        foreach (var law in plain.Concat(direct.OfType<General>()))
            foreach (var part in law.Parts) solving.Define(part);
        var places = input.Law.Reserve(laws.Count);
        for (var i = 0; i < laws.Count; i++)
        {
            var (law, other) = (plain[i], direct[i]);
            var scanned = law.Rows is Scan scan && makers.Contains(scan.Table) ? scan.Table : null;
            input.Law[places[i]] = new(
                law.Output is Emit emit && makers.Contains(emit.Fact) ? solving.tables.TableOf(emit.Fact) : null, routePlaces[over[i]], scanned is null ? null : solving.tables.TableOf(scanned),
                solving.Of(law.Condition), solving.Of(law.Output),
                other is null ? null : places[makers[scanned!].Single()], scanned is not null && !IsSetFor(law, facts[scanned]), other is null ? null : solving.Of(other.Condition), other is null ? null : solving.Of(other.Output));
            if (law.Output is not Emit { Columns: var columns }) continue;
            for (var c = 0; c < columns.Count; c++) input.LawColumn.Add(new(places[i], c, solving.Of(columns[c]), other is null ? null : solving.Of(((Emit)other.Output).Columns[c])));
        }

        foreach (var ((law, column), name) in names) input.Placeholder.Add(new(solving.Of(name), places[law], column));
        foreach (var fact in makers.Select(m => m.Key))
            input.Removable.Add(new(
                solving.tables.TableOf(fact), values[fact] is { } value ? solving.Of(value) : null, values[fact] is null ? null : solving.Of(RowOf(((RefType)facts[fact].Columns[0].Type).Table)),
                needed.Contains(fact) || plain.Any(law => MustRead(law, fact))));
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

        // Whether rows that say the same twice make no difference, so that all of what a fact is made from can be gone over.
        bool IsSetFor(General law, FactTable scanned) =>
            scanned.Limit == 0 && (scanned.Combine == Combining.Union || !scanned.HasValue) && !law.Carries && law.Output is Emit emit && facts[emit.Fact].Combine != Combining.Sum;

        // A rule over a fact's rows as one over the rows of the only rule that makes the fact, or null if that is another thing.
        General? Through(General law, int number)
        {
            if (law.Rows is not Scan scan || !makers.Contains(scan.Table) || makers[scan.Table].ToList() is not [var from] || from == number || law.Parts.Any(p => p is Climbed)) return null;
            if (facts[scan.Table].Combine == Combining.Union && !IsSetFor(law, facts[scan.Table])) return null;

            // The row itself must not be used, because there will be none.
            if (UsesRow(law, scan.Row)) return null;
            var copy = law.Renamed(numbers, law.RowVariables);
            var fact = facts[scan.Table];
            Expr In(Expr expr) => Nodes.Rewrite(expr, node => node is ColumnOf column && column.Row.Equals(scan.Row) ? NameOf(from, fact.Columns.ToList().FindIndex(c => c.Name == column.Name)) : node);
            var condition = NameOf(from, Weighing.OfCondition);

            // A row that gives no fact leaves everything that is carried as it was.
            copy.Parts = [.. copy.Parts.Select(part => part switch
            {
                Named named => named with { Value = In(named.Value) },
                CarriedState state => state with { Start = In(state.Start), Next = new Choose(state.Next.Type, condition, In(state.Next), state.Before) },
                CarriedTotal total => (Plan.Part)(total with { Amount = new Choose(I64, condition, In(total.Amount), new Const(I64, "0")) }),
                _ => part,
            })];
            copy.Condition = General.And(condition, In(copy.Condition));
            copy.Output = Nodes.Rewrite(copy.Output, node => node is Expr expr and ColumnOf ? In(expr) : node);
            return copy;
        }

        bool UsesRow(General law, Local row) =>
            law.Parts.Concat<object>([law.Condition, law.Output]).SelectMany(Nodes.All).Any(n => n is not ColumnOf && Nodes.Children(n).Any(c => c.Equals(row))) || law.Condition.Equals(row);

        // Whether a rule needs a fact in a way that nothing else can take the place of: its rows themselves, or what goes over them.
        bool MustRead(General law, string fact)
        {
            var isOver = law.Rows is Scan scan && scan.Table == fact;
            if (!isOver && Nodes.All(law.Rows).Any(n => (n is Scan s && s.Table == fact) || (n is FactOf f && f.Fact == fact) || (n is ColumnOf c && c.Table == fact))) return true;
            if (isOver && UsesRow(law, ((Scan)law.Rows).Row)) return true;
            var nodes = law.Parts.Concat<object>([law.Condition, law.Output]).SelectMany(Nodes.All).ToList();
            if (nodes.OfType<Expr>().Any(e => !(isOver && e.Equals(((Scan)law.Rows).Row)) && (e.Type is OptionalType optional ? optional.Of : e.Type) is RefType row && row.Table == fact)) return true;
            return law.Parts.OfType<Climbed>().Any(c => Nodes.All(c).Any(n => n is FactOf f && f.Fact == fact)) || nodes.OfType<NestingOf>().Any(n => n.Fact == fact);
        }
    }

    /// <summary>What reading a fact of a row gives, by the condition and the value of each rule that makes it. Null if that cannot be said.</summary>
    static Expr? ValueOf(FactTable fact, IReadOnlyList<int> makers, Func<int, int, Local> nameOf)
    {
        if (!fact.AtMostOnePerRow || (makers.Count > 1 && fact.Combine switch
        {
            Combining.Only => true,
            Combining.Min or Combining.Max => fact.Columns[fact.Keys].Type is not PrimitiveType,
            _ => false,
        })) return null;
        var values = makers.Select(m => (Exists: (Expr)nameOf(m, Weighing.OfCondition), Value: fact.HasValue ? nameOf(m, fact.Keys) : (Expr)General.True)).ToList();
        var type = fact.HasValue ? fact.Columns[fact.Keys].Type : Bool;
        var optional = new OptionalType(type);
        Expr Both(BinaryKind kind, Expr a, Expr b) => new Binary(a.Type, kind, a, b);
        return fact.Combine switch
        {
            Combining.Any => values.Select(v => General.And(v.Exists, v.Value)).Aggregate((a, b) => Both(BinaryKind.Or, a, b)),
            Combining.All => values.Select(v => Both(BinaryKind.Or, new Unary(Bool, UnaryKind.Not, v.Exists), v.Value)).Aggregate((a, b) => Both(BinaryKind.And, a, b)),
            Combining.Sum => new Plan.Convert(type, values.Select(v => (Expr)new Choose(I64, v.Exists, v.Value.Type.Equals(I64) ? v.Value : new Plan.Convert(I64, v.Value), new Const(I64, "0")))
                .Aggregate((a, b) => Both(BinaryKind.Add, a, b))),
            _ => values.Select(v => (Expr)new Choose(optional, v.Exists, new Some(optional, v.Value), new None(optional))).Aggregate((a, b) => new Choose(
                optional, new HasValue(Bool, a),
                new Choose(optional, new HasValue(Bool, b), new Some(optional, Both(fact.Combine == Combining.Min ? BinaryKind.Min : BinaryKind.Max, new ValueOf(type, a), new ValueOf(type, b))), a), b)),
        };
    }
}
