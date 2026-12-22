using Canopy.Compiler.Plan;

namespace Canopy.Compiler.Reading;

/// <summary>
/// What a C# expression stands for while a rule is read. Anonymous types, tuples and new rows exist only here: a plan
/// has just their parts.
/// </summary>
abstract record Value;

sealed record Single(Expr Expr) : Value;

/// <summary>Several named values.</summary>
/// <param name="Row">The table, if the parts are the columns of a new row.</param>
sealed record Parts(IReadOnlyList<(string Name, Value Value)> Items, string? Row = null) : Value
{
    public Value? this[string name] => Items.FirstOrDefault(i => i.Name == name).Value;
}

/// <summary>The rows sharing a key. Totals asked of it are added to the plan's group.</summary>
sealed record Grouped(Value Key, Value Element, Seq<Total> Totals) : Value;

/// <summary>A description of bytes.</summary>
sealed record Written(Seq<Piece> Pieces) : Value;

/// <summary>A table given to a rule.</summary>
sealed record WholeTable(string Name) : Value;

/// <summary>The rows of a query as far as it has been read.</summary>
/// <param name="Row">What the query's range variables stand for.</param>
sealed record Rows(Relation Relation, Value Row, Seq<SortKey>? Order = null);
