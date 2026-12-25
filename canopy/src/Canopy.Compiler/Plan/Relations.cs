namespace Canopy.Compiler.Plan;

/// <summary>The five forms every step of a plan takes.</summary>
public enum Form { Lookup, Join, Tree, Rounds, Placement }

/// <summary>Rows, each of which gives values to variables. The order of rows never means anything.</summary>
public abstract record Relation
{
    public abstract Form Form { get; }
}

/// <summary>One row without variables.</summary>
public sealed record Unit : Relation
{
    public override Form Form => Form.Lookup;
}

/// <summary>Every row of a table.</summary>
public sealed record Scan(string Table, Local Row) : Relation
{
    public override Form Form => Form.Lookup;
}

/// <summary>Each row of the input with each row of a range.</summary>
public sealed record Expand(Relation Input, Expr Range, Local Row) : Relation
{
    public override Form Form => Form.Placement;
}

/// <summary>Each row of the input with each member of a set. An unknown set of references has every row.</summary>
public sealed record Members(Relation Input, Expr Set, Local Member) : Relation
{
    public override Form Form => Form.Placement;
}

/// <summary>The rows of the input for which an optional has a value.</summary>
public sealed record Present(Relation Input, Expr Optional, Local Value) : Relation
{
    public override Form Form => Form.Lookup;
}

public sealed record Filter(Relation Input, Expr Condition) : Relation
{
    public override Form Form => Form.Lookup;
}

public sealed record Let(Relation Input, Local Variable, Expr Value) : Relation
{
    public override Form Form => Form.Lookup;
}

/// <summary>Every pair of rows whose keys are equal.</summary>
/// <param name="Meets">
/// Whether it meets the rows of the join that its left side is, or of the one that that one meets: its last keys are equal for all of them, so
/// rows are only gone over that each of them has, and no more than the fewest (Veldhuizen 2014). It gives what any join gives.
/// </param>
public sealed record Join(Relation Left, Relation Right, Seq<Expr> LeftKeys, Seq<Expr> RightKeys, bool Meets = false) : Relation
{
    public override Form Form => Form.Join;
}

/// <summary>The rows of the input for which another relation has at least one row with equal keys.</summary>
public sealed record Exists(Relation Input, Relation Other, Seq<Expr> Keys, Seq<Expr> OtherKeys) : Relation
{
    public override Form Form => Form.Join;
}

/// <summary>
/// The rows of the input that would meet no more rows of one relation than of another, or with <paramref name="IsFirst"/>
/// false all the others. A back end may count roughly, but the same way for both.
/// </summary>
public sealed record Fewer(
    Relation Input, Relation One, Seq<Expr> OneKeys, Seq<Expr> KeysOfOne, Relation Two, Seq<Expr> TwoKeys, Seq<Expr> KeysOfTwo, bool IsFirst) : Relation
{
    public override Form Form => Form.Join;
}

/// <summary>One row for each distinct key.</summary>
public sealed record Group(Relation Input, Seq<Local> Keys, Seq<Expr> KeyValues, Seq<Total> Totals) : Relation
{
    public override Form Form => Form.Join;
}

/// <summary>One value computed from the rows of a group.</summary>
public sealed record Total(Local Result, Combining Combine, Expr Value);

public sealed record SortKey(Expr Value, bool Descending);

/// <summary>Gives each row its position in a complete order.</summary>
public sealed record Number(Relation Input, Seq<SortKey> Order, Local Position) : Relation
{
    public override Form Form => Form.Placement;
}

/// <summary>Gives each row the total of the rows before it in a complete order.</summary>
public sealed record RunningTotal(Relation Input, Seq<SortKey> Order, Expr Amount, Local Before) : Relation
{
    public override Form Form => Form.Placement;
}

/// <summary>What one step of a tree does to one state.</summary>
/// <param name="States">How many values the state has. It multiplies the work.</param>
public sealed record Transition(Local Row, Local State, Expr Result, int States);

/// <summary>
/// Carries a state along the rows of a range, for each row of the input. A missing range is the whole table.
/// </summary>
public sealed record SolveSequence(
    Relation Input, Expr? Range, Expr Start, Transition Step, Local Row, Local Before, Local After) : Relation
{
    public override Form Form => Form.Tree;
}

/// <summary>Gives every row of a table a state from its parent's, or from the start if it has none.</summary>
public sealed record SolveDown(
    string Table, Local ParentRow, Expr Parent, Expr Start, Transition Step, Local Row, Local Before, Local After)
    : Relation
{
    public override Form Form => Form.Tree;
}

/// <summary>
/// Gives every row of a table a state from its children's, which are combined in row order beginning with the start.
/// </summary>
public sealed record SolveUp(
    string Table, Local ParentRow, Expr Parent, Expr Start, Local SoFar, Local Child, Expr Combined, Transition Step,
    Local Row, Local Before, Local After) : Relation
{
    public override Form Form => Form.Tree;
}

/// <summary>For every row of a table, the end of the chain of references that begins there.</summary>
public sealed record Follow(string Table, Local From, Expr Next, Local Row, Local End, Local Steps) : Relation
{
    public override Form Form => Form.Tree;
}

/// <summary>
/// For every row of the table that links refer to, the first row of its group. Rows that lead to each other along links
/// are in one group. A link with a missing end does not count.
/// </summary>
/// <param name="Links">The table of links.</param>
/// <param name="Table">The table they refer to.</param>
public sealed record Collapse(string Links, string Table, Local Link, Expr From, Expr To, Local Row, Local Group) : Relation
{
    public override Form Form => Form.Rounds;
}

/// <summary>Every row on the chains of references that begin at the starting rows, once each.</summary>
public sealed record Visit(string Table, Local From, Expr Starts, Expr Next, Local Row) : Relation
{
    public override Form Form => Form.Tree;
}
