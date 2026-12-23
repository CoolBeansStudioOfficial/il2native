namespace Canopy.Compiler.Plan;

/// <summary>What a rule does with its rows.</summary>
public abstract record Output;

/// <summary>Adds one fact for each row.</summary>
public sealed record Emit(string Fact, Seq<Expr> Columns) : Output;

/// <summary>Writes the bytes of each row, in a complete order.</summary>
public sealed record WriteBytes(Seq<SortKey> Order, Seq<Piece> Pieces) : Output;

/// <summary>Bytes whose number and content come from one description.</summary>
public abstract record Piece;

/// <summary>A number in a fixed number of bytes, the lowest first.</summary>
public sealed record FixedPiece(Expr Value, int Size) : Piece;

/// <summary>A 64-bit number in its shortest LEB128 form.</summary>
public sealed record LebPiece(Expr Value, bool Signed) : Piece;

public sealed record RangePiece(Expr Bytes) : Piece;

/// <summary>The same text in every row, in UTF-8.</summary>
public sealed record TextPiece(string Text) : Piece;

/// <summary>What a row function describes. Small ones are in its place, and only large ones are called.</summary>
public sealed record CallPiece(string Description, Seq<Expr> Arguments) : Piece;

public sealed record ChoosePiece(Expr Condition, Seq<Piece> IfTrue, Seq<Piece> IfFalse) : Piece;

/// <summary>
/// A row function that describes bytes. The function with <see cref="SizeName"/> says how many they are.
/// </summary>
public sealed record Description(string Name, Seq<Local> Parameters, Seq<Piece> Pieces) : RowFunction(Name, Parameters)
{
    public string SizeName => SizeOf(Name);

    public static string SizeOf(string description) => description + ".Size";
}

/// <param name="Reads">Every table whose rows the rule looks at.</param>
public sealed record Rule(string Name, Relation Rows, Output Output, Seq<string> Reads);

/// <summary>Part of a stage. Everything a step reads was finished by the steps before it.</summary>
public abstract record PlanStep;

public sealed record RunRule(Rule Rule) : PlanStep;

/// <summary>
/// Rules applied until they produce nothing new. Their facts only grow, so each round needs to consider only what
/// the last one added.
/// </summary>
public sealed record Repeat(string Name, string BoundedBy, Seq<string> Grows, Seq<Rule> Rules) : PlanStep;

/// <param name="Reads">The tables the stage is given.</param>
/// <param name="Produces">The facts its rules produce.</param>
public sealed record Stage(string Name, Seq<string> Reads, Seq<string> Produces, Seq<PlanStep> Steps);

/// <summary>What a rule library declares. It travels with the library, so others can build on it without its source.</summary>
public sealed record Library(
    Seq<TypeDeclaration> Types, Seq<TableDeclaration> Tables, Seq<Function> Functions, Seq<Description> Descriptions, Seq<Stage> Stages);

/// <summary>A whole pipeline. This is the only thing back ends share, and it says nothing about any device.</summary>
/// <param name="Assumes">What a solved plan takes for granted. Without it, the unsolved plan must run.</param>
public sealed record Pipeline(string Name, Seq<string> Inputs, Seq<string> Outputs, Library Contents, Seq<Tiling> Assumes);

/// <summary>
/// Says that the ranges in a column cover the rows of another table exactly: each begins where the one before it ended,
/// from the first row to the last. Then going through each range in turn is going through the table.
/// </summary>
public sealed record Tiling(string Owner, string Column, string Table);
