using Canopy.Compiler.Plan;
using Canopy.Compiler.Reading;

namespace Canopy.Compiler.Checks;

/// <summary>Finds what parts of a plan use.</summary>
static class Dependencies
{
    /// <summary>Everything inside a node, and inside the row functions it calls.</summary>
    public static IEnumerable<object> WithFunctions(object root, Model model)
    {
        var entered = new HashSet<string>();
        var waiting = new Queue<object>([root]);
        while (waiting.Count > 0)
            foreach (var node in Nodes.All(waiting.Dequeue()))
            {
                yield return node;
                if (node is Call call && entered.Add(call.Function)) waiting.Enqueue(model.Function(call.Function));
            }
    }

    /// <summary>The tables whose rows a rule looks at, in order of name. Naming a row is not looking at it.</summary>
    public static IEnumerable<string> TablesReadBy(object part, Model model) =>
        WithFunctions(part, model).SelectMany(node => node is Collapse collapse ? [collapse.Links, collapse.Table] : new[] { TableReadBy(node, model) })
            .OfType<string>().Distinct().OrderBy(name => name, StringComparer.Ordinal);

    static string? TableReadBy(object part, Model model) => part switch
    {
        Scan scan => scan.Table,
        ColumnOf column => column.Table,
        FactOf fact => fact.Fact,
        NestingOf nesting => nesting.Fact,
        SolveDown tree => tree.Table,
        SolveUp tree => tree.Table,
        Follow chain => chain.Table,
        Visit chain => chain.Table,
        SolveSequence { Range: null, Row.Type: RefType row } => row.Table,
        Members { Set: FactOf { Fact: var fact }, Member.Type: RefType row } when ((FactTable)model.Table(fact)).Limit > 0 => row.Table,
        RangePiece => Model.Bytes.Name,
        _ => null,
    };
}
