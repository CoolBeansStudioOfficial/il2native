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
    sealed record Handing(string Links, Local Link, Expr From, Expr To, IReadOnlyList<Expr> Conditions);

    /// <summary>The parts of a rule that hands a fact on. That it does nothing else, rules have said.</summary>
    static Handing HandingOf(Rule rule, string fact)
    {
        var steps = new Stack<Relation>();
        var rows = rule.Rows;
        for (; rows is Filter or Let or Present; rows = rows switch { Filter filter => filter.Input, Let let => let.Input, _ => ((Present)rows).Input }) steps.Push(rows);
        var scan = (Scan)rows;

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
        var known = conditions.First(c => c is FactOf of && of.Fact == fact || c is HasValue { Optional: FactOf valued } && valued.Fact == fact);
        var read = known as FactOf ?? (FactOf)((HasValue)known).Optional;
        return new(scan.Table, scan.Row, read.Row, emit[0], [.. conditions.Where(c => !c.Equals(known)).Distinct()]);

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
