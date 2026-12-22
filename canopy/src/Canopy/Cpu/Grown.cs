using System.Numerics;
using Canopy.Parallel;
using Canopy.Scalar;

namespace Canopy.Cpu;

/// <summary>
/// The table of a fact while a repeat produces it. Rows are only added, so each keeps its number. Candidates are divided
/// among cores by their key, so no two cores ever look at the same fact. What number a row gets depends on that, and so
/// means nothing: the repeat's end gives every table its order.
/// </summary>
sealed class Grown(Merge first, CpuColumns columns, int[] counts, Workers workers, Func<int, int, Array> make)
{
    /// <summary>The fewest candidates that are worth dividing among cores.</summary>
    const int WorthDividing = 1 << 13;

    /// <summary>What one core did in one round.</summary>
    sealed class Share
    {
        /// <summary>The candidates that became rows.</summary>
        public List<int> Added { get; } = [];

        /// <summary>The rows that got a better value, and the candidate that has it.</summary>
        public Dictionary<int, int> Better { get; } = [];

        // For facts that are found by the words of their key, or for sets of their key and member: a hash table of its own.
        public int[] Slots = [];
        public int[][] Words = [];
        public int[] Numbers = [];
        public int Count;

        /// <summary>How many of its rows had numbers before this round.</summary>
        public int Before;

        // For sets with a limit: the first row of each set by its key, and how large the set is, or -1 if it is unknown.
        public int[] SetSlots = [];
        public int[] Sizes = [];
        public int Sets;
    }

    // Several commands may merge into one table. They differ only in where the candidates are.
    Merge merge = first;
    readonly bool isSet = first.Combine == GrownCombine.Union;
    readonly bool isDirect = first.KeyRows >= 0;
    readonly int identity = first.Combine == GrownCombine.Union ? first.KeyWords + first.ValueWords : first.KeyWords;
    readonly int all = first.KeyWords + first.ValueWords;
    readonly Share[] shares = [.. Enumerable.Range(0, workers.Count).Select(_ => new Share())];

    /// <summary>For facts found by a row: the words of their values.</summary>
    readonly int[][] values = new int[first.ValueWords][];
    int[] placed = [];
    int[] room = [];
    int poolUsed;
    int[][] given = [];
    int[] keys = [];

    static uint Mix(uint hash, int word) => BitOperations.RotateLeft(hash ^ ((uint)word * 0xCC9E2D51u), 15) * 0x1B873593u + 0xE6546B64u;

    static uint HashOf(int[][] words, int row, int count)
    {
        var hash = 17u;
        for (var w = 0; w < count; w++) hash = Mix(hash, words[w][row]);
        return (hash ^ (hash >> 16)) * 0x85EBCA6Bu;
    }

    int ShareOf(uint keyHash) => (int)(((ulong)keyHash * (uint)shares.Length) >> 32);

