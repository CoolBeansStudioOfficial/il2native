namespace Canopy.Compiler.Plan;

/// <summary>
/// The general form: any number of rules over the same rows, as one operation. Each row does the same thing to what is
/// carried along the rows: it maps each state to a state, and adds an amount to each total. Doing that for one row after
/// another is associative, so blocks of rows can be combined in any grouping. A row's results depend on nothing but the
/// row and what is carried to it.
/// </summary>
/// <param name="Rows">The rows in their order: those of a table, or those of a range of each row of a table.</param>
/// <param name="Parts">What is computed for each row. Each part uses only variables of the rows and of earlier parts.</param>
public sealed record Solved(string Name, Relation Rows, Seq<Part> Parts, Seq<Result> Results) : PlanStep;

/// <summary>Something computed for each row.</summary>
public abstract record Part;

/// <summary>A value with a name, so that it is computed once.</summary>
public sealed record Named(Local Variable, Expr Value) : Part;

/// <summary>A state that each row may change.</summary>
/// <param name="Before">The state that is carried to a row.</param>
/// <param name="After">The state that the row leaves.</param>
/// <param name="Next">The state after a row, from the row and <paramref name="Before"/>.</param>
/// <param name="States">How many values the state has.</param>
/// <param name="Restarts">Whether it begins again with each range, and not only with the first row.</param>
/// <param name="Class">A number from 0 to 255 of the row alone that says all that <paramref name="Next"/> asks of it, if there is one.</param>
public sealed record CarriedState(Local Before, Local After, Expr Start, Expr Next, int States, bool Restarts, Expr? Class = null) : Part;

/// <summary>The 64-bit total of the rows before each row. It wraps.</summary>
public sealed record CarriedTotal(Local Before, Expr Amount) : Part;

/// <summary>
/// What a tree or a graph over the rows' table gives each of its rows. It is solved before the rows are gone over.
/// </summary>
/// <param name="From">
/// The tree or graph. Its variables have numbers below zero, given in order, so two that are the same thing are equal.
/// </param>
/// <param name="Values">
/// What each row has of it, in the order in which it defines them. For a <see cref="Visit"/>, whether the row is visited.
/// </param>
public sealed record Climbed(Relation From, Seq<Local> Values) : Part;

/// <summary>What one rule makes of the rows that meet its condition.</summary>
public sealed record Result(string Rule, Expr Condition, Output Output);
