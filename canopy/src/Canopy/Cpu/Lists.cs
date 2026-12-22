namespace Canopy.Cpu;

/// <summary>Puts the rows that have one key together, in order.</summary>
static class Lists
{
    /// <param name="values">What is kept of each row, or null for its number.</param>
    /// <param name="starts">Gets where the rows of each key begin, and after the last key where they end.</param>
    /// <param name="makeMembers">Makes the array for so many rows.</param>
    public static int[] Make(int[] keys, int[]? values, int rows, int places, int[] starts, Func<int, int[]> makeMembers, Workers workers, Arrays arrays)
    {
        var parts = Math.Min(workers.PartsOf(rows), workers.Count);
        if (parts > 1 && (long)places * parts > rows) return MakeInRanges(keys, values, rows, places, starts, makeMembers, workers, arrays);
        if (parts > 1)
        {
            var own = Count(rows, places, parts, workers, arrays, i => keys[i]);
            starts[places] = Accumulate(own, places, 0, starts);
            var found = makeMembers(starts[places]);
            Place(own, rows, places, workers, arrays, i => keys[i], (i, at) => found[at] = values is null ? i : values[i]);
            return found;
        }

        Array.Clear(starts, 0, places + 1);
        for (var i = 0; i < rows; i++)
            if ((uint)keys[i] < (uint)places)
                starts[keys[i]]++;
        var total = 0;
        for (var i = 0; i <= places; i++) (starts[i], total) = (total, total + starts[i]);
        var members = makeMembers(starts[places]);
        for (var i = 0; i < rows; i++)
            if ((uint)keys[i] < (uint)places)
                members[starts[keys[i]]++] = values is null ? i : values[i];

        // Every start moved on to where the next key begins.
        for (var i = places; i > 0; i--) starts[i] = starts[i - 1];
        starts[0] = 0;
        return members;
    }

    // Each part of the rows counts its own rows of each key, so cores never wait for each other.

    static int[][] Count(int rows, int places, int parts, Workers workers, Arrays arrays, Func<int, int> keyOf)
    {
        var own = new int[parts][];
        workers.Each(parts, part =>
        {
            var count = own[part] = arrays.Rent<int>(places);
            Array.Clear(count, 0, places);
            for (var (i, end) = (From(rows, part, parts), From(rows, part + 1, parts)); i < end; i++)
                if (keyOf(i) is var key && (uint)key < (uint)places)
                    count[key]++;
        });
        return own;
    }

    static int From(int rows, int part, int parts) => (int)((long)rows * part / parts);

    /// <summary>Turns the counts into the place of the first row of each, and returns the place after all.</summary>
    static int Accumulate(int[][] own, int places, int total, Span<int> starts)
    {
        for (var i = 0; i < places; i++)
        {
            starts[i] = total;
            foreach (var count in own) (count[i], total) = (total, total + count[i]);
        }

        return total;
    }

    static void Place(int[][] own, int rows, int places, Workers workers, Arrays arrays, Func<int, int> keyOf, Action<int, int> place) => workers.Each(own.Length, part =>
    {
        var next = own[part];
        for (var (i, end) = (From(rows, part, own.Length), From(rows, part + 1, own.Length)); i < end; i++)
            if (keyOf(i) is var key && (uint)key < (uint)places)
                place(i, next[key]++);
        arrays.Return(next);
    });

    /// <summary>
    /// First puts the rows whose keys are close to each other together, and then each core has some of these ranges to
    /// itself. So all that a core works with at a time is near. A range that has far more rows than others, because many have
    /// one key, is divided among cores.
    /// </summary>
    static int[] MakeInRanges(int[] keys, int[]? values, int rows, int places, int[] starts, Func<int, int[]> makeMembers, Workers workers, Arrays arrays)
    {
        const int Most = 256;
        var shift = 0;
        while (places - 1 >> shift >= Most) shift++;
        var ranges = (places - 1 >> shift) + 1;
        var parts = workers.PartsOf(rows);
        var next = new int[parts][];
        workers.For(rows, (part, from, to) =>
        {
            var count = next[part] = new int[ranges];
            for (var i = from; i < to; i++)
                if ((uint)keys[i] < (uint)places)
                    count[keys[i] >> shift]++;
        });
        var firsts = new int[ranges + 1];
        firsts[ranges] = Accumulate(next, ranges, 0, firsts);
        var total = firsts[ranges];
        var pairs = arrays.Rent<long>(total);
        workers.For(rows, (part, from, to) =>
        {
            var at = next[part];
            for (var i = from; i < to; i++)
                if ((uint)keys[i] < (uint)places)
                    pairs[at[keys[i] >> shift]++] = (long)keys[i] << 32 | (uint)(values is null ? i : values[i]);
        });
        var members = makeMembers(total);
        starts[places] = total;
        var many = 2 * (total / workers.Count) + workers.Grain;
        workers.Each(ranges, range =>
        {
            var (from, to) = (firsts[range], firsts[range + 1]);
            if (to - from > many) return;
            var (first, end) = (range << shift, (int)Math.Min((long)(range + 1) << shift, places));
            var own = starts.AsSpan(first, end - first);
            own.Clear();
            for (var i = from; i < to; i++) own[(int)(pairs[i] >> 32) - first]++;
            var place = from;
            for (var i = 0; i < own.Length; i++) (own[i], place) = (place, place + own[i]);
            for (var i = from; i < to; i++) members[own[(int)(pairs[i] >> 32) - first]++] = (int)pairs[i];
            for (var i = own.Length - 1; i > 0; i--) own[i] = own[i - 1];
            if (own.Length > 0) own[0] = from;
        });
        for (var range = 0; range < ranges; range++)
        {
            var (from, to) = (firsts[range], firsts[range + 1]);
            if (to - from <= many) continue;
            var (first, end) = (range << shift, (int)Math.Min((long)(range + 1) << shift, places));
            var own = Count(to - from, end - first, workers.Count, workers, arrays, i => (int)(pairs[from + i] >> 32) - first);
            Accumulate(own, end - first, from, starts.AsSpan(first));
            Place(own, to - from, end - first, workers, arrays, i => (int)(pairs[from + i] >> 32) - first, (i, at) => members[at] = (int)pairs[from + i]);
        }

        arrays.Return(pairs);
        return members;
    }
}
