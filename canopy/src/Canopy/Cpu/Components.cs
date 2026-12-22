namespace Canopy.Cpu;

/// <summary>
/// Finds the groups of rows that lead to each other. Rounds on every core split the rows first: each row learns the
/// highest row that leads to it and the highest one it leads to. If both are the same, the row is in the group of that
/// one. A link between rows that learned different things joins no group and is dropped. What leads to a row that leads
/// here leads here, so long chains take few rounds. Whatever little is left is finished by one walk through it.
/// </summary>
static class Components
{
    /// <summary>The fewest links that are worth dividing among cores.</summary>
    const int WorthDividing = 1 << 16;

    const int MostRounds = 64;

    /// <summary>Gives each row the first row of its group. Links with an end that is not a row are left out.</summary>
    public static void Find(int[] from, int[] to, int links, int[] group, Workers workers)
    {
        var rows = group.Length;
        for (var i = 0; i < rows; i++) group[i] = -1;
        var (sources, targets, count) = (from, to, links);
        if (workers.Count > 1) (sources, targets, count) = Split(from, to, links, group, workers);
        Walk(sources, targets, count, group);

        // So far a group has the name of any of its rows.
        var first = new int[rows];
        Array.Fill(first, int.MaxValue);
        for (var i = rows - 1; i >= 0; i--) first[group[i]] = i;
        workers.For(rows, (_, start, end) =>
        {
            for (var i = start; i < end; i++) group[i] = first[group[i]];
        });
    }

    static (int[] From, int[] To, int Count) Split(int[] from, int[] to, int links, int[] group, Workers workers)
    {
        var rows = group.Length;
        int[] above = new int[rows], below = new int[rows];
        (int[] From, int[] To, int Count) left = (from, to, links);
        for (var rounds = 0; left.Count >= WorthDividing && rounds < MostRounds;)
        {
            var given = left;

            // Another order each time, so that no order of the rows is a bad one.
            var salt = (uint)(rounds * 2 + 1) * 0x9E3779B1u;
            workers.For(rows, (_, start, end) =>
            {
                for (var i = start; i < end; i++) above[i] = below[i] = i;
            });
            for (var isChanged = true; isChanged && rounds < MostRounds; rounds++)
            {
                var changes = 0;
                workers.For(given.Count, (_, start, end) =>
                {
                    var changed = false;
                    for (var i = start; i < end; i++)
                    {
                        var (a, b) = (given.From[i], given.To[i]);
                        if ((uint)a >= (uint)rows || (uint)b >= (uint)rows) continue;
                        changed |= Raise(ref above[b], above[a], salt) | Raise(ref below[a], below[b], salt);
                    }

                    if (changed) Volatile.Write(ref changes, 1);
                });
                workers.For(rows, (_, start, end) =>
                {
                    var changed = false;
                    for (var i = start; i < end; i++)
                    {
                        if (group[i] >= 0) continue;
                        changed |= Raise(ref above[i], Volatile.Read(ref above[Volatile.Read(ref above[i])]), salt);
                        changed |= Raise(ref below[i], Volatile.Read(ref below[Volatile.Read(ref below[i])]), salt);
                    }

                    if (changed) Volatile.Write(ref changes, 1);
                });
                isChanged = changes != 0;
                if (isChanged && rounds + 1 >= MostRounds) return left;
            }

            workers.For(rows, (_, start, end) =>
            {
                for (var i = start; i < end; i++)
                    if (group[i] < 0 && above[i] == below[i])
                        group[i] = above[i];
            });
            left = Keep(given, i =>
                (uint)given.From[i] < (uint)rows && (uint)given.To[i] < (uint)rows && group[given.From[i]] < 0 && group[given.To[i]] < 0
                && above[given.From[i]] == above[given.To[i]] && below[given.From[i]] == below[given.To[i]], workers);
        }

        return left;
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

    static (int[] From, int[] To, int Count) Keep((int[] From, int[] To, int Count) links, Func<int, bool> isKept, Workers workers)
    {
        var places = new long[workers.PartsOf(links.Count)];
        workers.For(links.Count, (part, start, end) =>
        {
            for (var i = start; i < end; i++) places[part] += isKept(i) ? 1 : 0;
        });
        var count = (int)Workers.Accumulate(places);
        var (from, to) = (new int[count], new int[count]);
        workers.For(links.Count, (part, start, end) =>
        {
            var at = places[part];
            for (var i = start; i < end; i++)
                if (isKept(i))
                    (from[at], to[at++]) = (links.From[i], links.To[i]);
        });
        return (from, to, count);
    }

    /// <summary>Tarjan's walk, over rows that have no group yet.</summary>
    static void Walk(int[] from, int[] to, int links, int[] group)
    {
        var rows = group.Length;
        var starts = new int[rows + 1];
        for (var i = 0; i < links; i++)
            if (IsLink(i))
                starts[from[i] + 1]++;
        for (var i = 0; i < rows; i++) starts[i + 1] += starts[i];
        var (next, targets) = (starts.AsSpan(0, rows).ToArray(), new int[starts[rows]]);
        for (var i = 0; i < links; i++)
            if (IsLink(i))
                targets[next[from[i]]++] = to[i];
        starts.AsSpan(0, rows).CopyTo(next);

        // When each row was met, counted from one, and the earliest open row it leads back to.
        var (met, back) = (new int[rows], new int[rows]);
        var (path, open) = (new Stack<int>(), new Stack<int>());
        var time = 0;
        for (var root = 0; root < rows; root++)
        {
            if (group[root] >= 0) continue;
            path.Push(root);
            while (path.TryPeek(out var row))
            {
                if (met[row] == 0)
                {
                    met[row] = back[row] = ++time;
                    open.Push(row);
                }

                var isDone = true;
                for (; next[row] < starts[row + 1]; next[row]++)
                {
                    var target = targets[next[row]];
                    if (group[target] >= 0) continue;
                    if (met[target] == 0)
                    {
                        path.Push(target);
                        isDone = false;
                        break;
                    }

                    back[row] = Math.Min(back[row], back[target]);
                }

                if (!isDone) continue;
                path.Pop();
                if (back[row] != met[row]) continue;
                int member;
                do group[member = open.Pop()] = row;
                while (member != row);
            }
        }

        bool IsLink(int i) => (uint)from[i] < (uint)rows && (uint)to[i] < (uint)rows && group[from[i]] < 0 && group[to[i]] < 0;
    }
}
