using System.Numerics;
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
/// the row it is about or by a hash of its words, holds the number of a row or, as long as a round has not ended, the best
/// candidate for it. Cores claim these places from each other, so each candidate is looked at once however many cores
/// there are. Which number a row gets depends on that, and means nothing: the repeat's end gives every table its order.
/// </summary>
sealed class Grown(Merge first, CpuColumns columns, int[] counts, Workers workers, Arrays arrays, Func<int, int, Array> make) : GrownTable
{
    /// <summary>What a place holds that nothing is known of. Below it is a candidate.</summary>
    const int Nothing = -1;

    // Several commands may merge into one table. They differ only in where the candidates are.
    Merge merge = first;
    readonly bool isSet = first.Combine == GrownCombine.Union;
    readonly bool isDirect = first.KeyRows >= 0;
    readonly int all = first.KeyWords + first.ValueWords;

    /// <summary>How many words tell facts apart. For a set the member is one of them.</summary>
    readonly int identity = first.Combine == GrownCombine.Union ? first.KeyWords + first.ValueWords : first.KeyWords;

    /// <summary>The words of each row, those of the key only if a hash finds it.</summary>
    readonly int[][] words = new int[first.KeyWords + first.ValueWords][];
    int[] slots = [];

    /// <summary>For each row the best candidate that is better than it, during a round, or for each key that it was listed.</summary>
    int[] contest = [];
    int[] listed = [];
    int round;
    int[][] given = [];
    int[] keys = [];
    bool isShared;
    volatile bool isBroken;

    bool IsHashed => isSet || !isDirect;

    static int CandidateOf(int held) => -2 - held;

    static uint Mix(uint hash, int word) => BitOperations.RotateLeft(hash ^ ((uint)word * 0xCC9E2D51u), 15) * 0x1B873593u + 0xE6546B64u;

    static uint Finish(uint hash) => (hash ^ (hash >> 16)) * 0x85EBCA6Bu ^ (hash >> 13);

    static uint HashOf(int[][] words, int row, int count)
    {
        var hash = 17u;
        for (var w = 0; w < count; w++) hash = Mix(hash, words[w][row]);
        return Finish(hash);
    }

    /// <summary>Puts a value in a place that still holds what was read there.</summary>
    bool Replace(ref int place, int held, int value)
    {
        if (isShared) return Interlocked.CompareExchange(ref place, value, held) == held;
        place = value;
        return true;
    }

    /// <summary>Combines candidates with what is known, and gives what is new its columns.</summary>
    public void Add(Merge now)
    {
        merge = now;
        round++;
        var (candidates, before) = (counts[merge.Rows], counts[merge.KnownRows]);
        if (candidates == 0 && round > 1)
        {
            // The table is there, and others may have added rows that its facts can be about.
            Cover();
            counts[merge.NewRows] = 0;
            if (isDirect) counts[merge.ChangedRows] = 0;
            return;
        }

        given = [.. merge.Words.Select(columns.Narrow)];
        keys = isDirect ? columns.Narrow(merge.From[0]) : [];
        CheckNesting(candidates);
        Cover();
        var parts = workers.PartsOf(candidates);
        isShared = parts > 1;
        if (IsHashed) MakeRoom(before, candidates);

        // Each candidate finds its place. One that is the best so far leaves its number there.
        var found = IsHashed ? arrays.Rent<int>(candidates) : [];
        var claims = new int[parts];
        var contenders = new List<int>?[parts];
        workers.For(candidates, (part, from, to) =>
        {
            var own = merge.ValueWords > 0 && !isSet ? contenders[part] = [] : null;
            claims[part] = IsHashed ? FindByHash(from, to, found, own) : FindByRow(from, to, own);
        });
        if (isBroken) throw new RunStopped(RunStatus.Defect, merge.Problem);

        var after = checked(before + claims.Sum());
        counts[merge.KnownRows] = after;
        for (var c = 0; c < merge.Known.Length; c++) Grow(merge.Known[c], before, after);
        for (var w = IsHashed ? 0 : merge.KeyWords; w < all; w++)
            if (words[w] is null || words[w].Length < after)
            {
                var larger = arrays.Rent<int>(Math.Max(after, 2 * (words[w]?.Length ?? 8)));
                if (words[w] is { } held)
                {
                    Array.Copy(held, larger, before);
                    arrays.Return(held);
                }

                words[w] = larger;
            }

        if (after > before) Number(candidates, before, parts, found);

        var improved = merge.ValueWords > 0 && !isSet ? Improve(before, contenders, found) : [];
        Report(before, after, improved);
        arrays.Return(found);
    }

