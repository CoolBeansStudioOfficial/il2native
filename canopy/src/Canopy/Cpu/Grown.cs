using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics.X86;
using Canopy.Parallel;
using Canopy.Scalar;

namespace Canopy.Cpu;

/// <summary>What kernels ask of a fact while a repeat produces it.</summary>
abstract class GrownTable
{
    /// <summary>Whether a set has a member, by the words of its key and of the member.</summary>
    public abstract bool Has(ReadOnlySpan<int> looked);
}

/// <summary>
/// The table of a fact while a repeat produces it. Rows are only added, so each keeps its number. What finds a fact, by
/// the row it is about or by a hash of its words, holds the number of its row. On several cores it holds the best candidate
/// for the fact as long as a round has not ended. Cores claim these places from each other, so each candidate is looked at
/// once however many cores there are. Which number a row gets depends on that, and means nothing: the repeat's end gives
/// every table its order.
/// </summary>
sealed partial class Grown(Merge start, CpuColumns columns, int[] counts, Workers workers, Arrays arrays, Func<int, int, Array> make) : GrownTable
{
    /// <summary>What a place holds that nothing is known of. Below it is a candidate.</summary>
    const int Nothing = -1;

    /// <summary>How many candidates are hashed before the first of them is looked for, so that memory can bring all their places at once.</summary>
    const int AtOnce = 64;

    /// <summary>For how many more facts there is room at first.</summary>
    int FewRows => workers.Bounds.GrownRows;

    /// <summary>The most slots there can be. More would not fit in an array.</summary>
    const int MostSlots = 1 << 30;

    // Several commands may merge into one table. They differ only in where the candidates are.
    Merge merge = start;

    /// <summary>The command that made the table. Claimed rows get their words from the kernel that made its candidates'.</summary>
    readonly Merge first = start;
    readonly bool isSet = start.Combine == GrownCombine.Union;
    readonly bool isDirect = start.KeyRows >= 0;
    readonly bool isValued = start.Combine != GrownCombine.Union && start.ValueWords > 0;
    readonly int all = start.KeyWords + start.ValueWords;

    /// <summary>How many words tell facts apart. For a set the member is one of them.</summary>
    readonly int identity = start.Combine == GrownCombine.Union ? start.KeyWords + start.ValueWords : start.KeyWords;

    /// <summary>
    /// Whether a slot is the fact itself: two words say which it is, and nothing is known of it besides. Then a look reads
    /// the slots alone, never the rows.
    /// </summary>
    readonly bool isExact = start.Combine == GrownCombine.Union ? start.KeyWords + start.ValueWords == 2 : start.KeyWords == 2 && start.ValueWords == 0;

    /// <summary>Whether there is the fact whose words are what a slot holds that has none.</summary>
    int hasFree;

    /// <summary>The words of each row that are looked at again: none where slots are the facts, and those of the key only if a hash finds it.</summary>
    readonly int[][] words = new int[start.KeyWords + start.ValueWords][];

    /// <summary>Which of the table's columns is the same as each word, or -1.</summary>
    readonly int[] sameAs = [.. start.Words.Select(word => start.From.Count(c => c == word) == 1 ? Array.IndexOf(start.From, word) : -1)];

    /// <summary>
    /// Finds rows by their words. The upper half of a slot is the key itself if that is one word, and otherwise its hash, so
    /// words are read only where they are the same but for a rare chance. The lower half is the row. At most half are taken.
    /// </summary>
    long[] slots = [];
    int mask = -1;

    /// <summary>For each row the best candidate that is better than it, during a round, or for each key that it was listed.</summary>
    int[] contest = [];
    int[] listed = [];
    int round;

    /// <summary>The words of the candidates, and their columns.</summary>
    readonly int[][] given = new int[start.KeyWords + start.ValueWords][];
    readonly Array[] incoming = new Array[start.Known.Length];
    int[] keys = [];
    volatile bool isBroken;

    bool IsHashed => isSet || !isDirect;

    static int CandidateOf(int held) => -2 - held;

