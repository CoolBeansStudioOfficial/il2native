namespace Canopy.Cpu;

/// <summary>
/// Finds the groups of rows that lead to each other. On one core that is one walk through all links. Several cores first take
/// off rows that nothing leads to or that lead nowhere, which are in no group with others. Without them the same may be so
/// of the next, and in most graphs few rows are left after that. If many are, rounds split them: each row learns the
/// highest row that leads to it and the highest one it leads to. If both are the same, the row is in the group of that
/// one. A link between rows that learned different things joins no group and is dropped. What leads to a row that leads
/// here leads here, so long chains take few rounds. Whatever little is left is finished by one walk through it.
/// </summary>
static class Components
{
    /// <summary>The fewest links that several cores split faster than one walks through them.</summary>
    const int WorthSplitting = 1 << 17;

    /// <summary>After so many rounds all cores together have taken about as long as one would to walk through the links.</summary>
    const int MostRounds = 12;

    /// <summary>Rows that have no group yet, numbered anew, and the links between them.</summary>
    /// <param name="Starts">Where the links of each row begin.</param>
    /// <param name="From">The row of each link. Only for splitting.</param>
    /// <param name="Names">What each row was at first, or null if it is still called that.</param>
    sealed record Graph(int Rows, int[] Starts, int[]? From, int[] To, int[]? Names)
    {
        public int Links => Starts[Rows];

        public int NameOf(int row) => Names is null ? row : Names[row];
    }

    /// <summary>Gives each row the first row of its group. Links with an end that is not a row are left out.</summary>
    public static void Find(int[] from, int[] to, int links, int[] group, int rows, Workers workers, Arrays arrays)
    {
        workers.For(rows, (_, start, end) => Array.Fill(group, -1, start, end - start));
        var isDivided = workers.PartsOf(links) > 1;

        // A link that does not count has no key on either side.
        var (sources, targets) = (arrays.Rent<int>(links), arrays.Rent<int>(links));
        workers.For(links, (_, start, end) =>
        {
            for (var i = start; i < end; i++)
            {
                var counts = (uint)from[i] < (uint)rows && (uint)to[i] < (uint)rows && from[i] != to[i];
                (sources[i], targets[i]) = counts ? (from[i], to[i]) : (-1, -1);
            }
        });
        var starts = arrays.Rent<int>(rows + 1);
        var graph = new Graph(rows, starts, null, Lists.Make(sources, targets, links, rows, starts, arrays.Rent<int>, workers, arrays), null);
        if (isDivided)
        {
            Peel(graph, sources, targets, links, group, workers, arrays);
            graph = Rest(graph, group, null, workers, arrays);
            for (var rounds = 0; graph.Links >= WorthSplitting && rounds < MostRounds;) graph = Split(graph, group, ref rounds, workers, arrays);
        }

        arrays.Return(sources);
        arrays.Return(targets);
        Walk(graph, group, arrays);

        // So far a group has the name of any of its rows.
        var first = arrays.Rent<int>(rows);
        workers.For(rows, (_, start, end) => Array.Fill(first, int.MaxValue, start, end - start));
        workers.For(rows, (_, start, end) =>
        {
            for (var i = start; i < end; i++)
            {
                ref var place = ref first[group[i]];
                for (var held = Volatile.Read(ref place); i < held && Interlocked.CompareExchange(ref place, i, held) is var now && now != held;) held = now;
            }
        });
        workers.For(rows, (_, start, end) =>
        {
            for (var i = start; i < end; i++) group[i] = first[group[i]];
        });
        arrays.Return(first);
    }

