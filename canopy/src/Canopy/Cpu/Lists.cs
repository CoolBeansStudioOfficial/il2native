namespace Canopy.Cpu;

/// <summary>Puts the rows that have one key together.</summary>
static class Lists
{
    /// <summary>
    /// Each part counts its own rows of each key, so cores never wait for each other, and rows stay in order. With many more
    /// keys than rows for each part that takes too much memory, and rows are counted together.
    /// </summary>
    /// <param name="values">What is kept of each row, or null for its number.</param>
    /// <param name="starts">Gets where the rows of each key begin, and after the last key where they end.</param>
    /// <param name="makeMembers">Makes the array for so many rows.</param>
    public static int[] Make(int[] keys, int[]? values, int rows, int places, int[] starts, Func<int, int[]> makeMembers, bool isOrdered, Workers workers, Arrays arrays)
    {
        var parts = Math.Min(workers.PartsOf(rows), workers.Count);
        if (parts > 1 && !isOrdered && places > rows / parts) return MakeTogether(keys, values, rows, places, starts, makeMembers, workers);

        int From(int part) => (int)((long)rows * part / parts);
        var own = new int[parts][];
        workers.Each(parts, part =>
        {
            var count = own[part] = parts == 1 ? starts : arrays.Rent<int>(places + 1);
            Array.Clear(count, 0, places + 1);
            for (var i = From(part); i < From(part + 1); i++)
                if ((uint)keys[i] < (uint)places)
                    count[keys[i]]++;
        });
        var total = 0;
        for (var i = 0; i <= places; i++)
        {
            var before = total;
            foreach (var count in own) (count[i], total) = (total, total + count[i]);
            starts[i] = before;
        }

        var members = makeMembers(starts[places]);
        workers.Each(parts, part =>
        {
            var next = own[part];
            for (var i = From(part); i < From(part + 1); i++)
                if ((uint)keys[i] < (uint)places)
                    members[next[keys[i]]++] = values is null ? i : values[i];
            if (parts > 1) arrays.Return(next);
        });
        if (parts > 1) return members;

        // Every start moved on to where the next key begins.
        for (var i = places; i > 0; i--) starts[i] = starts[i - 1];
        starts[0] = 0;
        return members;
    }

    static int[] MakeTogether(int[] keys, int[]? values, int rows, int places, int[] starts, Func<int, int[]> makeMembers, Workers workers)
    {
        workers.For(places + 1, (_, from, to) => Array.Clear(starts, from, to - from));
        workers.For(rows, (_, from, to) =>
        {
            for (var i = from; i < to; i++)
                if ((uint)keys[i] < (uint)places)
                    Interlocked.Increment(ref starts[keys[i]]);
        });
        var firsts = new long[workers.PartsOf(places)];
        workers.For(places, (part, from, to) =>
        {
            for (var i = from; i < to; i++) firsts[part] += starts[i];
        });
        var total = (int)Workers.Accumulate(firsts);

        // Each row takes the last place that its key has left, so in the end a key's number is where it begins.
        workers.For(places, (part, from, to) =>
        {
            var end = (int)firsts[part];
            for (var i = from; i < to; i++) starts[i] = end += starts[i];
        });
        starts[places] = total;
        var members = makeMembers(total);
        workers.For(rows, (_, from, to) =>
        {
            for (var i = from; i < to; i++)
                if ((uint)keys[i] < (uint)places)
                    members[Interlocked.Decrement(ref starts[keys[i]])] = values is null ? i : values[i];
        });
        return members;
    }
}