    static uint Mix(uint hash, int word) => BitOperations.RotateLeft(hash ^ ((uint)word * 0xCC9E2D51u), 15) * 0x1B873593u + 0xE6546B64u;

    static uint Finish(uint hash) => (hash ^ (hash >> 16)) * 0x85EBCA6Bu ^ (hash >> 13);

    static long Slot(int tag, int row) => (long)tag << 32 | (uint)row;

    /// <summary>What a slot holds that nothing is in. A slot with a row is never this.</summary>
    const long Free = -1;

    static long Key(int first, int second) => (long)first << 32 | (uint)second;

    static uint HashOfWords(int first, int second) => Finish(Mix(Mix(17u, first), second));

    /// <summary>The first word of each row that is stored beside its columns.</summary>
    int StoredFrom => isExact ? all : IsHashed ? 0 : merge.KeyWords;

    /// <summary>The lower half of a slot, which alone changes once the slot is taken.</summary>
    static ref int RowIn(ref long slot) => ref Unsafe.Add(ref Unsafe.As<long, int>(ref slot), BitConverter.IsLittleEndian ? 0 : 1);

    /// <summary>The hash of the words that a slot is about.</summary>
    uint HashOf(long slot) => isExact ? HashOfWords((int)(slot >> 32), (int)slot) : identity == 1 ? Finish(Mix(17u, (int)(slot >> 32))) : (uint)(slot >> 32);

    /// <summary>Hashes some candidates, and lets memory bring where they are looked for first.</summary>
    void Hash(int from, Span<uint> hashes)
    {
        hashes.Fill(17u);
        for (var w = 0; w < identity; w++)
        {
            var word = given[w].AsSpan(from, hashes.Length);
            for (var i = 0; i < word.Length; i++) hashes[i] = Mix(hashes[i], word[i]);
        }

        for (var i = 0; i < hashes.Length; i++) hashes[i] = Finish(hashes[i]);
        Fetch(MemoryMarshal.Cast<uint, int>(hashes));
    }

    /// <summary>How many slots a core's own caches hold. Where there are no more, asking memory for them ahead only costs.</summary>
    int NearSlots => workers.Bounds.NearSlots;

    unsafe void Fetch(Span<int> places)
    {
        if (!Sse.IsSupported || mask < NearSlots) return;
        fixed (long* slot = slots)
            foreach (var place in places) Sse.Prefetch0(slot + (place & mask));
    }

    /// <summary>Combines candidates with what is known, and gives what is new its columns.</summary>
    public void Add(Merge now)
    {
        merge = now;
        round++;
        var (candidates, before) = (counts[merge.Rows], counts[merge.KnownRows]);
        if (candidates == 0 && round > 1 && !HasClaims)
        {
            // The table is there, and others may have added rows that its facts can be about.
            Cover();
            counts[merge.NewRows] = 0;
            if (isDirect) counts[merge.ChangedRows] = 0;
            return;
        }

        Cover();

        // What kernels claimed gets its rows first, and then the candidates that they left in columns.
        var isClaimed = HasClaims;
        var (after, improved) = isClaimed ? AddClaimed(before) : (before, []);

        // Without candidates this still makes the table, the first time.
        if (candidates > 0 || !isClaimed)
        {
            for (var w = 0; w < all; w++) given[w] = columns.Narrow(merge.Words[w]);
            for (var c = 0; c < incoming.Length; c++) incoming[c] = columns[merge.From[c]]!;
            keys = isDirect ? columns.Narrow(merge.From[0]) : [];
            CheckNesting(candidates);

            // With more than that there may be no free slot for each candidate, and one core makes slots only for what is new.
            var isAlone = workers.PartsOf(candidates) == 1 || (IsHashed && (long)after + candidates >= MostSlots);
            var (then, more) = isAlone ? AddAlone(candidates, after) : AddTogether(candidates, after);

            // A row that was claimed may have got better since, and one that was better already may have again.
            improved = after == before ? more : [.. improved.Union(more.Where(row => row < before))];
            after = then;
        }

        if (isBroken) throw new RunStopped(RunStatus.Defect, merge.Problem);
        counts[merge.KnownRows] = after;
        Report(before, after, improved);
    }

