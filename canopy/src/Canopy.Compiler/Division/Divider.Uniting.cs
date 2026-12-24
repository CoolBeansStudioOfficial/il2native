using Canopy.Compiler.Plan;
using CommandKind = Canopy.Compiler.Rules.CommandKind;

namespace Canopy.Compiler.Division;

/// <summary>
/// Facts that spread along links which rules go along both ways, without a change. Then every row gets the best value that any row
/// has, or that something is so of one, which it is linked to in any number of steps. So nothing has to spread: rows that are linked are put in one group, each group gets
/// the best of its values, and each row that of its group. That takes about one look at each link, however long the ways are.
/// </summary>
sealed partial class Divider
{
    /// <summary>A rule that hands a value on along the rows of a table.</summary>
    sealed record Handing(string Links, Local Link, Expr From, Expr To, IReadOnlyList<Expr> Conditions)
    {
        /// <summary>Whether another one hands values back along the same links.</summary>
        public bool IsBackOf(Handing other)
        {
            if (Links != other.Links) return false;
            Expr In(Expr expr) => Nodes.Replace(expr, new Dictionary<int, Expr> { [Link.Id] = other.Link });
            return In(From).Equals(other.To) && In(To).Equals(other.From) && Conditions.Select(In).ToHashSet().SetEquals(other.Conditions);
        }
    }

    /// <summary>How a repeat hands its one fact on, if it does so both ways along the same links and nothing else. Otherwise null.</summary>
    static Handing? LinkedBothWays(Repeat repeat, Dictionary<string, Growing> growing, bool isSolved, Layouts layouts) =>
        isSolved && growing.Count == 1 && growing.Values.Single() is { Fact: var fact } known && (known.IsFlag || HasWord(fact, layouts))
        && repeat.Rules.Where(r => Reads(r, growing)).Select(r => HandingOf(r, fact.Name)).ToList() is [{ } there, { } back] && back.IsBackOf(there) ? there : null;

    /// <summary>Divides such a repeat into groups.</summary>
    void Unite(Repeat repeat, Dictionary<string, Growing> growing, Handing there)
    {
        var known = growing.Values.Single();
        var fact = known.Fact;
        var starts = repeat.Rules.Where(r => !Reads(r, growing)).ToList();
        var (links, rows, group) = (Table(there.Links, there.Link), KeyRows(fact), Column());
        Command(CommandKind.Collapse, Links(links, End(there.From)), Links(links, End(there.To)), links.Rows, rows, group, true);
        var key = fact.Columns[0].Type;
        var grouping = new FactTable($"{fact.Name}, group", Seq.Of(new Column("Row", key), new Column("Group", key)), 1, Combining.Only, 0, 0);
        layouts.Tables.Add(grouping.Name, new(grouping, never, [[], []]) { Direct = new(Direct.Always, [group], IsWord: false) });
        var (isThere, places) = Places(rows, [(fact.Combine, known.IsFlag ? null : fact.Columns[1].Type)]);
        foreach (var (made, columns) in produced[fact.Name])
        {
            var sources = SourcesOf(fact, columns);
            Command(CommandKind.Update, AddUpdate(new(made, NoVariables), ChangedBy(isThere, places), w => Reduce(w, isThere, places, w.ColumnAt(group, w.Read(sources[0]).Only), [.. sources.Skip(1).Select(w.Read)]), isShared: true));
        }

        foreach (var start in starts)
        {
            var emit = (Emit)start.Output;
            ToPlaces(start.Rows, isThere, places, new ValueOf(key, new FactOf(new OptionalType(key), emit.Columns[0], grouping.Name)), [.. emit.Columns.Skip(1)]);
        }

        layouts.Tables.Remove(grouping.Name);
        var flags = Column();
        Apply(new(rows, NoVariables), [flags], w => w.Store(flags, w.ColumnAt(isThere, w.Column(group))));
        var (count, index) = Keep(flags, rows);
        IReadOnlyList<int> values = known.IsFlag ? [] : ColumnsFor(fact)[1];
        if (!known.IsFlag) Apply(new(count, NoVariables), values, w => w.Store(values, Read(w, places[0], w.ColumnAt(group, w.Column(index)))));
        produced[fact.Name] = [(count, [index, .. values])];
        finished.Add(fact.Name);
        foreach (var rule in repeat.Rules) rules.Add((rule.Name, -1, RowNumber, One));

        // A link that does not count has no ends.
        Expr End(Expr end)
        {
            var type = new OptionalType(end.Type);
            return there.Conditions.Aggregate((Expr)new Some(type, end), (all, condition) => new Choose(type, condition, all, new None(type)));
        }
    }

    /// <summary>What a rule does if it only hands a fact on to other rows, or null.</summary>
    static Handing? HandingOf(Rule rule, string fact)
    {
        var steps = new Stack<Relation>();
        var rows = rule.Rows;
        for (; rows is Filter or Let or Present; rows = rows switch { Filter filter => filter.Input, Let let => let.Input, _ => ((Present)rows).Input }) steps.Push(rows);
        if (rows is not Scan scan) return null;

        // Every name is replaced by what it stands for.
        var (names, conditions) = (new Dictionary<int, Expr>(), new List<Expr>());
        foreach (var step in steps)
            switch (step)
            {
                case Filter filter: Require(In(filter.Condition)); break;
                case Let let: names[let.Variable.Id] = In(let.Value); break;
                case Present present:
                    Require(new HasValue(new PrimitiveType(Primitive.Bool), In(present.Optional)));
                    names[present.Value.Id] = new ValueOf(present.Value.Type, In(present.Optional));
                    break;
            }

        var emit = ((Emit)rule.Output).Columns.Select(In).ToList();
        if (conditions.Where(c => c is FactOf of && of.Fact == fact || c is HasValue { Optional: FactOf valued } && valued.Fact == fact).Distinct().ToList() is not [var known]) return null;
        var read = known as FactOf ?? (FactOf)((HasValue)known).Optional;
        if (known is HasValue && (emit[1] is not ValueOf { Optional: FactOf handed } || !handed.Equals(read))) return null;
        var others = conditions.Where(c => !c.Equals(known)).Distinct().ToList();
        var all = others.Append(read.Row).Append(emit[0]).SelectMany(Nodes.All).ToList();
        return all.Any(n => n is FactOf of && of.Fact == fact) || all.OfType<Local>().Any(l => !l.Equals(scan.Row)) ? null : new(scan.Table, scan.Row, read.Row, emit[0], others);

        Expr In(Expr expr) => Nodes.Replace(expr, names);

        void Require(Expr condition)
        {
            if (condition is not Binary { Kind: BinaryKind.And, Type: PrimitiveType { Kind: Primitive.Bool } } both)
            {
                conditions.Add(condition);
                return;
            }

            Require(both.Left);
            Require(both.Right);
        }
    }
}
