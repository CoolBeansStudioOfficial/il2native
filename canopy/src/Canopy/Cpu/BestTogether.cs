using System.Numerics;
using System.Runtime.CompilerServices;

namespace Canopy.Cpu;

/// <summary>
/// Lets several cores go on with values at the same time and without rounds, each with nearly the best that waits. Each core sorts what it finds by levels, which are narrow ranges
/// of keys, and goes through its own levels from the best. What it has of those it is at waits in chunks, which others may take. A core that would go on to worse levels than
/// one that another has chunks of takes those instead, and one with nothing left takes from whoever has the best (Wasp: D'Antonio and others, SC 2025). There the width of a level
/// is chosen for each graph. Here each core finds its own, about twice what a link adds to a key on average, divided by the links that a place has,
/// both of the first it goes along: the more links, the more places wait at each key (Meyer and Sanders 2003 choose it by the number of links as well). A core takes
/// as many levels at once as it needs for one chunk.
/// </summary>
/// <remarks>
/// An entry has the rank of a value in its high half, and in its low one the number of a place among those of all facts. What one core hands to another, and why the other one
/// sees it: the entries of a chunk are written before the chunk is put among the shared ones, which is done while a lock is held, and whoever takes it holds the same lock. A value
/// is written by a compare-and-swap before the entry for it is put into a chunk, so whoever takes the entry reads that value or a better one. What a core says it has
/// (<c>advertised</c>) is only a hint: a core that reads it late takes later, and the one that has the chunks goes on with them itself. A core counts itself as idle by an
/// interlocked addition, which it takes back before it takes a chunk. So if as many are idle as have joined, no core has anything, and no chunk is on its way.
/// </remarks>
sealed class BestTogether
{
    const int MostLevels = 1 << 20;
    readonly int Chunk;

    /// <summary>How many links say how much a link adds to a key.</summary>
    const int Samples = 256;

    readonly int[][] words;
    readonly uint[] firsts;
    readonly uint flip;
    // How wide a level is at first, as a power of two. It only grows.
    readonly int shift;

    // The best key at the beginning. Levels are counted from it.
    readonly uint least;

    // What there is to begin with, in no order: each core takes shares of it, and puts them into its own levels.
    readonly ulong[] beginning;
    readonly int share;
    readonly Core?[] cores;
    int given, joined, idle;
    volatile bool isOver;

    BestTogether(int[][] words, uint[] firsts, bool isLargest, ulong[] beginning, uint least, uint most, int count, int chunk)
    {
        Chunk = chunk;
        (this.words, this.firsts, this.beginning) = (words, firsts, beginning);
        flip = isLargest ? uint.MaxValue : 0;
        cores = new Core?[count];
        this.least = least;

        // A few for each core, so that one which comes late leaves its own to the others.
        share = Math.Max(chunk, beginning.Length / (4 * count) + 1);

        // Until a core has seen links, this is a small part of how far apart the keys at the beginning are.
        shift = Math.Max(0, BitOperations.Log2((most - least) | 1) - 10);
    }

    /// <summary>Gets everything ready, or null if there are too many places to number.</summary>
    /// <param name="rows">How many rows each fact has.</param>
    /// <param name="waiting">What to begin with, as <see cref="BestFirst.Entry"/> makes it.</param>
    public static BestTogether? Of(int[][] words, int[] rows, bool isLargest, long[][] waiting, Workers workers)
    {
        var (firsts, total) = (new uint[rows.Length], 0L);
        for (var f = 0; f < rows.Length; total += rows[f++]) firsts[f] = (uint)Math.Min(total, uint.MaxValue);
        if (total > uint.MaxValue) return null;
        var flip = isLargest ? uint.MaxValue : 0;
        var beginning = new ulong[waiting.Sum(w => w.Length)];
        var (at, least, most) = (0, uint.MaxValue, 0u);
        for (var f = 0; f < waiting.Length; at += waiting[f++].Length)
        {
            var (entries, first, begin) = (waiting[f], firsts[f], at);
            var ends = new (uint Least, uint Most)[workers.PartsOf(entries.Length)];
            workers.For(entries.Length, (part, from, to) =>
            {
                var (low, high) = (uint.MaxValue, 0u);
                for (var i = from; i < to; i++)
                {
                    var key = (uint)entries[i] ^ flip;
                    (low, high) = (Math.Min(low, key), Math.Max(high, key));
                    beginning[begin + i] = (ulong)key << 32 | (first + (uint)BestFirst.PlaceOf(entries[i]));
                }

                ends[part] = (low, high);
            });
            if (entries.Length > 0) (least, most) = (Math.Min(least, ends.Min(e => e.Least)), Math.Max(most, ends.Max(e => e.Most)));
        }

        return new(words, firsts, isLargest, beginning, Math.Min(least, most), most, workers.Count, workers.Bounds.TogetherChunk);
    }