    void CheckNesting(int candidates)
    {
        if (merge.Nesting == 0) return;
        var depths = columns.Narrow(merge.From[^1]);
        for (var i = 0; i < candidates; i++)
            if (depths[i] > merge.Nesting)
                throw new RunStopped(RunStatus.Defect, merge.TooDeep);
    }

    /// <summary>One core gives each new fact its row at once, and a better value to the row that has the worse one.</summary>
    /// <returns>How many rows there are, and which of those before got better, once each.</returns>
    (int After, int[] Improved) AddAlone(int candidates, int before)
    {
        var (rows, room, last, rowsThen) = (before, -1, 0, before);
        var better = new List<int>();
        Span<uint> hashes = stackalloc uint[AtOnce];
        Span<int> added = stackalloc int[AtOnce];
        Span<int> found = stackalloc int[AtOnce];
        for (var from = 0; from < candidates || from == 0; from += AtOnce)
        {
            var some = hashes[..Math.Min(AtOnce, candidates - from)];
            if (rows + some.Length > room)
            {
                // The more facts are known, the fewer candidates are new. If half as many of the rest are as were since the last time, there is room for all.
                var (needed, rest) = (rows + some.Length, (long)candidates - from);
                var likely = from == last ? rows + Math.Min(rest, FewRows) : rows + (long)((double)(rows - rowsThen) / (from - last) * rest / 2);
                (room, last, rowsThen) = (MakeRoom(rows, needed, Math.Clamp(likely, needed, 8L * needed)), from, rows);
            }

            var count = isExact ? FindExact(from, some, added) : IsHashed ? FindByHash(from, some, rows, added, found) : FindByRow(from, some.Length, rows, added, found);
            for (var i = from; isValued && i < from + some.Length; i++)
            {
                var row = found[i - from];
                if (row >= rows)
                {
                    // One of these candidates began it. The best of them is stored after all were looked at.
                    if (IsBetter(given, added[row - rows], i)) added[row - rows] = i;
                    continue;
                }

                if (!IsBetter(words, row, i)) continue;
                Store(row, i);
                if (row >= before) continue;
                if (row >= contest.Length) EnlargeContest(before);
                if (contest[row] != Nothing) continue;
                contest[row] = 0;
                better.Add(row);
            }

            Store(rows, added[..count]);
            rows += count;
        }

        foreach (var row in better) contest[row] = Nothing;
        return (rows, [.. better]);
    }

    /// <summary>Finds the rows of some candidates, or gives them the next ones. Whether one is new cannot be foreseen, so that decides no jump.</summary>
    /// <param name="rows">How many rows there are.</param>
    /// <param name="added">Gets the first candidate for each new row.</param>
    /// <param name="found">Gets the row of each candidate.</param>
    /// <returns>How many are new.</returns>
    unsafe int FindByHash(int from, Span<uint> hashes, int rows, Span<int> added, Span<int> found)
    {
        Hash(from, hashes);
        var (mask, isOne, tags, count) = (this.mask, identity == 1, given[0], 0);
        var sizes = isDirect && merge.Limit > 0 ? columns.Narrow(merge.Count) : null;
        fixed (long* slot = slots)
            for (var i = 0; i < hashes.Length; i++)
            {
                // Nothing can be added to a set that is unknown.
                if (sizes is not null && sizes[keys[from + i]] < 0) continue;
                var (at, tag) = ((int)hashes[i] & mask, isOne ? tags[from + i] : (int)hashes[i]);
                var held = slot[at];
                while ((int)held != Nothing && ((int)(held >> 32) != tag || !(isOne || IsKnown((int)held, from + i, rows, added)))) held = slot[at = (at + 1) & mask];

                // All bits if there was nothing, and otherwise none.
                var isNew = (long)((int)held >> 31);
                slot[at] = held ^ ((held ^ Slot(tag, rows + count)) & isNew);
                found[i] = (int)slot[at];
                added[count] = from + i;
                count -= (int)isNew;
            }

        return count;
    }