    /// <summary>Takes off rows that nothing leads to or that lead nowhere, one after another.</summary>
    static void Peel(Graph graph, int[] sources, int[] targets, int links, int[] group, Workers workers, Arrays arrays)
    {
        var (rows, firstOut, outs, firstIn) = (graph.Rows, graph.Starts, graph.To, arrays.Rent<int>(graph.Rows + 1));
        var ins = Lists.Make(targets, sources, links, rows, firstIn, arrays.Rent<int>, workers, arrays);
        var (outLeft, inLeft) = (arrays.Rent<int>(rows), arrays.Rent<int>(rows));
        workers.For(rows, (_, start, end) =>
        {
            for (var i = start; i < end; i++) (outLeft[i], inLeft[i]) = (firstOut[i + 1] - firstOut[i], firstIn[i + 1] - firstIn[i]);
        });
        workers.For(rows, (_, start, end) =>
        {
            var open = new Stack<int>();
            for (var i = start; i < end; i++)
            {
                if (firstOut[i + 1] == firstOut[i] || firstIn[i + 1] == firstIn[i]) Take(i);
                while (open.TryPop(out var row))
                {
                    for (var j = firstOut[row]; j < firstOut[row + 1]; j++)
                        if (Interlocked.Decrement(ref inLeft[outs[j]]) == 0)
                            Take(outs[j]);
                    for (var j = firstIn[row]; j < firstIn[row + 1]; j++)
                        if (Interlocked.Decrement(ref outLeft[ins[j]]) == 0)
                            Take(ins[j]);
                }
            }

            void Take(int row)
            {
                if (Volatile.Read(ref group[row]) < 0 && Interlocked.CompareExchange(ref group[row], row, -1) == -1) open.Push(row);
            }
        });
        foreach (var array in new[] { firstIn, ins, outLeft, inLeft }) arrays.Return(array);
    }

    /// <summary>The rows without a group, and the links between them that may still join some.</summary>
    static Graph Rest(Graph graph, int[] group, Func<int, int, bool>? isKept, Workers workers, Arrays arrays)
    {
        var numbers = arrays.Rent<int>(graph.Rows);
        bool IsOpen(int row) => group[graph.NameOf(row)] < 0;
        bool IsLeft(int row, int link) => graph.To[link] is var to && IsOpen(to) && (isKept is null || isKept(row, to));
        var (rows, links) = (new long[workers.PartsOf(graph.Rows)], new long[workers.PartsOf(graph.Rows)]);
        workers.For(graph.Rows, (part, start, end) =>
        {
            var (open, left) = (0L, 0L);
            for (var i = start; i < end; i++)
            {
                if (!IsOpen(i)) continue;
                open++;
                for (var j = graph.Starts[i]; j < graph.Starts[i + 1]; j++) left += IsLeft(i, j) ? 1 : 0;
            }

            (rows[part], links[part]) = (open, left);
        });
        var (count, total) = ((int)Workers.Accumulate(rows), (int)Workers.Accumulate(links));
        workers.For(graph.Rows, (part, start, end) =>
        {
            var at = (int)rows[part];
            for (var i = start; i < end; i++) numbers[i] = IsOpen(i) ? at++ : -1;
        });
        var (starts, from, to, names) = (arrays.Rent<int>(count + 1), arrays.Rent<int>(total), arrays.Rent<int>(total), arrays.Rent<int>(count));
        starts[count] = total;
        workers.For(graph.Rows, (part, start, end) =>
        {
            var at = (int)links[part];
            for (var i = start; i < end; i++)
            {
                var row = numbers[i];
                if (row < 0) continue;
                (starts[row], names[row]) = (at, graph.NameOf(i));
                for (var j = graph.Starts[i]; j < graph.Starts[i + 1]; j++)
                    if (IsLeft(i, j))
                        (from[at], to[at++]) = (row, numbers[graph.To[j]]);
            }
        });
        Return(graph, arrays);
        arrays.Return(numbers);
        return new(count, starts, from, to, names);
    }

    static void Return(Graph graph, Arrays arrays)
    {
        foreach (var array in new[] { graph.Starts, graph.From, graph.To, graph.Names })
            if (array is not null)
                arrays.Return(array);
    }