    /// <summary>What one core takes part with.</summary>
    public Core Join(int number)
    {
        Interlocked.Increment(ref joined);
        var core = new Core(this, number);
        Volatile.Write(ref cores[number], core);
        return core;
    }

    /// <summary>Which fact a place is one of.</summary>
    int FactOf(uint place)
    {
        var fact = firsts.Length - 1;
        while (firsts[fact] > place) fact--;
        return fact;
    }

    /// <summary>Lets all others stop, because one of them cannot go on.</summary>
    public void Stop() => isOver = true;

    sealed class List(int chunk)
    {
        public ulong[] Entries = new ulong[chunk];
        // Entries from Read to Count wait. They are taken in the order in which they came, which is about that of their keys.
        public int Count, Read;
        public List? Next;
    }

    internal sealed class Core(BestTogether all, int number)
    {
        // Levels that are worse than the one it is at, each a chain of chunks.
        List?[] levels = new List?[1024];
        // The key it goes on from, what the links that it went along added to keys, and how many of them it has counted. How many places it has gone on with.
        uint now;
        long added;
        int samples, taken;
        bool isSampled;

        /// <summary>How many links it has looked at.</summary>
        public int Looked { get; set; }

        // The levels it is at, the best and the worst level that has anything, and the width of its levels.
        int first = int.MaxValue, last = -1, lowest = int.MaxValue, highest = -1, shift = all.shift;
        List active = new(all.Chunk), free = null!;

        // What it has found for these levels since the chunk that it goes through was full.
        List coming = new(all.Chunk);

        // Chunks of the level it is at that are full, for itself and for others.
        readonly Lock gate = new();
        List? shared;
        long advertised = long.MaxValue;

        /// <summary>What to ask the cache for ahead of the rows that are taken.</summary>
        public NextRows Next { get; } = new();

        /// <summary>Lets a place wait.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Add(int fact, int row, uint word)
        {
            var key = word ^ all.flip;
            if (samples < Samples && key > now) Sample(key - now);
            Add((ulong)key << 32 | (all.firsts[fact] + (uint)row));
        }

        /// <summary>Counts what one link added to a key.</summary>
        void Sample(uint step)
        {
            added += step;
            samples++;
        }

        /// <summary>
        /// Makes the levels as wide as the sample says. That is once all links of a place have been gone along, or a place with very many, which are most of
        /// what is found first, would count as one with none.
        /// </summary>
        void Widen()
        {
            isSampled = true;
            var degree = Math.Max(1, (double)Looked / Math.Max(1, taken));
            var width = (int)Math.Round(Math.Log2(Math.Max(1, 2.0 * added / Samples / degree)));
            while (shift < width) Coarsen();
        }

        void Add(ulong entry)
        {
            var key = (uint)(entry >> 32);
            var level = (key < all.least ? 0 : key - all.least) >> shift;
            while (level >= MostLevels)
            {
                Coarsen();
                level >>= 1;
            }

            var at = (int)level;
            if (at >= first && at <= last)
            {
                if (active.Count == all.Chunk) AddFull(entry);
                else active.Entries[active.Count++] = entry;
                return;
            }

            if (at >= levels.Length) Array.Resize(ref levels, Math.Min(MostLevels, Math.Max(2 * levels.Length, at + 1)));
            var list = levels[at];
            if (list is null || list.Count == all.Chunk)
            {
                var next = Fresh();
                next.Next = list;
                levels[at] = list = next;
            }

            list.Entries[list.Count++] = entry;
            if (at < lowest) lowest = at;
            if (at > highest) highest = at;
        }

