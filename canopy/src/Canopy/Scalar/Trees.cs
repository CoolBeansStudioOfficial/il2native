namespace Canopy.Scalar;

/// <summary>
/// The plain versions of the tree commands: one row after another. They give the results that the parallel versions
/// must give.
/// </summary>
static class Trees
{
    public static Query<Step<T, S>> Sequence<T, S>(
        IEnumerable<Range<T>> ranges, Store? store, S start, Func<Ref<T>, S, S> step)
        where T : struct where S : struct
    {
        return new Stream<Step<T, S>>(store, Steps());

        IEnumerable<Item<Step<T, S>>> Steps()
        {
            foreach (var range in ranges)
            {
                var state = start;
                for (var i = 0; i < range.Count; i++)
                {
                    var result = Apply(new Ref<T>(range.Store!, range.Start + i), state, step);
                    state = result.Value.After;
                    yield return result;
                }
            }
        }
    }

    public static Query<Step<T, S>> Up<T, S>(
        Range<T> rows, Func<Ref<T>, Ref<T>?> parent, S start, Func<S, S, S> combine, Func<Ref<T>, S, S> step)
        where T : struct where S : struct
    {
        return new Stream<Step<T, S>>(rows.Store, Steps());

        IEnumerable<Item<Step<T, S>>> Steps()
        {
            var results = new Item<Step<T, S>>[rows.Count];
            var children = Children(rows, parent);
            var order = ParentsFirst(rows, parent, children);
            for (var i = order.Count - 1; i >= 0; i--)
            {
                var state = start;
                foreach (var child in children[order[i]]) state = combine(state, results[child].Value.After);
                results[order[i]] = Apply(new Ref<T>(rows.Store!, order[i]), state, step);
            }

            return results;
        }
    }

    public static Query<Step<T, S>> Down<T, S>(
        Range<T> rows, Func<Ref<T>, Ref<T>?> parent, S start, Func<Ref<T>, S, S> step)
        where T : struct where S : struct
    {
        return new Stream<Step<T, S>>(rows.Store, Steps());

        IEnumerable<Item<Step<T, S>>> Steps()
        {
            var results = new Item<Step<T, S>>[rows.Count];
            foreach (var i in ParentsFirst(rows, parent, Children(rows, parent)))
            {
                var row = new Ref<T>(rows.Store!, i);
                results[i] = Apply(row, parent(row) is { } above ? results[above.Index].Value.After : start, step);
            }

            return results;
        }
    }

    public static Query<Chain<T>> Follow<T>(Range<T> rows, Func<Ref<T>, Ref<T>?> next) where T : struct
    {
        return new Stream<Chain<T>>(rows.Store, Chains());

        IEnumerable<Item<Chain<T>>> Chains()
        {
            var ends = new (int End, int Steps)[rows.Count];
            foreach (var i in ParentsFirst(rows, next, Children(rows, next)))
            {
                var row = new Ref<T>(rows.Store!, i);
                ends[i] = next(row) is { } following ? (ends[following.Index].End, ends[following.Index].Steps + 1) : (i, 0);
            }

            for (var i = 0; i < ends.Length; i++)
                yield return new(
                    new(new(rows.Store!, i), new(rows.Store!, ends[i].End), ends[i].Steps),
                    Evidence.Of(rows.Store!, rows.Store!.Rows<T>(), i));
        }
    }

    public static Query<Ref<T>> Visit<T>(Range<T> rows, Func<Ref<T>, bool> from, Func<Ref<T>, Ref<T>?> next)
        where T : struct
    {
        return new Stream<Ref<T>>(rows.Store, Visited());

        IEnumerable<Item<Ref<T>>> Visited()
        {
            // The walk that first reached each row, counted from one.
            var walks = new int[rows.Count];
            for (var i = 0; i < rows.Count; i++)
            {
                if (!from(new(rows.Store!, i))) continue;
                Ref<T>? row = new(rows.Store!, i);
                for (; row is { } here && walks[here.Index] == 0; row = next(here)) walks[here.Index] = i + 1;
                if (row is { } met && walks[met.Index] == i + 1) throw Loop<T>();
            }

            for (var i = 0; i < rows.Count; i++)
                if (walks[i] != 0)
                    yield return new(new(rows.Store!, i), Evidence.Of(rows.Store!, rows.Store!.Rows<T>(), i));
        }
    }