    /// <summary>The same where slots are the facts, which have no value to keep the best of.</summary>
    /// <returns>How many are new. The first of them are the candidates for them.</returns>
    unsafe int FindExact(int from, Span<uint> hashes, Span<int> added)
    {
        Hash(from, hashes);
        var (mask, first, second, count) = (this.mask, given[0], given[1], 0);
        var sizes = isDirect && merge.Limit > 0 ? columns.Narrow(merge.Count) : null;
        fixed (long* slot = slots)
            for (var i = 0; i < hashes.Length; i++)
            {
                // Nothing can be added to a set that is unknown.
                if (sizes is not null && sizes[keys[from + i]] < 0) continue;
                var key = Key(first[from + i], second[from + i]);
                added[count] = from + i;
                if (key == Free)
                {
                    count += 1 - hasFree;
                    hasFree = 1;
                    continue;
                }

                var at = (int)hashes[i] & mask;
                var held = slot[at];
                while (held != Free && held != key) held = slot[at = (at + 1) & mask];
                slot[at] = key;
                count += held == Free ? 1 : 0;
            }

        return count;
    }

    /// <summary>Whether a row has the words of a candidate. The last ones may not have theirs yet.</summary>
    bool IsKnown(int row, int candidate, int rows, Span<int> added) => row < rows ? IsSame(words, row, candidate) : IsSame(given, added[row - rows], candidate);

    int FindByRow(int from, int some, int rows, Span<int> added, Span<int> found)
    {
        var (index, count) = (columns.Narrow(merge.Index), 0);
        for (var i = 0; i < some; i++)
        {
            ref var place = ref index[keys[from + i]];
            var isNew = place >> 31;
            place ^= (place ^ (rows + count)) & isNew;
            found[i] = place;
            added[count] = from + i;
            count -= isNew;
        }

        return count;
    }

    (int After, int[] Improved) AddTogether(int candidates, int before)
    {
        var parts = workers.PartsOf(candidates);
        if (IsHashed) MakeSlots((long)before + candidates);

        // Each candidate finds its place. One that is the best so far leaves its number there.
        var claimed = arrays.Rent<int>(candidates);
        var claims = new long[parts];
        var contenders = new List<(int Candidate, int Row)>?[parts];
        workers.For(candidates, (part, from, to) =>
        {
            var own = isValued ? contenders[part] = [] : null;
            claims[part] = isExact ? FindExact(from, to, claimed) : IsHashed ? FindByHash(from, to, claimed, own) : FindByRow(from, to, claimed, own);
        });
        if (isBroken) return (before, []);

        // The best candidate of each new fact gets a row.
        var firsts = claims.ToArray();
        var after = checked(before + (int)Workers.Accumulate(firsts));
        MakeRoom(before, after, after);
        var index = IsHashed ? [] : columns.Narrow(merge.Index);
        workers.For(candidates, (part, from, _) =>
        {
            var next = before + (int)firsts[part];
            if (isExact)
            {
                Store(next, claimed.AsSpan(from, (int)claims[part]));
                return;
            }

            Span<int> best = stackalloc int[AtOnce];
            for (var (i, end) = (from, from + (int)claims[part]); i < end; i += AtOnce)
            {
                var some = claimed.AsSpan(i, Math.Min(AtOnce, end - i));
                if (IsHashed) Fetch(some);
                for (var k = 0; k < some.Length; k++)
                {
                    ref var place = ref IsHashed ? ref RowIn(ref slots[some[k]]) : ref index[some[k]];
                    (best[k], place) = (CandidateOf(place), next + k);
                }

                Store(next, best[..some.Length]);
                next += some.Length;
            }
        });
        arrays.Return(claimed);
        return (after, isValued ? Improve(before, contenders) : []);
    }

    /// <returns>How many facts are new. Where they are found is written from the first candidate's place on.</returns>
    int FindByRow(int from, int to, int[] claimed, List<(int, int)>? contenders)
    {
        var (index, count) = (columns.Narrow(merge.Index), 0);
        for (var i = from; i < to; i++)
        {
            ref var place = ref index[keys[i]];
            var held = Volatile.Read(ref place);
            if (held == Nothing && (held = Interlocked.CompareExchange(ref place, CandidateOf(i), Nothing)) == Nothing) claimed[from + count++] = keys[i];
            else if (contenders is not null) Settle(ref place, held, i, contenders);
        }

        return count;
    }