    /// <summary>Combines candidates with what is known, and gives what is new its columns.</summary>
    public void Add(Merge now)
    {
        merge = now;
        if (isDirect && !isSet && merge.ValueWords == 0 && merge.Nesting == 0 && workers.PartsOf(counts[merge.Rows]) > 1)
        {
            AddTogether();
            return;
        }

        var (candidates, before) = (counts[merge.Rows], counts[merge.KnownRows]);
        given = [.. merge.Words.Select(columns.Narrow)];
        keys = isDirect ? columns.Narrow(merge.From[0]) : [];
        CheckNesting(candidates);
        Cover();

        // Each core goes over all candidates and takes its own. A few are looked at by one core.
        var isPlain = isDirect && !isSet && values.Length == 0 && candidates < WorthDividing;
        var owners = shares.Length == 1 || isPlain ? [] : new int[candidates];
        if (owners.Length > 0)
            workers.For(candidates, (_, from, to) =>
            {
                for (var i = from; i < to; i++) owners[i] = ShareOf(HashOf(given, i, merge.KeyWords));
            });
        foreach (var share in shares)
        {
            share.Added.Clear();
            share.Better.Clear();
            share.Before = share.Count;
        }

        if (isDirect && !isSet && values.Length == 0 && (shares.Length == 1 || candidates < WorthDividing))
        {
            // Only whether the fact is there matters, so one core needs no more than a look at each.
            var (index, added) = (columns.Narrow(merge.Index), shares[0].Added);
            for (var i = 0; i < candidates; i++)
            {
                ref var place = ref index[keys[i]];
                if (place != -1) continue;
                added.Add(i);
                place = -1 - added.Count;
            }
        }
        else if (shares.Length == 1 || candidates < WorthDividing)
            for (var i = 0; i < candidates; i++) Look(shares[shares.Length == 1 ? 0 : owners[i]], i);
        else
            workers.Each(shares.Length, s =>
            {
                for (var i = 0; i < candidates; i++)
                    if (owners[i] == s)
                        Look(shares[s], i);
            });

        var firsts = new int[shares.Length + 1];
        firsts[0] = before;
        for (var s = 0; s < shares.Length; s++) firsts[s + 1] = checked(firsts[s] + shares[s].Added.Count);
        var after = counts[merge.KnownRows] = firsts[^1];
        for (var c = 0; c < merge.Known.Length; c++) Grow(merge.Known[c], before, after);
        if (isDirect && !isSet)
            for (var w = 0; w < values.Length; w++)
                if (values[w] is null || values[w].Length < after)
                    Array.Resize(ref values[w], Math.Max(after, 2 * (values[w]?.Length ?? 8)));
        if (after - before < WorthDividing)
            for (var s = 0; s < shares.Length; s++) Store(shares[s], firsts[s]);
        else
            workers.Each(shares.Length, s => Store(shares[s], firsts[s]));

        Report(before, after);
        if (merge.First >= 0) Pool(before, after);
    }

    /// <summary>
    /// Adds facts that only say that something is so of a row. Whichever core claims a row first adds it, so cores need
    /// nothing else from each other.
    /// </summary>
    void AddTogether()
    {
        var (candidates, before) = (counts[merge.Rows], counts[merge.KnownRows]);
        keys = columns.Narrow(merge.From[0]);
        Cover();
        var index = columns.Narrow(merge.Index);
        var parts = workers.PartsOf(candidates);
        var claimed = new int[parts][];
        var places = new long[parts];
        workers.For(candidates, (part, from, to) =>
        {
            var (own, count) = (new int[to - from], 0);
            for (var i = from; i < to; i++)
            {
                ref var place = ref index[keys[i]];
                if (place == -1 && Interlocked.CompareExchange(ref place, -2, -1) == -1) own[count++] = keys[i];
            }

            (claimed[part], places[part]) = (own, count);
        });
        var sizes = places.ToArray();
        var after = counts[merge.KnownRows] = checked(before + (int)Workers.Accumulate(places));
        Grow(merge.Known[0], before, after);
        var (known, isNew, changed) = (columns.Narrow(merge.Known[0]), (int[])(columns[merge.New] = make(merge.New, after - before)), (int[])(columns[merge.Changed] = make(merge.Changed, after - before)));
        workers.Each(parts, part =>
        {
            for (var k = 0; k < sizes[part]; k++)
            {
                var (at, row) = ((int)places[part] + k, claimed[part][k]);
                (known[before + at], isNew[at], changed[at], index[row]) = (row, before + at, row, before + at);
            }
        });
        counts[merge.NewRows] = counts[merge.ChangedRows] = after - before;
    }

    void CheckNesting(int candidates)
    {
        if (merge.Nesting == 0) return;
        var depths = columns.Narrow(merge.From[^1]);
        for (var i = 0; i < candidates; i++)
            if (depths[i] > merge.Nesting)
                throw new RunStopped(RunStatus.Defect, merge.TooDeep);
    }

