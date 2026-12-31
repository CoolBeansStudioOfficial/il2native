using Canopy.Scalar;

namespace Canopy;

/// <summary>Rows on their way through a rule. C#'s query syntax is the way to write one.</summary>
public abstract class Query<T>
{
    private protected Query(Store? store) => Store = store;

    internal Store? Store { get; }

    /// <summary>The rows, each with the evidence that led to it when evidence is being recorded.</summary>
    internal abstract IEnumerable<Item<T>> Items();

    /// <summary>Keeps the rows for which a condition holds: <c>where</c>.</summary>
    public Query<T> Where(Func<T, bool> condition) => new Stream<T>(Store, Filtered(condition));

    /// <summary>Makes one row of each: <c>select</c>.</summary>
    public Query<R> Select<R>(Func<T, R> selector) => new Stream<R>(Store, Selected(selector));

    /// <summary>Expands a range into its rows.</summary>
    public Query<R> SelectMany<C, R>(Func<T, Range<C>> range, Func<T, C, R> selector) where C : struct =>
        Expand(range, r => new RangeValues<C>(r).Items(), selector);

    /// <summary>Continues only with rows whose optional value is present.</summary>
    public Query<R> SelectMany<C, R>(Func<T, C?> optional, Func<T, C, R> selector) where C : struct =>
        Expand(optional, o => o is { } value ? [new Item<C>(value, null)] : [], selector);

    /// <summary>Continues only with rows whose optional reference is present.</summary>
    public Query<R> SelectMany<C, R>(Func<T, Ref<C>?> optional, Func<T, Ref<C>, R> selector) where C : struct =>
        Expand(optional, o => o is not null ? [new Item<Ref<C>>(o, null)] : [], selector);

    /// <summary>Expands a set into its members. An unknown set has every row as a member.</summary>
    public Query<R> SelectMany<C, R>(Func<T, Set<C>> set, Func<T, C, R> selector) where C : notnull =>
        Expand(set, s => s.Members.Select(m => new Item<C>(m, null)), selector);

    /// <summary>Expands the rows of a range, or the steps along it.</summary>
    public Query<R> SelectMany<C, R>(Func<T, Query<C>> rows, Func<T, C, R> selector) =>
        Expand(rows, q => q.Items(), selector);

    /// <summary>Pairs the rows of two queries whose keys are equal.</summary>
    public Query<R> Join<O, K, R>(Query<O> other, Func<T, K> key, Func<O, K> otherKey, Func<T, O, R> selector) =>
        new Stream<R>(Store, Joined(other, key, otherKey, selector));

    /// <summary>Puts rows with equal keys together: <c>group row by key</c>. The groups and what is in them have no order.</summary>
    public Query<Grouping<K, T>> GroupBy<K>(Func<T, K> key) => GroupBy(key, row => row);

    /// <summary>Puts something of each row together with that of others with an equal key: <c>group element by key</c>.</summary>
    public Query<Grouping<K, E>> GroupBy<K, E>(Func<T, K> key, Func<T, E> element) =>
        new Stream<Grouping<K, E>>(Store, Grouped(key, element));

    /// <summary>Orders rows by a key, the smallest first: <c>orderby</c>.</summary>
    /// <remarks>
    /// The keys of an order together must tell any two rows apart. A reference to the row can be the last one.
    /// </remarks>
    public Ordered<T> OrderBy<K>(Func<T, K> key) => new(this, [Order<T>.By(key, false)]);

    /// <summary>Orders rows by a key, the largest first: <c>orderby key descending</c>.</summary>
    public Ordered<T> OrderByDescending<K>(Func<T, K> key) => new(this, [Order<T>.By(key, true)]);

    internal IEnumerable<Item<T>> Filtered(Func<T, bool> condition)
    {
        foreach (var item in Items())
        {
            var (passes, evidence) = Evidence.Observe(Store, item, condition);
            if (passes) yield return new(item.Value, evidence);
        }
    }

