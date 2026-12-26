namespace Canopy.Compiler.Plan;

/// <summary>
/// A chain of conditions of which the first that holds decides is as many choices inside of each other as it has conditions. WGSL allows 127
/// blocks inside of each other, and whatever reads such a kernel goes as deep. So a long chain is written as a search by halves: whether any
/// condition of the first half holds, and then the same within that half or the other one. No condition is asked that the chain would not ask,
/// except that the last few before the one that holds are asked twice.
/// </summary>
static class LongChoices
{
    /// <summary>The longest chain that stays as it is.</summary>
    const int Most = 32;

    /// <summary>How many conditions are asked one after the other at the end of a search. So many at most are asked twice.</summary>
    const int Block = 16;

    static readonly PrimitiveType Bool = new(Primitive.Bool);

    public static Library Shallow(Library contents) => Within(contents);

    static T Within<T>(T node) where T : notnull => Nodes.Exchange(node, Instead, variable => variable);

    /// <summary>What a long chain becomes, or null for anything else.</summary>
    static object? Instead(object node) => node switch
    {
        // A set is not a value that can be chosen, see SetChoices.
        Choose { Type: not SetType } choice => Found(
            choice, one => (one.Condition, one.IfTrue, one.IfFalse), other => other is Choose next && next.Type == choice.Type ? next : null,
            (condition, then, otherwise) => new Choose(choice.Type, condition, then, otherwise)),
        If choice => Found(
            choice, one => (one.Condition, one.Then, one.Else), other => other.Count == 1 ? other[0] as If : null,
            (condition, then, otherwise) => Seq.Of<Statement>(new If(condition, then, otherwise))) is { } statements ? statements[0] : null,
        ChoosePiece choice => Found(
            choice, one => (one.Condition, one.IfTrue, one.IfFalse), other => other.Count == 1 ? other[0] as ChoosePiece : null,
            (condition, then, otherwise) => Seq.Of<Piece>(new ChoosePiece(condition, then, otherwise))) is { } pieces ? pieces[0] : null,
        _ => null,
    };

    /// <summary>The search for the chain that begins with a choice, or null if it is short.</summary>
    static T? Found<C, T>(C first, Func<C, (Expr Condition, T Then, T Otherwise)> parts, Func<T, C?> next, Func<Expr, T, T, T> choose) where C : class where T : class
    {
        var ways = new List<(Expr Condition, T Then)>();
        T last;
        for (var at = first; ;)
        {
            var (condition, then, otherwise) = parts(at);
            ways.Add((condition, then));
            last = otherwise;
            if (next(otherwise) is not { } further) break;
            at = further;
        }

        if (ways.Count <= Most) return null;
        for (var i = 0; i < ways.Count; i++) ways[i] = (Within(ways[i].Condition), Within(ways[i].Then));
        return Search(0, ways.Count, Within(last));

        // Without anything else, one of them is known to hold.
        T Search(int from, int to, T? otherwise)
        {
            if (to - from > Block)
            {
                var middle = Middle(from, to);
                return choose(AnyOf(from, middle), Search(from, middle, null), Search(middle, to, otherwise));
            }

            var result = otherwise;
            for (var i = to - 1; i >= from; i--) result = result is null ? ways[i].Then : choose(ways[i].Condition, ways[i].Then, result);
            return result!;
        }

        // Halves are the same here and there, so that what was asked for the whole is not asked again for its half.
        Expr AnyOf(int from, int to)
        {
            if (to - from > Block) return Either(AnyOf(from, Middle(from, to)), AnyOf(Middle(from, to), to));
            var result = ways[to - 1].Condition;
            for (var i = to - 2; i >= from; i--) result = Either(ways[i].Condition, result);
            return result;
        }

        static int Middle(int from, int to) => (from + to) / 2;

        static Expr Either(Expr first, Expr second) => new Choose(Bool, first, new Const(Bool, "true"), second);
    }
}
