using Canopy.Compiler.Plan;
using Canopy.Compiler.Reading;

namespace Canopy.Compiler.Checks;

/// <summary>Finds what parts of a plan use.</summary>
static class Dependencies
{
    /// <summary>Everything inside a node, and inside the row functions it calls.</summary>
    public static IEnumerable<object> WithFunctions(object root, Model model) => WithFunctions(root, model.RowFunction);

    public static IEnumerable<object> WithFunctions(object root, Func<string, RowFunction> functions)
    {
        var entered = new HashSet<string>();
        var waiting = new Queue<object>([root]);
        while (waiting.Count > 0)
            foreach (var node in Nodes.All(waiting.Dequeue()))
            {
                yield return node;
                if (CalledBy(node) is { } name && entered.Add(name)) waiting.Enqueue(functions(name));
            }
    }

    /// <summary>The tables whose rows a rule looks at, in order of name. Naming a row is not looking at it.</summary>
    public static IEnumerable<string> TablesReadBy(object part, Model model) => TablesReadBy(part, model.RowFunction, model.Table);

    public static IEnumerable<string> TablesReadBy(object part, Func<string, RowFunction> functions, Func<string, TableDeclaration> tables) =>
        WithFunctions(part, functions).SelectMany(node => node is Collapse collapse ? [collapse.Links, collapse.Table] : new[] { TableReadBy(node, tables) })
            .OfType<string>().Distinct().OrderBy(name => name, StringComparer.Ordinal);

    /// <summary>Every row function that a node calls, or that one of those calls.</summary>
    public static IEnumerable<string> FunctionsCalledBy(object part, Func<string, RowFunction> functions) =>
        WithFunctions(part, functions).Select(CalledBy).OfType<string>().Distinct();

    /// <summary>The row function that a node itself calls.</summary>
    public static string? CalledBy(object node) => node switch
    {
        Call call => call.Function,
        CallPiece call => call.Description,
        _ => null,
    };

    static string? TableReadBy(object part, Func<string, TableDeclaration> tables) => part switch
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
        Members { Set: FactOf { Fact: var fact }, Member.Type: RefType row } when ((FactTable)tables(fact)).Limit > 0 => row.Table,
        RangePiece => Model.Bytes.Name,
        _ => null,
    };
}
