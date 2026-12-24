using Canopy.Compiler.Plan;
using CommandKind = Canopy.Compiler.Rules.CommandKind;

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

    /// <summary>One step inside a merged kernel.</summary>
    /// <param name="Run">Writes the step, which may go on to the next row.</param>
    /// <param name="Define">Only gives its variables their meaning, without dropping rows.</param>
    /// <param name="Goes">In place of both: how it goes over other rows.</param>
    sealed record Step(Action<KernelWriter>? Run, Action<KernelWriter>? Define, Goes? Goes = null)
    {
        public Step(Goes goes) : this(null, null, goes)
        {
        }
    }

    /// <summary>How a step goes over other rows for each row.</summary>
    /// <param name="Range">The first of them and how many there are, if they are next to each other.</param>
    /// <param name="Walk">Otherwise begins a loop that finds one after another.</param>
    /// <param name="Enter">What happens to each of them. It may go on to the next row.</param>
    /// <param name="Define">Only gives variables their meaning.</param>
    /// <param name="First">For what is found one after another: the first one, or a negative number, without a loop.</param>
    /// <param name="Next">The column that says which one is after each.</param>
    sealed record Goes(
        Func<KernelWriter, (Leaf Start, Leaf Count)>? Range, Func<KernelWriter, Leaf>? Walk, Action<KernelWriter, Leaf> Enter, Action<KernelWriter, Leaf> Define,
        Func<KernelWriter, Leaf>? First = null, int Next = -1);

    /// <summary>The rows a merged kernel goes over, and what it does with each.</summary>
    /// <param name="Variables">Those that the steps define.</param>
    sealed record Route(Frame From, List<Step> Steps, List<Local> Variables);

    /// <summary>Rows that others look up by a key.</summary>
    /// <param name="Steps">What happens to a row that was found. None of it goes over other rows.</param>
    /// <param name="Words">What their keys are, or none if a bucket itself has them.</param>
    /// <param name="Start">If the rows of each bucket are next to each other: where they begin in <paramref name="Members"/>.</param>
    sealed record Side(Route Route, IReadOnlyList<int> Words, int Heads, int Next, int Start = -1, int Members = -1);

    readonly List<(Relation Relation, Seq<Expr> Keys, Side Side)> sides = [];

    /// <summary>What a relation does with each row of its input.</summary>
    static Step StepOf(Relation relation)
    {
        switch (relation)
        {
            case Filter filter: return new(w => w.Require(w.Evaluate(filter.Condition).Only), _ => { });

            case Let let:
                void Name(KernelWriter w) => w.DefineLater(let.Variable.Id, let.Value);
                return new(Name, Name);

            case Present present:
                Value Define(KernelWriter w)
                {
                    var optional = w.Evaluate(present.Optional);
                    w.Define(present.Value.Id, optional.Part(1, present.Value.Type, optional.Leaves.Count - 1));
                    return optional;
                }

                return new(w => w.Require(Define(w).Leaves[0]), w => Define(w));

            case Expand expand:
                void Row(KernelWriter w, Leaf row) => w.Define(expand.Row.Id, new(expand.Row.Type, [row]));
                return new(new Goes(w => w.Evaluate(expand.Range).Leaves is var range ? (range[0], range[1]) : default, null, Row, Row));

            default: throw new NotSupportedException(relation.GetType().Name);
        }
    }

    /// <summary>Goes over the rows of a side that have the same keys.</summary>
    static Goes Meets(Side side, Seq<Expr> keys)
    {
        void Attach(KernelWriter w, Leaf row, bool isRun)
        {
            if (isRun && side.Words.Count == 0) w.Require(w.HasKey(side.Start, side.Members, row, WordsOf(w, keys)));
            if (side.Start >= 0) row = w.RowOf(side.Start, side.Members, row);

            // A bucket has only rows that meet their conditions.
            if (isRun && side.Words.Count > 0)
            {
                var words = WordsOf(w, keys);
                for (var i = 0; i < words.Count; i++) w.Require(w.Op(BinaryKind.Equal, w.ColumnAt(side.Words[i], row), w.As(Primitive.I32, words[i])));
            }

            w.Attach(side.Route.From.Variables, row);
            foreach (var step in side.Route.Steps) (isRun && side.Start < 0 ? step.Run! : step.Define!)(w);
        }

        return new(
            side.Start < 0 ? null : w => BucketOf(w, side.Start, w.BucketIn(side.Start, WordsOf(w, keys), w.RowCount(side.Route.From.Rows))),
            side.Start >= 0 ? null : w => w.Along(side.Heads, side.Next, WordsOf(w, keys)),
            (w, row) => Attach(w, row, true), (w, row) => Attach(w, row, false), side.Start >= 0 ? null : w => w.FirstOf(side.Heads, WordsOf(w, keys)), side.Next);
    }

    static Step HasSome(Goes rows) => new(w => w.Require(w.Op(BinaryKind.Greater, rows.Range!(w).Count, w.Int(0))), _ => { });

    static Step HasSome(Side side, Seq<Expr> keys) => new(w =>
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
    }, _ => { });

    static Func<KernelWriter, Leaf> CountIn(Side side, Seq<Expr> keys) => w => BucketOf(w, side.Start, w.BucketIn(side.Start, WordsOf(w, keys), w.RowCount(side.Route.From.Rows))).Count;

    static Step HasFewer(Fewer fewer, Func<KernelWriter, Leaf> one, Func<KernelWriter, Leaf> two) =>
        new(w => w.Require(w.Op(fewer.IsFirst ? BinaryKind.LessOrEqual : BinaryKind.Greater, one(w), two(w))), _ => { });

    /// <summary>The most columns by which rows of a fact can be found. All together there is one row for them.</summary>
    static int KeysOf(FactTable fact) => fact.Combine == Combining.Union ? fact.Columns.Count : fact.Keys;

    /// <summary>For each of the first columns of a fact, which of some keys it is, or -1.</summary>
    static List<int> OrderOf(FactTable fact, Local row, Seq<Expr> keys) =>
        [.. fact.Columns.Take(keys.Count).Select(c => keys.ToList().IndexOf(new ColumnOf(c.Type, row, fact.Name, c.Name)))];

    /// <summary>Goes over the rows of a fact that have some values in its first columns.</summary>
    static Goes InOrder(TableLayout layout, Route route, List<int> order, Seq<Expr> values)
    {
        var fact = (FactTable)layout.Table;
        void Attach(KernelWriter w, Leaf at, bool isRun)
        {
            w.Attach(route.From.Variables, at);
            foreach (var step in route.Steps) (isRun ? step.Run! : step.Define!)(w);
        }

        return new(w =>
        {
            var given = order.ConvertAll(i => w.Evaluate(values[i]));
            var (start, count) = (w.ColumnAtOrNothing(layout.First, given[0].Only), w.ColumnAtOrNothing(layout.Count, given[0].Only));
            return order.Count == 1 ? (start, count) : w.Among(start, count, [.. order.Skip(1).Select((_, i) => new Source(fact.Columns[i + 1].Type, layout.Columns[i + 1]))], [.. given.Skip(1)], isOne: order.Count == KeysOf(fact));
        }, null, (w, at) => Attach(w, at, true), (w, at) => Attach(w, at, false));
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

    Goes GoOver(Members members)
    {
        var layout = layouts.Tables[SetOf(members.Set, members.Input)];
        var fact = (FactTable)layout.Table;
        var isList = layout.Next >= 0;
        var stored = layout.Columns[fact.Keys];

        // An unknown set has every row as a member.
        Leaf IsUnknown(KernelWriter w) => fact.Limit == 0 ? w.Bool(false) : w.Op(BinaryKind.Less, w.Evaluate(members.Set).Leaves[1], w.Int(0));
        var most = enough.TryGetValue(members.Member.Id, out var limit) ? limit : 0;
        Leaf Everything(KernelWriter w)
        {
            if (fact.Limit == 0 || members.Member.Type is not RefType row) return w.Int(0);
            var all = w.RowCount(layouts.Tables[row.Table].Rows);
            return most == 0 ? all : w.Op(BinaryKind.Min, all, w.Int(most));
        }

        void Define(KernelWriter w, Leaf row) => w.Define(members.Member.Id, fact.Limit == 0
            ? w.ReadAt(new(members.Member.Type, stored), row)
            : new(members.Member.Type, [w.If(IsUnknown(w), row, w.ColumnAtOrNothing(stored[0], row))]));
        return new(
            isList ? null : w =>
            {
                var (set, isUnknown) = (w.Evaluate(members.Set), IsUnknown(w));
                return (w.If(isUnknown, w.Int(0), set.Leaves[0]), w.If(isUnknown, Everything(w), set.Leaves[1]));
            },
            isList ? w => w.AlongSet(layout.Next, w.Evaluate(members.Set).Leaves[0], IsUnknown(w), Everything(w)) : null, Define, Define,
            isList && fact.Limit == 0 ? w => w.Evaluate(members.Set).Leaves[0] : null, layout.Next);
    }

    /// <summary>
    /// For members that are only put into a set with a limit: one more than the limit. So many of an unknown set are enough
    /// to make that set unknown too.
    /// </summary>
    readonly Dictionary<int, int> enough = [];

    void FindEnough(Rule step, FactTable fact)
    {
        enough.Clear();
        if (fact.Limit == 0 || ((Emit)step.Output).Columns[fact.Keys] is not Local member) return;
        if (Nodes.All(step.Rows).Concat(((Emit)step.Output).Columns.Take(fact.Keys).SelectMany(Nodes.All)).Count(n => member.Equals(n)) == 1
            && Nodes.All(step.Rows).OfType<Members>().Any(m => m.Member.Equals(member))) enough[member.Id] = fact.Limit + 1;
    }

    /// <summary>The fact that an expression's set belongs to.</summary>
    static string SetOf(Expr set, Relation rows) => set switch
    {
        FactOf fact => fact.Fact,
        Choose choose => SetOf(choose.IfTrue, rows),
        Local local when DefinitionOf(local.Id, rows) is { } definition => SetOf(definition, rows),
        ValueOf { Optional: Some some } => SetOf(some.Value, rows),
        _ => throw new NotSupportedException($"A set that {set.GetType().Name} gives."),
    };

    /// <summary>Defines what an expression needs besides the variables that are there.</summary>
    static void DefineFor(KernelWriter w, Expr value, Relation rows, IEnumerable<int> there)
    {
        foreach (var variable in VariablesOf([value]))
        {
            if (there.Contains(variable) || DefinitionOf(variable, rows) is not { } definition) continue;
            DefineFor(w, definition, rows, there);
            w.DefineLater(variable, definition);
        }
    }
}
