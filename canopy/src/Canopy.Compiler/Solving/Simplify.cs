using Canopy.Compiler.Plan;

namespace Canopy.Compiler.Solving;

/// <summary>Removes what an expression does not need, such as looking inside something that was just put there.</summary>
static class Simplify
{
    static readonly PrimitiveType Bool = new(Primitive.Bool);
    static readonly Const True = new(Bool, "true");
    static readonly Const False = new(Bool, "false");

    public static T All<T>(T node) where T : notnull => Nodes.Rewrite(node, inner => inner switch
    {
        Expr expr => One(expr),
        ChoosePiece choose => choose with { IfTrue = Pieces(choose.IfTrue), IfFalse = Pieces(choose.IfFalse) },
        WriteBytes write => write with { Pieces = Pieces(write.Pieces) },
        _ => inner,
    });

    /// <summary>What a row writes, without choices that are none.</summary>
    public static Seq<Piece> Pieces(Seq<Piece> pieces) => pieces.Any(IsNone)
        ? pieces.SelectMany(p => p is ChoosePiece choose && IsNone(choose) ? Pieces(choose.Condition.Equals(False) ? choose.IfFalse : choose.IfTrue) : Seq.Of(p)).ToSeq() : pieces;

    static bool IsNone(Piece piece) => piece is ChoosePiece choose && (choose.Condition is Const || choose.IfTrue.Equals(choose.IfFalse));

    /// <summary>One expression whose parts are simple already.</summary>
    static Expr One(Expr expr) => expr switch
    {
        HasValue { Optional: Some } => True,
        HasValue { Optional: None } => False,
        HasValue { Optional: Choose choose } => One(new Choose(Bool, choose.Condition, One(new HasValue(Bool, choose.IfTrue)), One(new HasValue(Bool, choose.IfFalse)))),
        ValueOf { Optional: Some some } => some.Value,

        // Where there is no value it may be anything, and so also what the other side has.
        ValueOf { Optional: Choose { IfFalse: None } choose } value => One(new ValueOf(value.Type, choose.IfTrue)),
        ValueOf { Optional: Choose { IfTrue: None } choose } value => One(new ValueOf(value.Type, choose.IfFalse)),

        Unary { Kind: UnaryKind.Not, Value: Const known } => known.Equals(True) ? False : True,
        Unary { Kind: UnaryKind.Not, Value: Unary { Kind: UnaryKind.Not, Value: var twice } } => twice,
        Binary { Kind: BinaryKind.And, Type: PrimitiveType { Kind: Primitive.Bool } } both =>
            both.Left.Equals(True) ? both.Right : both.Right.Equals(True) || both.Left.Equals(both.Right) ? both.Left
            : both.Left.Equals(False) || both.Right.Equals(False) ? False : both,
        Binary { Kind: BinaryKind.Or, Type: PrimitiveType { Kind: Primitive.Bool } } both =>
            both.Left.Equals(False) ? both.Right : both.Right.Equals(False) || both.Left.Equals(both.Right) ? both.Left
            : both.Left.Equals(True) || both.Right.Equals(True) ? True : both,

        Plan.Convert { Type: PrimitiveType, Value: Const { Type: PrimitiveType, Value: "0" } } zero => new Const(zero.Type, "0"),
        Choose { Condition: Const known } choose => known.Equals(True) ? choose.IfTrue : choose.IfFalse,
        Choose choose when choose.IfTrue.Equals(choose.IfFalse) => choose.IfTrue,
        Choose { Type: PrimitiveType { Kind: Primitive.Bool } } choose when choose.IfTrue.Equals(True) && choose.IfFalse.Equals(False) => choose.Condition,
        Choose { Type: PrimitiveType { Kind: Primitive.Bool } } choose when choose.IfFalse.Equals(False) => One(new Binary(Bool, BinaryKind.And, choose.Condition, choose.IfTrue)),
        Choose { Type: PrimitiveType { Kind: Primitive.Bool } } choose when choose.IfTrue.Equals(True) => One(new Binary(Bool, BinaryKind.Or, choose.Condition, choose.IfFalse)),
        _ => expr,
    };
}