    /// <summary>Decides whether a candidate says something new.</summary>
    void Look(Share share, int i)
    {
        if (isDirect && !isSet)
        {
            // Below -1 is a row that was added in this round, and has no number yet.
            ref var place = ref columns.Narrow(merge.Index)[keys[i]];
            if (place == -1)
            {
                share.Added.Add(i);
                place = -1 - share.Added.Count;
            }
            else if (values.Length > 0)
            {
                if (place < -1)
                {
                    if (IsBetter(given, share.Added[-2 - place], merge.KeyWords, i)) share.Added[-2 - place] = i;
                }
                else if (share.Better.TryGetValue(place, out var better) ? IsBetter(given, better, merge.KeyWords, i) : IsBetter(values, place, 0, i))
                {
                    share.Better[place] = i;
                }
            }

            return;
        }

        if (isSet && merge.Limit > 0 && IsUnknown(share, i)) return;
        if (2 * (share.Count + 1) > share.Slots.Length) Rehash(share);
        var at = HashOf(given, i, identity) & (uint)(share.Slots.Length - 1);
        for (; share.Slots[at] >= 0; at = (at + 1) & (uint)(share.Slots.Length - 1))
        {
            var held = share.Slots[at];
            if (!IsSame(share.Words, held, i, identity)) continue;
            if (isSet || merge.ValueWords == 0 || !IsBetter(share.Words, held, merge.KeyWords, i)) return;
            for (var w = merge.KeyWords; w < all; w++) share.Words[w][held] = given[w][i];
            if (held < share.Before) share.Better[share.Numbers[held]] = i;
            else share.Added[held - share.Before] = i;
            return;
        }

        share.Slots[at] = share.Count;
        for (var w = 0; w < all; w++) share.Words[w][share.Count] = given[w][i];
        share.Count++;
        share.Added.Add(i);
        if (isSet && merge.Limit > 0) Enlarge(share, i);
    }

    bool IsSame(int[][] words, int row, int candidate, int count)
    {
        for (var w = 0; w < count; w++)
            if (words[w][row] != given[w][candidate])
                return false;
        return true;
    }

    /// <summary>Whether a candidate's value replaces one that is held. The words of a value order it.</summary>
    bool IsBetter(int[][] held, int row, int firstWord, int candidate)
    {
        for (var w = merge.KeyWords; w < all; w++)
        {
            var order = ((uint)given[w][candidate]).CompareTo((uint)held[firstWord + w - merge.KeyWords][row]);
            if (order == 0) continue;
            return merge.Combine == GrownCombine.Only ? throw new RunStopped(RunStatus.Defect, merge.Problem) : order > 0 == (merge.Combine == GrownCombine.Largest);
        }

        return false;
    }

    void Rehash(Share share)
    {
        var size = Math.Max(16, 2 * share.Slots.Length);
        if (share.Words.Length == 0) share.Words = new int[all][];
        for (var w = 0; w < all; w++) Array.Resize(ref share.Words[w], size);
        Array.Resize(ref share.Numbers, size);
        share.Slots = Slots(size, share.Count, row => HashOf(share.Words, row, identity), row => row);
    }

    static int[] Slots(int size, int count, Func<int, uint> hashOf, Func<int, int> valueOf)
    {
        var slots = new int[size];
        Array.Fill(slots, -1);
        for (var i = 0; i < count; i++)
        {
            var at = hashOf(i) & (uint)(size - 1);
            while (slots[at] >= 0) at = (at + 1) & (uint)(size - 1);
            slots[at] = valueOf(i);
        }

        return slots;
    }

    // Sets with a limit. One whose key is a row has its size in a column, and others in the core's own table.

    bool IsUnknown(Share share, int i) => isDirect ? columns.Narrow(merge.Count)[keys[i]] < 0 : SetOf(share, i) is >= 0 and var set && share.Sizes[set] < 0;