    public static Query<Member<N>> Collapse<T, N>(Range<T> links, Store? store, Func<Ref<T>, Ref<N>?> from, Func<Ref<T>, Ref<N>?> to)
        where T : struct where N : struct
    {
        return new Stream<Member<N>>(store, Members());

        IEnumerable<Item<Member<N>>> Members()
        {
            var rows = store!.Rows<N>();
            var (targets, sources) = (new List<int>[rows.Count], new List<int>[rows.Count]);
            for (var i = 0; i < rows.Count; i++) (targets[i], sources[i]) = ([], []);
            for (var i = 0; i < links.Count; i++)
            {
                var link = new Ref<T>(store, links.Start + i);
                if (from(link) is not { } source || to(link) is not { } target) continue;
                targets[source.Index].Add(target.Index);
                sources[target.Index].Add(source.Index);
            }

            // Rows in the order in which a walk along the links leaves them. Walking back in the opposite order then stays
            // within one group at a time.
            var order = new List<int>();
            var isSeen = new bool[rows.Count];
            for (var root = 0; root < rows.Count; root++)
            {
                if (isSeen[root]) continue;
                isSeen[root] = true;
                var path = new Stack<(int Row, int Next)>([(root, 0)]);
                while (path.TryPop(out var at))
                {
                    if (at.Next == targets[at.Row].Count)
                    {
                        order.Add(at.Row);
                        continue;
                    }

                    path.Push((at.Row, at.Next + 1));
                    var target = targets[at.Row][at.Next];
                    if (isSeen[target]) continue;
                    isSeen[target] = true;
                    path.Push((target, 0));
                }
            }

            var groups = new int[rows.Count];
            Array.Fill(groups, -1);
            for (var i = order.Count - 1; i >= 0; i--)
            {
                if (groups[order[i]] >= 0) continue;
                var members = new List<int> { order[i] };
                groups[order[i]] = order[i];
                for (var j = 0; j < members.Count; j++)
                    foreach (var source in sources[members[j]].Where(s => groups[s] < 0))
                    {
                        groups[source] = order[i];
                        members.Add(source);
                    }

                var first = members.Min();
                foreach (var member in members) groups[member] = first;
            }

            for (var i = 0; i < groups.Length; i++)
                yield return new(new(new(store, i), new(store, groups[i])), Evidence.Of(store, rows, i));
        }
    }

    static Item<Step<T, S>> Apply<T, S>(Ref<T> row, S before, Func<Ref<T>, S, S> step)
        where T : struct where S : struct
    {
        var store = row.Store;
        var item = new Item<Ref<T>>(row, Evidence.Of(store, store.Rows<T>(), row.Index));
        return Evidence.Observe(store, item, r => new Step<T, S>(r, before, step(r, before)));
    }

    static List<int>[] Children<T>(Range<T> rows, Func<Ref<T>, Ref<T>?> parent) where T : struct
    {
        var children = new List<int>[rows.Count];
        for (var i = 0; i < children.Length; i++) children[i] = [];
        for (var i = 0; i < children.Length; i++)
            if (parent(new(rows.Store!, i)) is { } above)
                children[above.Index].Add(i);
        return children;
    }

    static List<int> ParentsFirst<T>(Range<T> rows, Func<Ref<T>, Ref<T>?> parent, List<int>[] children)
        where T : struct
    {
        var order = new List<int>(rows.Count);
        for (var i = 0; i < rows.Count; i++)
            if (parent(new(rows.Store!, i)) is null)
                order.Add(i);
        for (var i = 0; i < order.Count; i++) order.AddRange(children[order[i]]);
        return order.Count == rows.Count ? order : throw Loop<T>();
    }

    static RunStopped Loop<T>() =>
        new(RunStatus.Defect, $"References between rows of {typeof(T).Name} form a loop.");
}