    /// <returns>How many facts are new. Their candidates are written from the first candidate's place on.</returns>
    int FindExact(int from, int to, int[] claimed)
    {
        var count = 0;
        var sizes = isDirect && merge.Limit > 0 ? columns.Narrow(merge.Count) : null;
        Span<uint> hashes = stackalloc uint[AtOnce];
        for (var first = from; first < to; first += AtOnce)
        {
            var some = hashes[..Math.Min(AtOnce, to - first)];
            Hash(first, some);
            for (var i = first; i < first + some.Length; i++)
            {
                // Nothing can be added to a set that is unknown.
                if (sizes is not null && sizes[keys[i]] < 0) continue;
                if (Put(slots, mask, some[i - first], Key(given[0][i], given[1][i]))) claimed[from + count++] = i;
            }
        }

        return count;
    }

    /// <summary>Puts a fact among slots that others put facts into too.</summary>
    /// <returns>Whether it was not there.</returns>
    bool Put(long[] table, int last, uint hash, long key)
    {
        if (key == Free) return hasFree == 0 && Interlocked.CompareExchange(ref hasFree, 1, 0) == 0;
        for (var at = (int)hash & last;; at = (at + 1) & last)
        {
            var held = Volatile.Read(ref table[at]);
            if (held == key) return false;
            if (held != Free) continue;
            held = Interlocked.CompareExchange(ref table[at], key, Free);
            if (held == Free) return true;
            if (held == key) return false;
        }
    }

    int FindByHash(int from, int to, int[] claimed, List<(int, int)>? contenders)
    {
        var count = 0;
        var sizes = isSet && isDirect && merge.Limit > 0 ? columns.Narrow(merge.Count) : null;
        Span<uint> hashes = stackalloc uint[AtOnce];
        for (var first = from; first < to; first += AtOnce)
        {
            var some = hashes[..Math.Min(AtOnce, to - first)];
            Hash(first, some);
            for (var i = first; i < first + some.Length; i++)
            {
                // Nothing can be added to a set that is unknown.
                if (sizes is not null && sizes[keys[i]] < 0) continue;
                var hash = hashes[i - first];
                var tag = identity == 1 ? given[0][i] : (int)hash;
                for (var at = (int)hash & mask;; at = (at + 1) & mask)
                {
                    ref var place = ref slots[at];
                    var held = Volatile.Read(ref place);
                    if ((int)held == Nothing)
                    {
                        held = Interlocked.CompareExchange(ref place, Slot(tag, CandidateOf(i)), held);
                        if ((int)held == Nothing)
                        {
                            claimed[from + count++] = at;
                            break;
                        }
                    }

                    var row = (int)held;
                    if ((int)(held >> 32) != tag || (identity > 1 && !(row < Nothing ? IsSame(given, CandidateOf(row), i) : IsSame(words, row, i)))) continue;
                    if (contenders is not null) Settle(ref RowIn(ref place), row, i, contenders);
                    break;
                }
            }
        }

        return count;
    }

    /// <summary>Decides between a candidate and what its place holds.</summary>
    void Settle(ref int place, int held, int i, List<(int, int)> contenders)
    {
        while (held < Nothing)
        {
            if (!IsBetter(given, CandidateOf(held), i)) return;
            var now = Interlocked.CompareExchange(ref place, CandidateOf(i), held);
            if (now == held) return;
            held = now;
        }

        if (IsBetter(words, held, i)) contenders.Add((i, held));
    }

    bool IsSame(int[][] source, int row, int candidate)
    {
        for (var w = 0; w < identity; w++)
            if (source[w][row] != given[w][candidate])
                return false;
        return true;
    }

