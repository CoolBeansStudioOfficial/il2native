using System.Globalization;
using Canopy.Compiler.Plan;

namespace Canopy.Compiler.Solving;

/// <summary>
/// Writes a long chain of choices that compare one value with constants as a search by halves: of those that are left, the ones below a
/// constant in the middle are on one side and the others on the other. A kernel then nests as deep as the logarithm of the chain, where the
/// chain itself nests as deep as it is long, which a WebGPU shader may not from 127 on, and a row takes so many comparisons and no more.
/// </summary>
static class Chains
{
    /// <summary>Shorter chains stay as they are.</summary>
    const int Long = 8;

    /// <summary>So many are compared one after another at the ends of the search.</summary>
    const int Last = 2;

    public static Pipeline Apply(Pipeline plan) => Nodes.Exchange(plan, Instead, variable => variable);

    static object? Instead(object node)
    {
        if (node is not Choose first || Test(first) is not { } head) return null;
        var value = head.Value;
        var (cases, rest) = (new List<(long At, Expr Constant, Expr Then)>(), (Expr)first);
        var seen = new HashSet<long>();
        while (rest is Choose next && Test(next) is { } test && test.Value.Equals(value))
        {
            var constant = test.Constant;
            // A constant that was compared with already never holds later.
            if (seen.Add(constant.At)) cases.Add((constant.At, constant.Expr, next.IfTrue));
            rest = next.IfFalse;
        }

        // What is left of them is said once at each end, so only something that takes nothing to compute can be.
        if (cases.Count < Long || rest is not (Const or Local)) return null;
        var ordered = cases.OrderBy(c => c.At).Select(c => (c.Constant, Then: Nodes.Exchange(c.Then, Instead, variable => variable))).ToList();
        var read = Nodes.Exchange(value, Instead, variable => variable);
        return Search(0, ordered.Count);

        Expr Search(int from, int to)
        {
            if (to - from <= Last)
            {
                var found = rest;
                for (var i = to - 1; i >= from; i--) found = new Choose(first.Type, Compare(BinaryKind.Equal, ordered[i].Constant), ordered[i].Then, found);
                return found;
            }

            var middle = (from + to) / 2;
            return new Choose(first.Type, Compare(BinaryKind.Less, ordered[middle].Constant), Search(from, middle), Search(middle, to));
        }

        Expr Compare(BinaryKind kind, Expr constant) => new Binary(new PrimitiveType(Primitive.Bool), kind, read, constant);
    }

    /// <summary>The value and the constant of a choice whose condition is that they are the same.</summary>
    static (Expr Value, (long At, Expr Expr) Constant)? Test(Choose choose)
    {
        if (choose.Condition is not Binary { Kind: BinaryKind.Equal } equal) return null;
        var (value, other) = equal.Left is Const ? (equal.Right, equal.Left) : (equal.Left, equal.Right);
        return other is Const { Type: NamedType or PrimitiveType { Kind: not (Primitive.Bool or Primitive.U64 or Primitive.F32 or Primitive.F64) } } constant && value is not Const
            && long.TryParse(constant.Value, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var at)
            ? (value, (at, constant))
            : null;
    }
}