        /// <summary>Makes each level twice as wide, so that there are half as many.</summary>
        void Coarsen()
        {
            shift++;
            for (var i = 0; i < levels.Length; i++)
            {
                if (levels[i] is not { } list) continue;
                levels[i] = null;
                Put(list, i >> 1);
            }

            if (lowest != int.MaxValue) lowest >>= 1;
            highest >>= 1;
            if (first != int.MaxValue) (first, last) = (first >> 1, last >> 1);
        }

        // Chunks go behind the first one of their level, which may have room.
        void Put(List list, int level)
        {
            if (level >= levels.Length) Array.Resize(ref levels, Math.Min(MostLevels, Math.Max(2 * levels.Length, level + 1)));
            var end = list;
            while (end.Next is not null) end = end.Next;
            if (levels[level] is { } head)
            {
                end.Next = head.Next;
                head.Next = list;
            }
            else levels[level] = list;
        }

        /// <summary>The best key of a level.</summary>
        long KeyOf(int level) => all.least + ((long)level << shift);

        List Fresh()
        {
            var list = free;
            if (list is null) return new(all.Chunk);
            free = list.Next!;
            (list.Count, list.Read, list.Next) = (0, 0, null);
            return list;
        }

        /// <summary>
        /// Adds to the levels it is at when the chunk that it goes through is full. If most of that is done, the rest moves to its beginning. Otherwise what comes waits in a chunk of
        /// its own, which is for others only once it is full: a chunk with a few entries would cost more than those do, and mostly come back to this core.
        /// </summary>
        void AddFull(ulong entry)
        {
            var waiting = active.Count - active.Read;
            if (waiting <= active.Read)
            {
                Array.Copy(active.Entries, active.Read, active.Entries, 0, waiting);
                active.Entries[waiting] = entry;
                (active.Read, active.Count) = (0, waiting + 1);
                return;
            }

            if (coming.Count == all.Chunk) Share();
            coming.Entries[coming.Count++] = entry;
        }

        /// <summary>Lets others have what came.</summary>
        void Share()
        {
            var full = coming;
            coming = Fresh();
            lock (gate)
            {
                full.Next = shared;
                shared = full;
                Volatile.Write(ref advertised, KeyOf(first));
            }
        }

        List? Give()
        {
            lock (gate)
            {
                var list = shared;
                if (list is null) return null;
                shared = list.Next;
                if (shared is null) Volatile.Write(ref advertised, long.MaxValue);
                return list;
            }
        }

        /// <summary>Takes the next place to go on with, and waits for others as long as one of them may still find something.</summary>
        public bool Take(out int fact, out int row)
        {
            if (!isSampled && samples == Samples) Widen();
            while (true)
            {
                if (lowest < first && (active.Count > 0 || coming.Count > 0 || Volatile.Read(ref advertised) != long.MaxValue)) Better();
                if (active.Count == 0 && !Refill())
                {
                    (fact, row) = (0, 0);
                    return false;
                }

                if (Next.IsAsking) Ask();
                var entry = active.Entries[active.Read++];
                now = (uint)(entry >> 32);
                if (active.Read == active.Count) active.Read = active.Count = 0;
                var place = (uint)entry;
                fact = all.FactOf(place);
                row = (int)(place - all.firsts[fact]);

                // A better one has come since, which waits for itself.
                var held = all.words[fact];
                if (held.Length == 0 || ((uint)Volatile.Read(ref held[row]) ^ all.flip) == (uint)(entry >> 32))
                {
                    taken++;
                    return true;
                }
            }
        }

        void Ask()
        {
            if (active.Read + NextRows.Near >= active.Count) return;
            var close = (uint)active.Entries[active.Read + NextRows.Near];
            var fact = all.FactOf(close);
            Next.AskNear(fact, (int)(close - all.firsts[fact]));
            if (active.Read + NextRows.Far >= active.Count) return;
            var further = (uint)active.Entries[active.Read + NextRows.Far];
            fact = all.FactOf(further);
            Next.AskFar(fact, (int)(further - all.firsts[fact]), all.words[fact]);
        }