    int SetOf(Share share, int i)
    {
        if (share.SetSlots.Length == 0) return -1;
        for (var at = HashOf(given, i, merge.KeyWords) & (uint)(share.SetSlots.Length - 1); share.SetSlots[at] >= 0; at = (at + 1) & (uint)(share.SetSlots.Length - 1))
            if (IsSame(share.Words, share.SetSlots[at], i, merge.KeyWords))
                return share.SetSlots[at];
        return -1;
    }

    /// <summary>Counts the member that was added last. One more than the limit makes the set unknown.</summary>
    void Enlarge(Share share, int i)
    {
        if (isDirect)
        {
            ref var size = ref columns.Narrow(merge.Count)[keys[i]];
            size = size == merge.Limit ? -1 : size + 1;
            return;
        }

        if (share.Sizes.Length < share.Numbers.Length) Array.Resize(ref share.Sizes, share.Numbers.Length);
        var set = SetOf(share, i);
        if (set < 0)
        {
            set = share.Count - 1;
            share.Sizes[set] = 0;
            if (2 * (share.Sets + 1) > share.SetSlots.Length)
            {
                var held = share.SetSlots.Where(s => s >= 0).ToArray();
                share.SetSlots = Slots(Math.Max(16, 2 * share.SetSlots.Length), held.Length, s => HashOf(share.Words, held[s], merge.KeyWords), s => held[s]);
            }

            var at = HashOf(given, i, merge.KeyWords) & (uint)(share.SetSlots.Length - 1);
            while (share.SetSlots[at] >= 0) at = (at + 1) & (uint)(share.SetSlots.Length - 1);
            share.SetSlots[at] = set;
            share.Sets++;
        }

        share.Sizes[set] = share.Sizes[set] == merge.Limit ? -1 : share.Sizes[set] + 1;
    }

    /// <summary>Gives new rows their numbers, and puts new and better rows into the columns.</summary>
    void Store(Share share, int first)
    {
        for (var k = 0; k < share.Added.Count; k++)
        {
            if (!isDirect || isSet) share.Numbers[share.Before + k] = first + k;
            else columns.Narrow(merge.Index)[keys[share.Added[k]]] = first + k;
        }

        for (var c = 0; c < merge.Known.Length; c++)
        {
            if (columns[merge.Known[c]] is int[] narrow) Put(columns.Narrow(merge.From[c]), narrow);
            else Put(columns.Wide(merge.From[c]), columns.Wide(merge.Known[c]));
        }

        if (isDirect && !isSet)
            for (var w = 0; w < values.Length; w++) Put(given[merge.KeyWords + w], values[w]);

        void Put<T>(T[] from, T[] to)
        {
            for (var k = 0; k < share.Added.Count; k++) to[first + k] = from[share.Added[k]];
            foreach (var (row, candidate) in share.Better) to[row] = from[candidate];
        }
    }

    /// <summary>Says which rows are new or better, and which rows of another table they are about.</summary>
    void Report(int before, int after)
    {
        var added = after - before;
        var isNew = (int[])(columns[merge.New] = make(merge.New, added + shares.Sum(s => s.Better.Count)));
        for (var i = 0; i < added; i++) isNew[i] = before + i;
        foreach (var share in shares)
            foreach (var row in share.Better.Keys) isNew[added++] = row;
        counts[merge.NewRows] = isNew.Length;
        if (merge.Changed < 0) return;

        // Several members may have joined one set.
        var about = columns.Narrow(merge.Known[0]);
        var changed = new int[isNew.Length];
        for (var i = 0; i < changed.Length; i++) changed[i] = about[isNew[i]];
        if (isSet)
        {
            Array.Sort(changed);
            var different = 0;
            for (var i = 0; i < changed.Length; i++)
                if (i == 0 || changed[i] != changed[i - 1])
                    changed[different++] = changed[i];
            Array.Resize(ref changed, different);
        }

        changed.CopyTo((int[])(columns[merge.Changed] = make(merge.Changed, changed.Length)), 0);
        counts[merge.ChangedRows] = changed.Length;
    }