    internal IEnumerable<Item<R>> Selected<R>(Func<T, R> selector)
    {
        foreach (var item in Items()) yield return Evidence.Observe(Store, item, selector);
    }

    Stream<R> Expand<C, X, R>(Func<T, X> source, Func<X, IEnumerable<Item<C>>> rows, Func<T, C, R> selector)
    {
        return new(Store, Expanded());

        IEnumerable<Item<R>> Expanded()
        {
            foreach (var item in Items())
            {
                var (expanded, evidence) = Evidence.Observe(Store, item, source);
                foreach (var inner in rows(expanded))
                {
                    var pair = new Item<C>(inner.Value, Evidence.Both(evidence, inner.Evidence));
                    yield return Evidence.Observe(Store, pair, value => selector(item.Value, value));
                }
            }
        }
    }

    IEnumerable<Item<R>> Joined<O, K, R>(
        Query<O> other, Func<T, K> key, Func<O, K> otherKey, Func<T, O, R> selector)
    {
        var matches = new Dictionary<Key<K>, List<Item<O>>>();
        foreach (var item in other.Items())
        {
            var (value, evidence) = Evidence.Observe(Store, item, otherKey);
            if (!matches.TryGetValue(new(value), out var rows)) matches.Add(new(value), rows = []);
            Store?.Hold<O>();
            rows.Add(new(item.Value, evidence));
        }

        foreach (var item in Items())
        {
            var (value, evidence) = Evidence.Observe(Store, item, key);
            if (!matches.TryGetValue(new(value), out var rows)) continue;
            foreach (var match in rows)
            {
                var pair = new Item<O>(match.Value, Evidence.Both(evidence, match.Evidence));
                yield return Evidence.Observe(Store, pair, row => selector(item.Value, row));
            }
        }
    }

    IEnumerable<Item<Grouping<K, E>>> Grouped<K, E>(Func<T, K> key, Func<T, E> element)
    {
        var groups = new Dictionary<Key<K>, (List<E> Rows, Evidence? Evidence)>();
        foreach (var item in Items())
        {
            var (value, evidence) = Evidence.Observe(Store, item, key);
            var member = Evidence.Observe(Store, new Item<T>(item.Value, evidence), element);
            var group = groups.TryGetValue(new(value), out var found) ? found : ([], null);
            Store?.Hold<E>();
            group.Rows.Add(member.Value);
            groups[new(value)] = (group.Rows, Evidence.Both(group.Evidence, member.Evidence));
        }

        foreach (var (value, group) in groups)
            yield return new(new Grouping<K, E>(value.Value, group.Rows), group.Evidence);
    }
}

/// <summary>A table given to a rule.</summary>
public sealed class Table<T> : Query<T> where T : struct
{
    readonly Rows<T> rows;

    internal Table(Store store, Rows<T> rows) : base(store) => this.rows = rows;

    /// <summary>References to the rows.</summary>
    public Query<Ref<T>> Rows => new RangeRows<T>(All);

    Range<T> All => new(Store!, 0, rows.Count);

    /// <summary>Carries a state from each row to the next, within its range.</summary>
    /// <remarks>
    /// The ranges are those of the one column in the program's tables that is a range of these rows. Without such a column, the whole table is one sequence.
    /// </remarks>
    public Query<Step<T, S>> SolveSequence<S>(S start, Func<T, S, S> step) where S : struct =>
        Trees.Sequence(Store!.Sequences<T>() ?? [All], Store, start, (row, state) => step(row.Load(), state));

    /// <inheritdoc cref="SolveSequence{S}(S, Func{T, S, S})"/>
    public Query<Step<T, S>> SolveSequence<S>(S start, Func<Ref<T>, S, S> step) where S : struct =>
        Trees.Sequence(Store!.Sequences<T>() ?? [All], Store, start, step);