        /// <summary>Puts away what it was going through, because something better has come.</summary>
        void Better()
        {
            List? mine;
            lock (gate)
            {
                mine = shared;
                shared = null;
                Volatile.Write(ref advertised, long.MaxValue);
            }

            var worse = first;
            var held = active;
            active = Fresh();
            (first, last) = (int.MaxValue, -1);
            if (held.Count > 0) Keep(held, worse);
            else
            {
                held.Next = free;
                free = held;
            }

            if (coming.Count > 0)
            {
                Keep(coming, worse);
                coming = Fresh();
            }

            while (mine is not null)
            {
                var next = mine.Next;
                mine.Next = null;
                Keep(mine, worse);
                mine = next;
            }
        }

        void Keep(List list, int level)
        {
            Put(list, level);
            if (level < lowest) lowest = level;
            if (level > highest) highest = level;
        }

        /// <summary>Makes another chunk the one it goes through.</summary>
        bool Refill()
        {
            // All that there is to begin with is given out before anything is gone on with, so that each core knows what is best of its shares.
            while (Volatile.Read(ref all.given) < all.beginning.Length)
            {
                var from = Interlocked.Add(ref all.given, all.share) - all.share;
                for (var i = from; i < Math.Min(from + (long)all.share, all.beginning.Length); i++) Add(all.beginning[i]);
            }

            // What is of the levels it is at has gone into the chunk that it goes through, which must not be put aside.
            if (active.Count > 0) return true;
            if (coming.Count > 0)
            {
                (active, coming) = (coming, active);
                return true;
            }

            if (Volatile.Read(ref advertised) != long.MaxValue && Give() is { } own)
            {
                Use(own);
                return true;
            }

            while (lowest <= highest && levels[lowest] is null) lowest++;
            var isLeft = lowest <= highest;
            if (Steal(isLeft ? KeyOf(lowest) : long.MaxValue)) return true;
            if (isLeft)
            {
                // Levels after the best one too, until there is a chunk. All chunks but one are for whoever has nothing better.
                var (list, end, count) = ((List?)null, (List?)null, 0);
                first = lowest;
                for (var level = lowest; level <= highest && count < all.Chunk; level++)
                {
                    if (levels[level] is not { } chunks) continue;
                    levels[level] = null;
                    (last, lowest) = (level, level + 1);
                    if (end is null) list = end = chunks;
                    else end.Next = chunks;
                    for (count += end.Count; end.Next is not null; end = end.Next) count += end.Next.Count;
                }

                if (list!.Next is { } rest)
                    lock (gate)
                    {
                        end!.Next = shared;
                        shared = rest;
                        Volatile.Write(ref advertised, KeyOf(first));
                    }

                Use(list);
                return true;
            }

            Interlocked.Increment(ref all.idle);
            for (var wait = new SpinWait(); ; wait.SpinOnce(-1))
            {
                // Whoever is idle has nothing left. So if all are, nothing is left anywhere.
                if (Volatile.Read(ref all.idle) >= Volatile.Read(ref all.joined) || all.isOver) return false;
                if (Best() is null) continue;
                Interlocked.Decrement(ref all.idle);
                if (Steal(long.MaxValue)) return true;
                Interlocked.Increment(ref all.idle);
            }
        }

        void Use(List list)
        {
            System.Diagnostics.Debug.Assert(active.Count == 0);
            list.Next = null;
            active.Next = free;
            free = active;
            active = list;
        }

        Core? Best()
        {
            Core? best = null;
            var key = long.MaxValue;
            var start = number + 1;
            for (var i = 0; i < all.cores.Length; i++)
                if (Volatile.Read(ref all.cores[(start + i) % all.cores.Length]) is { } other && other != this && Volatile.Read(ref other.advertised) is var its && its < key)
                    (best, key) = (other, its);
            return best;
        }

        /// <summary>Takes a chunk of better keys than the given one from whoever has it.</summary>
        bool Steal(long than)
        {
            if (Best() is not { } other || Volatile.Read(ref other.advertised) is var key && key >= than || other.Give() is not { } list) return false;
            var level = (key - all.least) >> shift;
            while (level >= MostLevels)
            {
                Coarsen();
                level >>= 1;
            }

            first = last = (int)level;
            Use(list);
            return true;
        }
    }
}
