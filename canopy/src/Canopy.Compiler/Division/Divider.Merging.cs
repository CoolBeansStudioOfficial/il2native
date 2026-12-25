using Canopy.Compiler.Plan;
using CommandKind = Canopy.Compiler.Rules.CommandKind;
using Finding = Canopy.Compiler.Rules.Finding;

namespace Canopy.Compiler.Division;

/// <summary>
/// Merged kernels. Steps that look at one row after another become one loop, with a loop inside it wherever a row meets
/// several others. Nothing that passes between them is stored. A kernel ends only at a sort, a total or a tree, which need
/// all of their input. On a graphics card it also ends where rows meet different numbers of others, because threads that
/// run together must have the same amount of work.
/// </summary>
sealed partial class Divider
{
    /// <summary>Whether steps are merged. Without that, each step is a kernel of its own, for debugging and comparison.</summary>
    bool isMerged;

    /// <summary>The rows of a relation, and what gives the variables of one of them their meaning.</summary>
    sealed record Route(Frame From, List<Action<KernelWriter>> Defines);

    /// <summary>Rows that others look up by a key.</summary>
    /// <param name="Words">What their keys are, or none if a bucket itself has them.</param>
    /// <param name="Start">If the rows of each bucket are next to each other: where they begin in <paramref name="Members"/>.</param>
    sealed record Side(Route Route, IReadOnlyList<int> Words, int Start, int Members);

    readonly List<(Relation Relation, Seq<Expr> Keys, Side Side)> sides = [];

    /// <summary>What a step of a relation that others look up gives its variables. Those that only drop rows give nothing.</summary>
    static Action<KernelWriter> DefinedBy(Relation relation) => relation switch
    {
        Let let => w => w.DefineLater(let.Variable.Id, let.Value),
        Present present => w =>
        {
            var optional = w.Evaluate(present.Optional);
            w.Define(present.Value.Id, optional.Part(1, present.Value.Type, optional.Leaves.Count - 1));
        },
        _ => _ => { },
    };

    /// <summary>The rows of a side that have the same keys, in its bucket.</summary>
    static Func<KernelWriter, (Leaf Start, Leaf Count)> Meets(Side side, Seq<Expr> keys) =>
        w => BucketOf(w, side.Start, w.BucketIn(side.Start, WordsOf(w, keys), w.RowCount(side.Route.From.Rows)));

    /// <summary>
    /// Leaves a row out unless some row of a side has the same keys. How the keys are compared follows from the side: the processor's buckets keep
    /// them beside the row numbers, and a card's sides have them in columns, so there is nothing to choose.
    /// </summary>
    static void RequireAny(KernelWriter w, Side side, Seq<Expr> keys)
    {
        var words = WordsOf(w, keys);
        var (start, count) = BucketOf(w, side.Start, w.BucketIn(side.Start, words, w.RowCount(side.Route.From.Rows)));
        var (at, end, isThere) = (w.Declare(start), w.Keep(w.Op(BinaryKind.Add, start, count)), w.Declare(w.Bool(false)));
        w.Repeat(() => w.Op(BinaryKind.And, w.Op(BinaryKind.Less, at, end), w.Not(isThere)), () =>
        {
            if (side.Words.Count == 0) w.Assign(isThere, w.HasKey(side.Start, side.Members, at, words));
            else if (w.ColumnAt(side.Members, w.Keep(at)) is var row) w.Assign(isThere, words.Select((word, i) => w.Op(BinaryKind.Equal, w.ColumnAt(side.Words[i], row), w.As(Primitive.I32, word))).Aggregate((a, b) => w.Op(BinaryKind.And, a, b)));
            w.Assign(at, w.Op(BinaryKind.Add, at, w.Int(1)));
        });
        w.Require(isThere);
    }

    /// <summary>For each of the first columns of a fact, which of some keys it is, or -1.</summary>
    static List<int> OrderOf(FactTable fact, Local row, Seq<Expr> keys) =>
        [.. fact.Columns.Take(keys.Count).Select(c => keys.ToList().IndexOf(new ColumnOf(c.Type, row, fact.Name, c.Name)))];

    /// <summary>The rows of a fact that have some values in its first columns.</summary>
    static Func<KernelWriter, (Leaf Start, Leaf Count)> InOrder(TableLayout layout, List<int> order, Seq<Expr> values, Finding how)
    {
        var fact = (FactTable)layout.Table;
        return w =>
        {
            var given = order.ConvertAll(i => w.Evaluate(values[i]));
            var (start, count) = (w.ColumnAtOrNothing(layout.First, given[0].Only), w.ColumnAtOrNothing(layout.Count, given[0].Only));
            return how == Finding.Directly ? (start, count)
                : w.Among(start, count, [.. order.Skip(1).Select((_, i) => new Source(fact.Columns[i + 1].Type, layout.Columns[i + 1]))], [.. given.Skip(1)], isOne: how == Finding.ByHalvesForOne);
        };
    }

    /// <summary>Finds where the facts about each row begin, and how many there are.</summary>
    int Begin(TableLayout layout, int places)
    {
        var key = layout.Columns[0][0];
        var (groups, start) = Groups([key], RowNumber, layout.Rows);
        var (row, count) = (Column(), Column());
        Apply(new(groups, NoVariables), [row, count], w =>
        {
            var begin = w.Column(start);
            w.Store(row, w.ColumnAt(key, begin));
            w.Store(count, w.Op(BinaryKind.Subtract, w.Column(start, after: 1), begin));
        });
        (layout.First, layout.Count) = (Column(), Column());
        Command(CommandKind.Scatter, row, start, groups, places, layout.First, 0);
        Command(CommandKind.Scatter, row, count, groups, places, layout.Count, 0);
        return groups;
    }

    static IReadOnlyList<Leaf> WordsOf(KernelWriter w, Seq<Expr> keys) => [.. keys.SelectMany(k => w.Words(w.Evaluate(k)))];

    static (Leaf Start, Leaf Count) BucketOf(KernelWriter w, int start, Leaf bucket)
    {
        var begin = w.ColumnAt(start, bucket);
        return (begin, w.Op(BinaryKind.Subtract, w.ColumnAt(start, w.Op(BinaryKind.Add, bucket, w.Int(1))), begin));
    }
}