    /// <summary>Gives every row a state from its children's.</summary>
    /// <remarks>
    /// The children's states are combined in row order, beginning with <paramref name="start"/>. <paramref name="step"/> makes the row's own state of that.
    /// </remarks>
    public Query<Step<T, S>> SolveUp<S>(
        Func<Ref<T>, Ref<T>?> parent, S start, Func<S, S, S> combine, Func<Ref<T>, S, S> step) where S : struct =>
        Trees.Up(All, parent, start, combine, step);

    /// <summary>
    /// Gives every row a state from its parent's. A row without a parent begins with <paramref name="start"/>.
    /// </summary>
    public Query<Step<T, S>> SolveDown<S>(Func<Ref<T>, Ref<T>?> parent, S start, Func<Ref<T>, S, S> step)
        where S : struct => Trees.Down(All, parent, start, step);

    /// <summary>Follows one reference per row until there is none, and gives the last row for each.</summary>
    public Query<Chain<T>> Follow(Func<Ref<T>, Ref<T>?> next) => Trees.Follow(All, next);

    /// <summary>Takes each row as a link, and puts rows that lead to each other in one group, named by its first row.</summary>
    /// <remarks>
    /// Every row of the linked table is in one group. Links between groups form no loop. A link with a missing end is left out.
    /// </remarks>
    public Query<Member<N>> Collapse<N>(Func<Ref<T>, Ref<N>?> from, Func<Ref<T>, Ref<N>?> to) where N : struct =>
        Trees.Collapse(All, Store, from, to);

    /// <summary>
    /// Follows one reference per row from each of the starting rows, and gives every row passed, once each.
    /// </summary>
    public Query<Ref<T>> Follow(Func<Ref<T>, bool> from, Func<Ref<T>, Ref<T>?> next) =>
        Trees.Visit(All, from, next);

    internal override IEnumerable<Item<T>> Items() => new RangeValues<T>(All).Items();
}

/// <summary>Rows in a complete order.</summary>
public sealed class Ordered<T> : Query<T>
{
    readonly Query<T> rows;
    readonly Order<T>[] order;

    internal Ordered(Query<T> rows, Order<T>[] order) : base(rows.Store) => (this.rows, this.order) = (rows, order);

    /// <summary>Orders rows whose keys so far are equal by another key, the smallest first.</summary>
    public Ordered<T> ThenBy<K>(Func<T, K> key) => new(rows, [.. order, Order<T>.By(key, false)]);

    /// <summary>Orders rows whose keys so far are equal by another key, the largest first.</summary>
    public Ordered<T> ThenByDescending<K>(Func<T, K> key) => new(rows, [.. order, Order<T>.By(key, true)]);

    /// <summary>Selecting from ordered rows keeps their order.</summary>
    public new InOrder<R> Select<R>(Func<T, R> selector) => new(Store, Selected(selector));

    /// <summary>Gives each row its position, from zero.</summary>
    public Query<Numbered<T>> Number() => AsInOrder().Number();

    /// <inheritdoc cref="InOrder{T}.RunningTotal"/>
    public Query<Totalled<T>> RunningTotal(Func<T, long> amount) => AsInOrder().RunningTotal(amount);

    /// <inheritdoc cref="InOrder{T}.WriteBytes"/>
    public Bytes WriteBytes(Func<T, Write> row) => AsInOrder().WriteBytes(row);

    internal override IEnumerable<Item<T>> Items()
    {
        var sorted = new List<Item<T>>();
        foreach (var item in rows.Items())
        {
            Store?.Hold<T>();
            sorted.Add(item);
        }

        var keys = sorted.ConvertAll(item => Array.ConvertAll(order, o => o.Key(item.Value)));
        var positions = Enumerable.Range(0, sorted.Count).ToArray();
        Array.Sort(positions, (a, b) =>
        {
            for (var i = 0; i < order.Length; i++)
                if (order[i].Compare(keys[a][i], keys[b][i]) is var c and not 0)
                    return c;
            return 0;
        });
        return positions.Select(p => sorted[p]);
    }