    /// <summary>Whether a candidate's value replaces one that is held. The words of a value order it.</summary>
    bool IsBetter(int[][] source, int row, int candidate)
    {
        for (var w = merge.KeyWords; w < all; w++)
        {
            var order = ((uint)given[w][candidate]).CompareTo((uint)source[w][row]);
            if (order == 0) continue;
            if (merge.Combine != GrownCombine.Only) return order > 0 == (merge.Combine == GrownCombine.Largest);
            isBroken = true;
            return false;
        }

        return false;
    }

    /// <summary>Lets the table have more rows.</summary>
    /// <param name="needed">How many it must have room for.</param>
    /// <param name="likely">How many it will probably need in this round.</param>
    /// <returns>How many it has room for.</returns>
    int MakeRoom(int rows, int needed, long likely)
    {
        var room = int.MaxValue;
        for (var c = 0; c < merge.Known.Length; c++)
        {
            Grow(merge.Known[c], rows, needed, likely);
            room = Math.Min(room, columns[merge.Known[c]]!.Length);
        }

        for (var w = StoredFrom; w < all; w++)
        {
            if (sameAs[w] >= 0)
            {
                words[w] = columns.Narrow(merge.Known[sameAs[w]]);
                continue;
            }

            if (words[w] is null || words[w].Length < needed)
            {
                var larger = arrays.Rent<int>(RoomFor(needed, likely, words[w]?.Length ?? 0));
                if (words[w] is { } held)
                {
                    Array.Copy(held, larger, rows);
                    arrays.Return(held);
                }

                words[w] = larger;
            }

            room = Math.Min(room, words[w].Length);
        }

        if (!IsHashed) return room;
        if (needed >= MostSlots) throw new RunStopped(RunStatus.NeedsMoreRoom, $"The run needs a table of {needed} rows that a hash finds.");
        if (mask + 1 < MostSlots && 2L * needed > mask + 1) MakeSlots(likely);
        return Math.Min(room, mask + 1 == MostSlots ? MostSlots - 1 : (mask + 1) / 2);
    }

    /// <summary>Lets so many facts have a slot, of which at most half are taken. Slots move without a look at the words.</summary>
    void MakeSlots(long facts)
    {
        var (old, before) = (slots, mask + 1);
        if (before == MostSlots || 2 * facts <= before) return;
        var size = (int)BitOperations.RoundUpToPowerOf2((uint)Math.Clamp(2 * facts, 16, MostSlots));
        (slots, mask) = (arrays.Rent<long>(size), size - 1);
        workers.For(size, (_, from, to) => slots.AsSpan(from, to - from).Fill(Slot(Nothing, Nothing)));
        var isShared = workers.PartsOf(before) > 1;
        workers.For(before, (_, from, to) =>
        {
            for (var i = from; i < to; i++)
            {
                var slot = old[i];
                if (slot == Free) continue;
                var at = (int)HashOf(slot) & mask;
                if (isShared)
                {
                    while (Interlocked.CompareExchange(ref slots[at], slot, Free) != Free) at = (at + 1) & mask;
                    continue;
                }

                while (slots[at] != Free) at = (at + 1) & mask;
                slots[at] = slot;
            }
        });
        arrays.Return(old);
        seen = new(slots, mask);
    }

    /// <summary>Gives rows one after another the words and columns of some candidates.</summary>
    void Store(int row, ReadOnlySpan<int> candidates)
    {
        for (var c = 0; c < merge.Known.Length; c++)
            if (columns[merge.Known[c]] is int[] narrow) Copy((int[])incoming[c], narrow, candidates);
            else Copy((long[])incoming[c], columns.Wide(merge.Known[c]), candidates);
        for (var w = StoredFrom; w < all; w++)
            if (sameAs[w] < 0)
                Copy(given[w], words[w], candidates);

        void Copy<T>(T[] from, T[] to, ReadOnlySpan<int> some)
        {
            var target = to.AsSpan(row, some.Length);
            for (var i = 0; i < target.Length; i++) target[i] = from[some[i]];
        }
    }

    void Store(int row, int candidate) => Store(row, new ReadOnlySpan<int>(in candidate));