    void CheckNesting(int candidates)
    {
        if (merge.Nesting == 0) return;
        var depths = columns.Narrow(merge.From[^1]);
        for (var i = 0; i < candidates; i++)
            if (depths[i] > merge.Nesting)
                throw new RunStopped(RunStatus.Defect, merge.TooDeep);
    }

    /// <returns>How many facts are new.</returns>
    int FindByRow(int from, int to, List<int>? contenders)
    {
        var (index, count) = (columns.Narrow(merge.Index), 0);
        for (var i = from; i < to; i++)
        {
            ref var place = ref index[keys[i]];
            while (true)
            {
                var held = Volatile.Read(ref place);
                if (held == Nothing)
                {
                    if (!Replace(ref place, held, CandidateOf(i))) continue;
                    count++;
                }
                else if (contenders is not null && !Settle(ref place, held, i, contenders))
                {
                    continue;
                }

                break;
            }
        }

        return count;
    }

    int FindByHash(int from, int to, int[] found, List<int>? contenders)
    {
        var (mask, count) = (slots.Length - 1, 0);
        var sizes = isSet && isDirect && merge.Limit > 0 ? columns.Narrow(merge.Count) : null;
        for (var i = from; i < to; i++)
        {
            // Nothing can be added to a set that is unknown.
            if (sizes is not null && sizes[keys[i]] < 0)
            {
                found[i] = -1;
                continue;
            }

            var at = (int)HashOf(given, i, identity) & mask;
            while (true)
            {
                ref var place = ref slots[at];
                var held = Volatile.Read(ref place);
                if (held == Nothing)
                {
                    if (!Replace(ref place, held, CandidateOf(i))) continue;
                    count++;
                }
                else
                {
                    var (source, row) = held < Nothing ? (given, CandidateOf(held)) : (words, held);
                    if (!IsSame(source, row, i, identity))
                    {
                        at = (at + 1) & mask;
                        continue;
                    }

                    if (contenders is not null && !Settle(ref place, held, i, contenders)) continue;
                }

                break;
            }

            found[i] = at;
        }

        return count;
    }

    /// <summary>Decides between a candidate and what its place holds. False if the place has changed meanwhile.</summary>
    bool Settle(ref int place, int held, int i, List<int> contenders)
    {
        if (held < Nothing) return !IsBetter(given, CandidateOf(held), i) || Replace(ref place, held, CandidateOf(i));
        if (IsBetter(words, held, i)) contenders.Add(i);
        return true;
    }

