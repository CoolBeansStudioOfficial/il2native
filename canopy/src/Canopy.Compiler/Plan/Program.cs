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

    /// <summary>How many bytes pieces are.</summary>
    public static Expr SizeOf(Seq<Piece> pieces)
    {
        var type = new PrimitiveType(Primitive.I32);
        Expr Of(BinaryKind kind, Expr left, Expr right) => new Binary(type, kind, left, right);
        Const Number(int value) => new(type, value.ToString(System.Globalization.CultureInfo.InvariantCulture));

        // A byte for each seven bits that are used, or that say more than the sign.
        Expr Leb(LebPiece leb)
        {
            var value = leb.Signed
                ? new Binary(leb.Value.Type, BinaryKind.Xor, leb.Value, new Binary(leb.Value.Type, BinaryKind.ShiftRight, leb.Value, Number(63)))
                : leb.Value;
            var used = Of(BinaryKind.Subtract, Number(64), new Unary(type, UnaryKind.LeadingZeros, value));
            return leb.Signed
                ? Of(BinaryKind.Add, Of(BinaryKind.Divide, used, Number(7)), Number(1))
                : Of(BinaryKind.Max, Of(BinaryKind.Divide, Of(BinaryKind.Add, used, Number(6)), Number(7)), Number(1));
        }

        var constant = pieces.Sum(p => p is FixedPiece number ? number.Size : p is TextPiece text ? System.Text.Encoding.UTF8.GetByteCount(text.Text) : 0);
        var sizes = pieces.Where(p => p is not (FixedPiece or TextPiece)).Select(piece => piece switch
        {
            LebPiece leb => Leb(leb),
            RangePiece range => new RangeCount(type, range.Bytes),
            CallPiece call => new Call(type, Description.SizeOf(call.Description), call.Arguments),
            ChoosePiece choose => new Choose(type, choose.Condition, SizeOf(choose.IfTrue), SizeOf(choose.IfFalse)),
            _ => throw new NotSupportedException(piece.GetType().Name),
        }).ToList();
        if (constant > 0 || sizes.Count == 0) sizes.Add(Number(constant));
        return sizes.Aggregate((a, b) => Of(BinaryKind.Add, a, b));
    }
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

/// <summary>What can be known about a table of facts before anything runs. See <see cref="Known"/>.</summary>
public enum KnownKind
{
    /// <summary>The rules give each value of these columns together at most once. So no two rows of the table agree on them.</summary>
    AtMostOnce,

    /// <summary>
    /// The rules give their rows in the order of these columns, if rows are gone over in their order and what each meets in its order.
    /// Not every device meets rows in their order.
    /// </summary>
    Sorted,

    /// <summary>No two rows of the table agree on these columns together, though the rules may give them often.</summary>
    Unique,

    /// <summary>Each row of the table that these columns refer to is in exactly one row of this one.</summary>
    Complete,
}

/// <summary>
/// Something about a table of facts that follows from the rules alone. Any back end may use or ignore it. That a fact only grows is said by
/// <see cref="Repeat.Grows"/>, and how many states something carried has by <see cref="CarriedState"/>.
/// </summary>
public sealed record Known(string Table, KnownKind Kind, Seq<int> Columns);

/// <summary>What a rule library declares. It travels with the library, so others can build on it without its source.</summary>
public sealed record Library(
    Seq<TypeDeclaration> Types, Seq<TableDeclaration> Tables, Seq<Function> Functions, Seq<Description> Descriptions, Seq<Stage> Stages, Seq<Known> Knows);

/// <summary>A whole pipeline. This is the only thing back ends share, and it says nothing about any device.</summary>
/// <param name="Assumes">What a solved plan takes for granted. Without it, the unsolved plan must run.</param>
public sealed record Pipeline(string Name, Seq<string> Inputs, Seq<string> Outputs, Library Contents, Seq<Tiling> Assumes);

/// <summary>
/// Says that the ranges in a column cover the rows of another table exactly: each begins where the one before it ended,
/// from the first row to the last. Then going through each range in turn is going through the table.
/// </summary>
public sealed record Tiling(string Owner, string Column, string Table);