    InOrder<T> AsInOrder() => new(Store, Items());
}

/// <summary>What was selected from ordered rows.</summary>
public sealed class InOrder<T> : Query<T>
{
    readonly IEnumerable<Item<T>> items;

    internal InOrder(Store? store, IEnumerable<Item<T>> items) : base(store) => this.items = items;

    /// <summary>Gives each row its position, from zero.</summary>
    public Query<Numbered<T>> Number() =>
        new Stream<Numbered<T>>(Store, items.Select((item, n) => new Item<Numbered<T>>(new(item.Value, n), item.Evidence)));

    /// <summary>Gives each row the total of the rows before it.</summary>
    public Query<Totalled<T>> RunningTotal(Func<T, long> amount)
    {
        return new Stream<Totalled<T>>(Store, Totals());

        IEnumerable<Item<Totalled<T>>> Totals()
        {
            var total = 0L;
            foreach (var item in items)
            {
                yield return new(new(item.Value, total), item.Evidence);
                total = unchecked(total + amount(item.Value));
            }
        }
    }

    /// <summary>Writes every row's bytes, one row after another.</summary>
    public Bytes WriteBytes(Func<T, Write> row) => new(items.Select(item => row(item.Value)));

    internal override IEnumerable<Item<T>> Items() => items;
}

/// <summary>The rows that share a key.</summary>
public sealed class Grouping<K, T>
{
    readonly List<T> rows;

    internal Grouping(K key, List<T> rows) => (Key, this.rows) = (key, rows);

    /// <summary>What all rows of the group have in common.</summary>
    public K Key { get; }

    /// <summary>How many rows the group has.</summary>
    public int Count() => rows.Count;

    /// <summary>The total over the rows, wrapping as .NET's arithmetic does.</summary>
    public int Sum(Func<T, int> amount) => rows.Aggregate(0, (total, row) => unchecked(total + amount(row)));

    /// <summary>The total over the rows, wrapping as .NET's arithmetic does.</summary>
    public long Sum(Func<T, long> amount) => rows.Aggregate(0L, (total, row) => unchecked(total + amount(row)));

    /// <summary>The smallest value of a row.</summary>
    public V Min<V>(Func<T, V> value) where V : notnull => rows.Select(value).Min()!;

    /// <summary>The largest value of a row.</summary>
    public V Max<V>(Func<T, V> value) where V : notnull => rows.Select(value).Max()!;

    /// <summary>Whether a condition holds for any row.</summary>
    public bool Any(Func<T, bool> condition) => rows.Exists(row => condition(row));

    /// <summary>Whether a condition holds for every row.</summary>
    public bool All(Func<T, bool> condition) => rows.TrueForAll(row => condition(row));
}

/// <summary>The facts a rule produces.</summary>
public sealed class Facts<T> where T : struct, ITable<T>
{
    readonly Query<T> rows;

    Facts(Query<T> rows) => this.rows = rows;

    /// <summary>A query is what a rule returns.</summary>
    public static implicit operator Facts<T>(Query<T> rows) => new(rows);

    internal IEnumerable<Item<T>> Items() => rows.Items();
}

/// <summary>One step of a tree: a row, the state it was given and the state it leaves.</summary>
public readonly record struct Step<T, S>(Ref<T> Row, S Before, S After) where T : struct where S : struct;

/// <summary>Where following references from a row ends, and how many were followed.</summary>
public readonly record struct Chain<T>(Ref<T> Row, Ref<T> End, int Steps) where T : struct;

/// <summary>A row, and the first row of its group.</summary>
public readonly record struct Member<T>(Ref<T> Row, Ref<T> Group) where T : struct;

/// <summary>A row and its position.</summary>
public readonly record struct Numbered<T>(T Row, int Position);

/// <summary>A row and the total of the rows before it.</summary>
public readonly record struct Totalled<T>(T Row, long Before);