    bool IsSame(int[][] source, int row, int candidate, int count)
    {
        for (var w = 0; w < count; w++)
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

    /// <summary>Lets every fact and every candidate have a place, of which at most half are taken.</summary>
    void MakeRoom(int known, int candidates)
    {
        var needed = 2L * ((long)known + candidates);
        if (slots.Length >= Math.Max(needed, 16)) return;
        var size = (int)BitOperations.RoundUpToPowerOf2((ulong)Math.Max(needed, 2L * slots.Length) | 16);
        arrays.Return(slots);
        slots = new int[size];
        workers.For(slots.Length, (_, from, to) => slots.AsSpan(from, to - from).Fill(Nothing));
        var mask = slots.Length - 1;
        workers.For(known, (_, from, to) =>
        {
            for (var row = from; row < to; row++)
            {
                var at = (int)HashOf(words, row, identity) & mask;
                while (Interlocked.CompareExchange(ref slots[at], row, Nothing) != Nothing) at = (at + 1) & mask;
            }
        });
    }

    /// <summary>Gives the best candidate of each new fact a row.</summary>
    void Number(int candidates, int before, int parts, int[] found)
    {
        var places = IsHashed ? slots : columns.Narrow(merge.Index);
        var at = IsHashed ? found : keys;
        var firsts = new long[parts];
        if (parts > 1)
            workers.For(candidates, (part, from, to) =>
            {
                for (var i = from; i < to; i++)
                    if (at[i] >= 0 && places[at[i]] == CandidateOf(i))
                        firsts[part]++;
            });
        Workers.Accumulate(firsts);
        workers.For(candidates, (part, from, to) =>
        {
            var next = before + (int)firsts[part];
            for (var i = from; i < to; i++)
            {
                if (at[i] < 0 || places[at[i]] != CandidateOf(i)) continue;
                Store(next, i);
                places[at[i]] = next++;
            }
        });
    }

    void Store(int row, int candidate)
    {
        for (var c = 0; c < merge.Known.Length; c++)
        {
            if (columns[merge.Known[c]] is int[] narrow) narrow[row] = columns.Narrow(merge.From[c])[candidate];
            else columns.Wide(merge.Known[c])[row] = columns.Wide(merge.From[c])[candidate];
        }

        for (var w = IsHashed ? 0 : merge.KeyWords; w < all; w++) words[w][row] = given[w][candidate];
    }

    /// <summary>Gives rows that were known the best value that is better than theirs.</summary>
    /// <returns>These rows, once each.</returns>
    int[] Improve(int before, List<int>?[] contenders, int[] found)
    {
        int[] every = contenders is [{ } only] ? [.. only] : [.. contenders.SelectMany(c => c ?? [])];
        if (every.Length == 0) return every;
        if (contest.Length < before)
        {
            var had = contest.Length;
            Array.Resize(ref contest, Math.Max(before, 2 * had));
            contest.AsSpan(had).Fill(Nothing);
        }

        var parts = workers.PartsOf(every.Length);
        isShared = parts > 1;
        int RowOf(int candidate) => IsHashed ? slots[found[candidate]] : columns.Narrow(merge.Index)[keys[candidate]];
        workers.For(every.Length, (_, from, to) =>
        {
            for (var k = from; k < to; k++)
            {
                ref var place = ref contest[RowOf(every[k])];
                while (true)
                {
                    var held = Volatile.Read(ref place);
                    if ((held != Nothing && !IsBetter(given, CandidateOf(held), every[k])) || Replace(ref place, held, CandidateOf(every[k]))) break;
                }
            }
        });
        var made = new int[parts][];
        workers.For(every.Length, (part, from, to) =>
        {
            var own = new List<int>();
            for (var k = from; k < to; k++)
            {
                var row = RowOf(every[k]);
                if (contest[row] != CandidateOf(every[k])) continue;
                Store(row, every[k]);
                contest[row] = Nothing;
                own.Add(row);
            }

            made[part] = [.. own];
        });
        return parts == 1 ? made[0] : [.. made.SelectMany(m => m)];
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

    /// <summary>The places of what the last round added or made better.</summary>
    public int[] New => columns.Narrow(merge.New)[..counts[merge.NewRows]];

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
        Grow(merge.Next, before, after);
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
        if (slots.Length == 0) return false;
        var hash = 17u;
        foreach (var word in looked) hash = Mix(hash, word);
        for (var at = (int)Finish(hash) & (slots.Length - 1); slots[at] >= 0; at = (at + 1) & (slots.Length - 1))
        {
            var w = 0;
            while (w < looked.Length && words[w][slots[at]] == looked[w]) w++;
            if (w == looked.Length) return true;
        }

        return false;
    }

    /// <summary>Makes a column long enough. It holds more rows than there are, so that adding a few stays cheap.</summary>
    void Grow(int column, int before, int after)
    {
        var held = columns[column];
        if (held is not null && held.Length >= after) return;
        var larger = make(column, Math.Max(after, 2 * (held?.Length ?? 8)));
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
            Grow(column, before, rows);
            var larger = columns.Narrow(column);
            workers.For(larger.Length - before, (_, from, to) => larger.AsSpan(before + from, to - from).Fill(value));
        }
    }
}
