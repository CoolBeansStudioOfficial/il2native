using Canopy.Compiler.Plan;

namespace Canopy.Compiler.Division;

/// <summary>How kernels find something among rows that are in order.</summary>
static class Searches
{
    /// <summary>Finds the rows with some values among sorted ones, by halves.</summary>
    /// <param name="isOne">Whether there is at most one.</param>
    public static (Leaf Start, Leaf Count) Among(this KernelWriter w, Leaf start, Leaf count, IReadOnlyList<Source> columns, IReadOnlyList<Value> values, bool isOne)
    {
        IReadOnlyList<Leaf> wanted = [.. values.SelectMany(v => w.Words(v))];
        IReadOnlyList<Leaf> WordsAt(Leaf row) => [.. columns.SelectMany(c => w.Words(w.ReadAtOrNothing(c, row)))];
        var end = w.Op(BinaryKind.Add, start, count);
        var first = Search(w, start, end, row => ComesBefore(w, WordsAt(row), wanted));
        if (isOne)
        {
            var isThere = WordsAt(first).Zip(wanted, (a, b) => w.Op(BinaryKind.Equal, a, b)).Aggregate(w.Op(BinaryKind.Less, first, end), (a, b) => w.Op(BinaryKind.And, a, b));
            return (first, w.If(isThere, w.Int(1), w.Int(0)));
        }

        var last = Search(w, first, end, row => w.Not(ComesBefore(w, wanted, WordsAt(row))));
        return (first, w.Op(BinaryKind.Subtract, last, first));
    }

    /// <summary>Whether a set has something among its members, which are sorted. An unknown one has everything.</summary>
    public static Leaf IsAmong(this KernelWriter w, Source members, Value set, Value member)
    {
        var end = w.Op(BinaryKind.Add, set.Leaves[0], set.Leaves[1]);
        var place = Search(w, set.Leaves[0], end, row => ComesBefore(w, w.Words(w.ReadAtOrNothing(members, row)), w.Words(member)));
        var isMember = w.Op(BinaryKind.And, w.Op(BinaryKind.Less, place, end), w.AreEqual(w.ReadAtOrNothing(members, place), member));
        return w.Op(BinaryKind.Or, w.Op(BinaryKind.Less, set.Leaves[1], w.Int(0)), isMember);
    }

    /// <summary>The first of some rows that does not come before what is searched. All that do come first.</summary>
    static Leaf Search(KernelWriter w, Leaf start, Leaf end, Func<Leaf, Leaf> isBefore)
    {
        var (low, high) = (w.Declare(start), w.Declare(end));
        w.Repeat(() => w.Op(BinaryKind.Less, low, high), () =>
        {
            var middle = w.Op(BinaryKind.Add, low, w.Op(BinaryKind.ShiftRight, w.Op(BinaryKind.Subtract, high, low), w.Int(1)));
            w.When(isBefore(middle), () => w.Assign(low, w.Op(BinaryKind.Add, middle, w.Int(1))), () => w.Assign(high, middle));
        });
        return w.Keep(low);
    }

    static Leaf ComesBefore(KernelWriter w, IReadOnlyList<Leaf> a, IReadOnlyList<Leaf> b)
    {
        var result = w.Op(BinaryKind.Less, a[a.Count - 1], b[b.Count - 1]);
        for (var i = a.Count - 2; i >= 0; i--)
            result = w.If(w.Op(BinaryKind.Equal, a[i], b[i]), result, w.Op(BinaryKind.Less, a[i], b[i]));
        return result;
    }
}