    void EnlargeContest(int rows)
    {
        var larger = arrays.Rent<int>(Math.Max(rows, 2 * contest.Length));
        larger.AsSpan().Fill(Nothing);
        arrays.Return(contest);
        contest = larger;
    }

    /// <summary>Gives rows that were known the best value that is better than theirs.</summary>
    /// <returns>These rows, once each.</returns>
    int[] Improve(int before, List<(int Candidate, int Row)>?[] contenders)
    {
        (int Candidate, int Row)[] every = [.. contenders.SelectMany(c => c ?? [])];
        if (every.Length == 0) return [];
        if (contest.Length < before) EnlargeContest(before);
        workers.For(every.Length, (_, from, to) =>
        {
            foreach (var (candidate, row) in every.AsSpan(from, to - from))
            {
                ref var place = ref contest[row];
                for (var held = Volatile.Read(ref place); held == Nothing || IsBetter(given, CandidateOf(held), candidate);)
                {
                    var now = Interlocked.CompareExchange(ref place, CandidateOf(candidate), held);
                    if (now == held) break;
                    held = now;
                }
            }
        });
        var made = new int[workers.PartsOf(every.Length)][];
        workers.For(every.Length, (part, from, to) =>
        {
            var own = new List<int>();
            foreach (var (candidate, row) in every.AsSpan(from, to - from))
            {
                if (contest[row] != CandidateOf(candidate)) continue;
                Store(row, candidate);
                contest[row] = Nothing;
                own.Add(row);
            }

            made[part] = [.. own];
        });
        return made is [var only] ? only : [.. made.SelectMany(m => m)];
    }

    /// <summary>Says which rows are new or better, and which rows of another table they are about.</summary>
    void Report(int before, int after, int[] improved)
    {
        var added = after - before;
        var (listedRows, isNew) = (added + improved.Length, Make(merge.New, added + improved.Length));
        workers.For(added, (_, from, to) =>
        {
            for (var i = from; i < to; i++) isNew[i] = before + i;
        });
        improved.CopyTo(isNew, added);
        counts[merge.NewRows] = listedRows;
        if (!isDirect) return;
        if (isSet)
        {
            Link(before, after);
            return;
        }

        var about = columns.Narrow(merge.Known[0]);
        var changed = Make(merge.Changed, listedRows);
        workers.For(listedRows, (_, from, to) =>
        {
            for (var i = from; i < to; i++) changed[i] = about[isNew[i]];
        });
        counts[merge.ChangedRows] = listedRows;
    }

    /// <summary>How many facts there are.</summary>
    public int Count => counts[merge.KnownRows];

    /// <summary>The places of what the last round added or made better. A round that added nothing may have made no list.</summary>
    public int[] New => counts[merge.NewRows] == 0 ? [] : columns.Narrow(merge.New)[..counts[merge.NewRows]];

    /// <summary>The word that orders a fact's value, if that has one word.</summary>
    public uint ValueAt(int place) => (uint)words[merge.KeyWords][place];

    /// <summary>Says that the next round is about these facts and not about all that are new.</summary>
    public void GoOnWith(int[] places)
    {
        counts[merge.NewRows] = places.Length;
        places.CopyTo(Make(merge.New, places.Length), 0);
        if (!isDirect) return;
        var (about, changed) = (columns.Narrow(merge.Known[0]), Make(merge.Changed, places.Length));
        for (var i = 0; i < places.Length; i++) changed[i] = about[places[i]];
        counts[merge.ChangedRows] = places.Length;
    }

