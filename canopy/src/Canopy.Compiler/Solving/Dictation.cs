using Canopy.Compiler.Plan;
using Canopy.Compiler.Rules;

namespace Canopy.Compiler.Solving;

/// <summary>A line that <see cref="Equating"/> wrote, with the part of a plan that it names.</summary>
sealed record Dictation(int Number, Does Does, object? Node, int A, int B, int C, int D)
{
    static readonly PrimitiveType Bool = new(Primitive.Bool);
    static readonly PrimitiveType I32 = new(Primitive.I32);
    static readonly PrimitiveType I64 = new(Primitive.I64);

    public static IReadOnlyList<Dictation> InOrder(IEnumerable<Dictation> lines) => [.. lines.OrderBy(l => l.Number)];

    /// <summary>The expression that the line makes, if it makes one the same way wherever it is.</summary>
    /// <param name="of">The expression of a line before.</param>
    public Expr? Expression(Func<int, Expr> of, Numbers numbers) => Does switch
    {
        Does.Given => (Expr)Node!,
        Does.Fresh => numbers.New(((Expr)Node!).Type),
        Does.FreshCount => numbers.New(I64),
        Does.FreshFlag => numbers.New(Bool),
        Does.Number => new Const(I64, A.ToString(System.Globalization.CultureInfo.InvariantCulture)),
        Does.Swap => Nodes.Replace(of(A), new Dictionary<int, Expr> { [((Local)of(B)).Id] = of(C) }),
        Does.Choose => new Choose(I64, of(A), of(B), of(C)),
        Does.ChooseAs => new Choose(of(B).Type, of(A), of(B), of(C)),
        Does.Narrowed => new Plan.Convert(I32, of(A)),
        Does.ValueOf => new ValueOf(((Expr)Node!).Type, of(A)),
        Does.HasValue => new HasValue(Bool, of(A)),
        Does.And => new Binary(Bool, BinaryKind.And, of(A), of(B)),
        Does.Differ => new Binary(Bool, BinaryKind.NotEqual, of(A), of(B)),
        _ => null,
    };
}
