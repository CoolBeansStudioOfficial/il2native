using Canopy.Compiler.Plan;
using Canopy.Compiler.Reading;

namespace Canopy.Compiler.Checks;

/// <summary>
/// Decides whether two rows of a relation could be equal in an order. They cannot when the keys of the order determine
/// every row that went into them.
/// </summary>
static class Ties
{
    public static bool CanOccur(Relation relation, Seq<SortKey> order, Model model)
    {
        var known = new HashSet<Expr>(order.Select(key => key.Value));
        var parts = Visible(relation).ToList();
        for (var before = -1; before != known.Count;)
        {
            before = known.Count;
            foreach (var part in parts) Learn(part);
        }

        return !parts.SelectMany(Identity).All(known.Contains);

        void Learn(Relation part)
        {
            switch (part)
            {
                case Scan scan when model.Table(scan.Table) is FactTable fact
                    && fact.Columns.Take(fact.Combine == Combining.Union ? fact.Columns.Count : fact.Keys)
                        .All(c => IsKnown(new ColumnOf(c.Type, scan.Row, fact.Name, c.Name))):
                    known.Add(scan.Row);
                    break;
                case Let let when IsKnown(let.Value): known.Add(let.Variable); break;
                case Let let when known.Contains(let.Variable): known.Add(let.Value); break;
                case Present present when IsKnown(present.Optional): known.Add(present.Value); break;
                case Present present when known.Contains(present.Value): known.Add(present.Optional); break;
                case Join join when join.LeftKeys.All(IsKnown): known.UnionWith(join.RightKeys); break;
                case Join join when join.RightKeys.All(IsKnown): known.UnionWith(join.LeftKeys); break;
                case Number number when known.Contains(number.Position): known.UnionWith(Visible(number.Input).SelectMany(Identity)); break;
            }
        }

        bool IsKnown(Expr expr) =>
            expr is Const || known.Contains(expr)
            || (expr is not Local && Nodes.Children(expr).OfType<Expr>().ToList() is { Count: > 0 } inside && inside.All(IsKnown))
            || HasKnownFields(expr);

        // All the fields of a struct determine it.
        bool HasKnownFields(Expr expr) =>
            expr.Type is NamedType type && model.Declaration(type) is StructDeclaration structure
            && structure.Fields.Select(f => new FieldOf(f.Type, expr, f.Name)).All(f => known.Contains(f) || HasKnownFields(f));
    }

    /// <summary>The variables that together tell the rows of a relation apart.</summary>
    static IEnumerable<Expr> Identity(Relation part) => part switch
    {
        Scan scan => [scan.Row],
        Expand expand => [expand.Row],
        Members members => [members.Member],
        Group group => group.Keys,
        SolveSequence tree => [tree.Row],
        SolveDown tree => [tree.Row],
        SolveUp tree => [tree.Row],
        Follow chain => [chain.Row],
        Collapse groups => [groups.Row],
        Visit chain => [chain.Row],
        _ => [],
    };

    /// <summary>A relation and its inputs, except those whose rows a group has gathered.</summary>
    static IEnumerable<Relation> Visible(Relation relation) =>
        relation is Group ? [relation] : Nodes.Children(relation).OfType<Relation>().SelectMany(Visible).Append(relation);
}