    /// <summary>Puts new members before the others of their set, and lists the sets that have some.</summary>
    void Link(int before, int after)
    {
        var (about, heads, sizes) = (columns.Narrow(merge.Known[0]), columns.Narrow(merge.First), columns.Narrow(merge.Count));
        Grow(merge.Next, before, after, after);
        var next = columns.Narrow(merge.Next);
        if (listed.Length < heads.Length) Array.Resize(ref listed, heads.Length);
        var parts = workers.PartsOf(after - before);
        var made = new int[parts][];
        workers.For(after - before, (part, from, to) =>
        {
            var own = new List<int>();
            for (var row = before + from; row < before + to; row++)
            {
                var key = about[row];
                if (made.Length == 1)
                {
                    (next[row], heads[key]) = (heads[key], row);
                    sizes[key]++;
                    if (listed[key] == round) continue;
                    listed[key] = round;
                    own.Add(key);
                    continue;
                }

                next[row] = Interlocked.Exchange(ref heads[key], row);
                Interlocked.Increment(ref sizes[key]);
                if (Interlocked.Exchange(ref listed[key], round) != round) own.Add(key);
            }

            made[part] = [.. own];
        });

        // One member more than the limit makes a set unknown.
        int[] sets = parts == 1 ? made[0] : [.. made.SelectMany(m => m)];
        if (merge.Limit > 0)
            foreach (var set in sets)
                if (sizes[set] > merge.Limit)
                    sizes[set] = int.MinValue;
        sets.CopyTo(Make(merge.Changed, sets.Length), 0);
        counts[merge.ChangedRows] = sets.Length;
    }

    public override bool Has(ReadOnlySpan<int> looked)
    {
        if (seen is not { } table) return false;
        var (slots, mask) = (table.Slots, table.Mask);
        var hash = 17u;
        foreach (var word in looked) hash = Mix(hash, word);
        hash = Finish(hash);
        var tag = identity == 1 ? looked[0] : (int)hash;
        var key = isExact ? Key(looked[0], looked[1]) : 0;
        if (isExact && key == Free) return hasFree != 0;
        for (var at = (int)hash & mask; slots[at] != Free; at = (at + 1) & mask)
        {
            if (isExact)
            {
                if (slots[at] == key) return true;
                continue;
            }

            // One that was claimed in this round is not there yet.
            if ((int)(slots[at] >> 32) != tag || (int)slots[at] < 0) continue;
            var w = identity == 1 ? 1 : 0;
            while (w < looked.Length && words[w][(int)slots[at]] == looked[w]) w++;
            if (w == looked.Length) return true;
        }

        return false;
    }

    /// <summary>
    /// How long an array gets that must have room for some rows. Usually it is twice as long as before, so that adding a few
    /// stays cheap, but as long as it will probably have to be if that is much more than before.
    /// </summary>
    static int RoomFor(int needed, long likely, int before) =>
        (int)Math.Clamp(likely >= before + before / 2L ? likely : 2L * before, needed, Array.MaxLength);

    /// <summary>Makes a column long enough.</summary>
    void Grow(int column, int before, int needed, long likely)
    {
        var held = columns[column];
        if (held is not null && held.Length >= needed) return;
        var larger = make(column, RoomFor(needed, likely, held?.Length ?? 0));
        if (held is not null)
        {
            Array.Copy(held, larger, before);
            arrays.Return(held);
        }

        columns[column] = larger;
    }

    /// <summary>Gives a column a new array in place of what it had.</summary>
    int[] Make(int column, int rows)
    {
        var held = columns[column];
        columns[column] = make(column, rows);
        if (held is not null) arrays.Return(held);
        return columns.Narrow(column);
    }

    /// <summary>Gives back the arrays that nobody else knows, after the repeat.</summary>
    public void Release()
    {
        ReleaseClaims();
        arrays.Return(slots);
        arrays.Return(contest);
        arrays.Return(listed);
        for (var w = 0; w < all; w++)
            if (sameAs[w] < 0 && words[w] is { } held)
                arrays.Return(held);
    }

    /// <summary>Gives every row that the fact may be about a place in what finds it. A repeat may have made more such rows.</summary>
    public void Cover()
    {
        if (!isDirect) return;
        var rows = counts[merge.KeyRows];
        Cover(merge.Index, Nothing);
        Cover(merge.First, Nothing);
        Cover(merge.Count, 0);

        void Cover(int column, int value)
        {
            if (column < 0) return;
            var before = columns[column]?.Length ?? 0;
            if (before >= Math.Max(rows, 1)) return;
            Grow(column, before, rows, rows);
            var larger = columns.Narrow(column);
            workers.For(larger.Length - before, (_, from, to) => larger.AsSpan(before + from, to - from).Fill(value));
        }
    }
}