    /// <summary>Whether a set has a member, by the words of its key and of the member.</summary>
    public bool Has(ReadOnlySpan<int> words)
    {
        var hash = 17u;
        var share = shares[0];
        for (var w = 0; w < words.Length; w++)
        {
            hash = Mix(hash, words[w]);
            if (w == merge.KeyWords - 1) share = shares[ShareOf((hash ^ (hash >> 16)) * 0x85EBCA6Bu)];
        }

        if (share.Slots.Length == 0) return false;
        for (var at = (hash ^ (hash >> 16)) * 0x85EBCA6Bu & (uint)(share.Slots.Length - 1); share.Slots[at] >= 0; at = (at + 1) & (uint)(share.Slots.Length - 1))
        {
            var w = 0;
            while (w < words.Length && share.Words[w][share.Slots[at]] == words[w]) w++;
            if (w == words.Length) return true;
        }

        return false;
    }

    /// <summary>Makes a column long enough. It holds more rows than there are, so that adding a few stays cheap.</summary>
    void Grow(int column, int before, int after)
    {
        var held = columns[column];
        if (held is not null && held.Length >= after) return;
        var larger = make(column, Math.Max(after, 2 * (held?.Length ?? 8)));
        if (held is not null) Array.Copy(held, larger, before);
        columns[column] = larger;
    }

    /// <summary>Gives every row that the fact may be about a place in what finds it. A repeat may have made more such rows.</summary>
    public void Cover()
    {
        if (!isDirect) return;
        var rows = counts[merge.KeyRows];
        Cover(merge.Index, -1);
        Cover(merge.First, 0);
        Cover(merge.Count, 0);

        void Cover(int column, int value)
        {
            if (column < 0) return;
            var before = columns[column]?.Length ?? 0;
            if (before >= Math.Max(rows, 1)) return;
            Grow(column, before, rows);
            var larger = columns.Narrow(column);
            Array.Fill(larger, value, before, larger.Length - before);
        }
    }

    /// <summary>Keeps the members of each set next to each other, by moving a set that has outgrown its place.</summary>
    void Pool(int before, int after)
    {
        var (about, firsts) = (columns.Narrow(merge.Known[0]), columns.Narrow(merge.First));
        if (placed.Length < firsts.Length)
        {
            Array.Resize(ref placed, firsts.Length);
            Array.Resize(ref room, firsts.Length);
        }

        foreach (var member in merge.Members.Append(merge.Owners)) Grow(member, poolUsed, Math.Max(poolUsed, 1));
        var from = merge.Members.Select((_, i) => columns[merge.Known[merge.MemberAt + i]]!).ToArray();
        for (var row = before; row < after; row++)
        {
            var set = about[row];
            if (placed[set] == room[set])
            {
                var larger = Math.Max(2, 2 * room[set]);
                foreach (var member in merge.Members)
                {
                    Grow(member, poolUsed, poolUsed + larger);
                    Array.Copy(columns[member]!, firsts[set], columns[member]!, poolUsed, placed[set]);
                }

                Grow(merge.Owners, poolUsed, poolUsed + larger);
                Array.Fill(columns.Narrow(merge.Owners), set, poolUsed, larger);
                (firsts[set], room[set]) = (poolUsed, larger);
                poolUsed += larger;
            }

            for (var c = 0; c < from.Length; c++) Array.Copy(from[c], row, columns[merge.Members[c]]!, firsts[set] + placed[set], 1);
            placed[set]++;
        }

        if (merge.Limit > 0) return;
        var sizes = columns.Narrow(merge.Count);
        for (var row = before; row < after; row++) sizes[about[row]] = placed[about[row]];
    }
}