    static Graph Split(Graph graph, int[] group, ref int rounds, Workers workers, Arrays arrays)
    {
        var (above, below) = (arrays.Rent<int>(graph.Rows), arrays.Rent<int>(graph.Rows));

        // Another order each time, so that no order of the rows is a bad one.
        var salt = (uint)(rounds * 2 + 1) * 0x9E3779B1u;
        workers.For(graph.Rows, (_, start, end) =>
        {
            for (var i = start; i < end; i++) above[i] = below[i] = i;
        });
        for (var isChanged = true; isChanged; rounds++)
        {
            // What has been learned so far is not all there is to learn, so it says nothing.
            if (rounds >= MostRounds) return graph;
            var changes = 0;
            workers.For(graph.Links, (_, start, end) =>
            {
                var changed = false;
                for (var i = start; i < end; i++)
                {
                    var (a, b) = (graph.From![i], graph.To[i]);
                    changed |= Raise(ref above[b], above[a], salt) | Raise(ref below[a], below[b], salt);
                }

                if (changed) Volatile.Write(ref changes, 1);
            });
            workers.For(graph.Rows, (_, start, end) =>
            {
                var changed = false;
                for (var i = start; i < end; i++)
                {
                    changed |= Raise(ref above[i], Volatile.Read(ref above[Volatile.Read(ref above[i])]), salt);
                    changed |= Raise(ref below[i], Volatile.Read(ref below[Volatile.Read(ref below[i])]), salt);
                }

                if (changed) Volatile.Write(ref changes, 1);
            });
            isChanged = changes != 0;
        }

        workers.For(graph.Rows, (_, start, end) =>
        {
            for (var i = start; i < end; i++)
                if (above[i] == below[i])
                    group[graph.NameOf(i)] = graph.NameOf(above[i]);
        });
        var rest = Rest(graph, group, (a, b) => above[a] == above[b] && below[a] == below[b], workers, arrays);
        arrays.Return(above);
        arrays.Return(below);
        return rest;
    }

    /// <summary>Replaces a row by one that is higher in the order of this round.</summary>
    static bool Raise(ref int place, int row, uint salt)
    {
        while (true)
        {
            var held = Volatile.Read(ref place);
            if (held == row || Height(row, salt) <= Height(held, salt)) return false;
            if (Interlocked.CompareExchange(ref place, row, held) == held) return true;
        }
    }

    /// <summary>A number of its own for each row, in an order that looks random.</summary>
    static uint Height(int row, uint salt)
    {
        var mixed = ((uint)row ^ salt) * 0x85EBCA6Bu;
        return (mixed ^ (mixed >> 15)) * 0xC2B2AE35u;
    }

    /// <summary>Tarjan's walk.</summary>
    static void Walk(Graph graph, int[] group, Arrays arrays)
    {
        var (rows, starts, targets) = (graph.Rows, graph.Starts, graph.To);

        // When each row was met, counted from one, and the earliest open row it leads back to. That is zero once it has a group.
        var (next, met, back) = (arrays.Rent<int>(rows), arrays.Rent<int>(rows), arrays.Rent<int>(rows));
        starts.AsSpan(0, rows).CopyTo(next);
        Array.Clear(met, 0, rows);
        var (path, open) = (new Stack<int>(), new Stack<int>());
        var time = 0;
        for (var root = 0; root < rows; root++)
        {
            if (met[root] != 0 || group[graph.NameOf(root)] >= 0) continue;
            path.Push(root);
            while (path.TryPeek(out var row))
            {
                if (met[row] == 0)
                {
                    met[row] = back[row] = ++time;
                    open.Push(row);
                }

                var isDone = true;
                var (at, end, earliest) = (next[row], starts[row + 1], back[row]);
                for (; at < end; at++)
                {
                    var target = targets[at];
                    if (met[target] == 0)
                    {
                        path.Push(target);
                        isDone = false;
                        break;
                    }

                    if (back[target] != 0) earliest = Math.Min(earliest, back[target]);
                }

                (next[row], back[row]) = (at, earliest);
                if (!isDone) continue;
                path.Pop();
                if (earliest != met[row]) continue;
                int member;
                do (group[graph.NameOf(member = open.Pop())], back[member]) = (graph.NameOf(row), 0);
                while (member != row);
            }
        }

        foreach (var array in new[] { next, met, back }) arrays.Return(array);
        Return(graph, arrays);
    }
}
