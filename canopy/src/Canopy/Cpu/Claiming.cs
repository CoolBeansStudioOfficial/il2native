using System.Numerics;
using Canopy.Parallel;
using Canopy.Scalar;

namespace Canopy.Cpu;

// Facts that kernels put into the table while they make them. A core writes rows into a chunk of its own, and after a batch of them
// looks each for in the table, with memory bringing many places at once. A row whose fact is new, or better than the best one known,
// claims the place of its fact and stays; all others are written over by the next ones. So what is made twice is never kept, however
// often a round makes it. A place that is claimed holds the number of the chunk and of the row in it, below the number that stands
// for no row. The next merge gives the facts that were claimed their rows. Which core claims a fact first depends on the threads,
// as the number of its row does, and means nothing.
sealed partial class Grown
{
    int ChunkBits => workers.Bounds.ClaimChunkBits;
    int ChunkRows => 1 << ChunkBits;
    int Batch => workers.Bounds.ClaimBatch;

    /// <summary>How far apart what each core writes often is.</summary>
    const int Apart = 16;

    /// <summary>The slots as they are when no kernel changes how many there are.</summary>
    sealed record Seen(long[] Slots, int Mask);

    volatile Seen? seen;

    /// <summary>Rows that claimed their places, one after another.</summary>
    sealed class Chunk(int number, Array[] columns, int[][] words, CpuColumns view, int[] hashes)
    {
        public readonly int Number = number;
        public readonly Array[] Columns = columns;
        public readonly int[][] Words = words;

        /// <summary>The columns as the kernel that makes the words of candidates reads and writes them.</summary>
        public readonly CpuColumns View = view;

        public readonly int[] Hashes = hashes;
        public int Rows;
    }

    Chunk[] chunks = new Chunk[16];
    int allocated, used;
    Claimer?[] claimers = [];
    CpuKernel wordsOfClaims = null!;
    readonly Lock forChunks = new(), forSlots = new();

    /// <summary>How many places are claimed, but for those of the batch that each core is at.</summary>
    readonly int[] claimed = new int[2 * Apart];

    int[] busy = [];
    int atOnce, isGrowing;
    Moving? moving;
    readonly List<long[]> retired = [];

    bool HasClaims => used > 0;

    /// <summary>For each kernel that claims, how many rows it made for each that it went over the last time, up to the most that counts.</summary>
    readonly Dictionary<CpuKernel, int> fans = [];

    /// <summary>How many times as many rows as usual a kernel has work for, at most.</summary>
    int MostFan => workers.Bounds.ClaimFan;

    /// <summary>How many times as much work a row is for a kernel as for one that only writes what it makes. Without knowing, one.</summary>
    public int FanOf(CpuKernel kernel) => fans.GetValueOrDefault(kernel, 1);

    public void Learn(CpuKernel kernel, int rows, long made) => fans[kernel] = (int)Math.Clamp(made / Math.Max(rows, 1), 1, MostFan);

    /// <summary>Says which kernel makes the words of claimed rows, and in how many parts they will come.</summary>
    public void BeginClaims(CpuKernel words, int parts)
    {
        // A round often finds about as much that is new as the one before. Slots for that are cheaper made now than while kernels wait.
        var likely = (long)counts[merge.KnownRows] + 2L * counts[merge.NewRows];
        if (likely < MostSlots / 2 && 2 * likely > mask + 1) MakeSlots(likely);
        wordsOfClaims = words;
        atOnce = Math.Min(parts, workers.Count);
        if (claimers.Length >= parts) return;
        Array.Resize(ref claimers, parts);
        Array.Resize(ref busy, parts * Apart);
    }

    public Claimer ClaimerOf(int part) => claimers[part] ??= new(this, part);

    Chunk NextChunk()
    {
        lock (forChunks)
        {
            if (used == allocated)
            {
                Array[] rows = [.. first.Known.Select(c => columns[c] is long[] ? (Array)arrays.Rent<long>(ChunkRows) : arrays.Rent<int>(ChunkRows))];
                int[][] made = [.. sameAs.Select(same => same >= 0 ? (int[])rows[same] : arrays.Rent<int>(ChunkRows))];
                var view = new CpuColumns(columns.Length, counts);
                for (var c = 0; c < rows.Length; c++) view[first.From[c]] = rows[c];
                for (var w = 0; w < made.Length; w++) view[first.Words[w]] = made[w];
                if (allocated == chunks.Length)
                {
                    var more = new Chunk[2 * allocated];
                    chunks.CopyTo(more, 0);
                    Volatile.Write(ref chunks, more);
                }

                chunks[allocated] = new(allocated, rows, made, view, arrays.Rent<int>(ChunkRows));
                allocated++;
            }

            var chunk = chunks[used++];
            chunk.Rows = 0;
            return chunk;
        }
    }

    /// <summary>What one part of a kernel's rows claims with.</summary>
    internal sealed class Claimer(Grown table, int part)
    {
        Chunk? chunk;
        long made;
        public readonly List<(int Candidate, int Row)> Contenders = [];

        public int Columns => table.first.Known.Length;

        public void Begin(CpuRows rows)
        {
            made = 0;
            GoOn(rows, 0);
        }

        /// <summary>Claims the rows that came since the last time, and says where the next ones go.</summary>
        public void Take(CpuRows rows, int more)
        {
            Claim(rows.Count);
            GoOn(rows, more);
        }

        /// <returns>How many rows the kernel made.</returns>
        public long End(CpuRows rows)
        {
            Claim(rows.Count);
            return made;
        }

        /// <summary>Forgets the chunk, which a merge has taken.</summary>
        public void Forget() => chunk = null;

        void GoOn(CpuRows rows, int more)
        {
            var room = Math.Max(table.Batch, more);
            if (chunk is null || table.ChunkRows - chunk.Rows < room) chunk = table.NextChunk();
            rows.GoOn(chunk.Columns, chunk.Rows, Math.Min(chunk.Rows + room, table.ChunkRows));
        }

        void Claim(int end)
        {
            var (claim, from) = (chunk!, chunk!.Rows);
            if (end == from) return;
            made += end - from;
            foreach (var same in table.sameAs)
                if (same < 0)
                {
                    table.wordsOfClaims(claim.View, from, end, null!);
                    break;
                }

            table.Enter(part);
            try
            {
                claim.Rows = table.Claim(claim, from, end, Contenders);
                if (claim.Rows > from) Interlocked.Add(ref table.claimed[Apart], claim.Rows - from);
            }
            finally
            {
                Volatile.Write(ref table.busy[part * Apart], 0);
            }
        }
    }

    /// <summary>Says that a core is at the slots, once there are enough of them for a batch of each.</summary>
    void Enter(int part)
    {
        while (true)
        {
            Interlocked.Exchange(ref busy[part * Apart], 1);
            if (Volatile.Read(ref isGrowing) == 0)
            {
                var needed = 2 * ((long)counts[merge.KnownRows] + Volatile.Read(ref claimed[Apart]) + (long)atOnce * Batch);
                if (needed <= mask + 1) return;
                if (mask + 1 == MostSlots)
                {
                    if (needed / 2 < MostSlots) return;
                    Volatile.Write(ref busy[part * Apart], 0);
                    throw new RunStopped(RunStatus.NeedsMoreRoom, $"The run needs a table of {needed / 2} rows that a hash finds.");
                }

                Volatile.Write(ref busy[part * Apart], 0);
                Enlarge(needed);
                continue;
            }

            Volatile.Write(ref busy[part * Apart], 0);
            Volatile.Read(ref moving)?.Work();
            var wait = new SpinWait();
            while (Volatile.Read(ref isGrowing) != 0) wait.SpinOnce();
        }
    }

    /// <summary>
    /// Gives more slots while kernels run. One core stops the others from coming to them, and waits for those that are there. Those that
    /// come meanwhile help to move.
    /// </summary>
    void Enlarge(long needed)
    {
        lock (forSlots)
        {
            if (needed <= mask + 1) return;
            var size = (int)BitOperations.RoundUpToPowerOf2((uint)Math.Min(Math.Max(Math.Max(needed, 2L * (mask + 1)), 16), MostSlots));
            Interlocked.Exchange(ref isGrowing, 1);
            var wait = new SpinWait();
            for (var i = 0; i < busy.Length; i += Apart)
                while (Volatile.Read(ref busy[i]) != 0)
                    wait.SpinOnce();
            try
            {
                var move = new Moving(this, slots, mask + 1, arrays.Rent<long>(size), size);
                Volatile.Write(ref moving, move);
                move.Work();
                while (!move.IsDone) wait.SpinOnce();
                if (slots.Length > 0) retired.Add(slots);
                (slots, mask) = (move.Larger, size - 1);
                seen = new(slots, mask);
                moving = null;
            }
            finally
            {
                Volatile.Write(ref isGrowing, 0);
            }
        }
    }

    /// <summary>Slots that move into more of them, a part at a time.</summary>
    sealed class Moving(Grown table, long[] old, int before, long[] larger, int size)
    {
        const int Parts = 64;
        int filling, filled, moving, moved;

        public long[] Larger => larger;

        public bool IsDone => Volatile.Read(ref moved) == Parts;

        public void Work()
        {
            for (int part; (part = Interlocked.Increment(ref filling) - 1) < Parts; Interlocked.Increment(ref filled))
                larger.AsSpan(Workers.FirstOf(part, Parts, size), Workers.FirstOf(part + 1, Parts, size) - Workers.FirstOf(part, Parts, size)).Fill(Free);
            var wait = new SpinWait();
            while (Volatile.Read(ref filled) < Parts) wait.SpinOnce();
            for (int part; (part = Interlocked.Increment(ref moving) - 1) < Parts; Interlocked.Increment(ref moved))
                for (var i = Workers.FirstOf(part, Parts, before); i < Workers.FirstOf(part + 1, Parts, before); i++)
                {
                    var slot = old[i];
                    if (slot == Free) continue;
                    var at = (int)table.HashOf(slot) & (size - 1);
                    while (Interlocked.CompareExchange(ref larger[at], slot, Free) != Free) at = (at + 1) & (size - 1);
                }
        }
    }

    /// <summary>Looks for the facts of some rows of a chunk, and keeps those that are new or better, one after another.</summary>
    /// <returns>How many rows the chunk has then.</returns>
    int Claim(Chunk chunk, int from, int to, List<(int Candidate, int Row)> contenders)
    {
        var (table, last, candidate, kept) = (slots, mask, chunk.Words, from);
        var sizes = isSet && isDirect && merge.Limit > 0 ? columns.Narrow(merge.Count) : null;
        Span<uint> hashes = stackalloc uint[AtOnce];
        for (var start = from; start < to; start += AtOnce)
        {
            var some = hashes[..Math.Min(AtOnce, to - start)];
            some.Fill(17u);
            for (var w = 0; w < identity; w++)
            {
                var word = candidate[w].AsSpan(start, some.Length);
                for (var i = 0; i < word.Length; i++) some[i] = Mix(some[i], word[i]);
            }

            for (var i = 0; i < some.Length; i++) some[i] = Finish(some[i]);
            Fetch(System.Runtime.InteropServices.MemoryMarshal.Cast<uint, int>(some));
            for (var i = start; i < start + some.Length; i++)
            {
                // Nothing can be added to a set that is unknown.
                if (sizes is not null && ((int[])chunk.Columns[0])[i] is var key && (uint)key < (uint)sizes.Length && sizes[key] < 0) continue;
                var hash = some[i - start];
                if (isExact)
                {
                    // Nobody reads a row of a chunk through such a slot, so it may be moved after it has claimed one.
                    if (Put(table, last, hash, Key(candidate[0][i], candidate[1][i]))) Move(chunk, i, kept++);
                    continue;
                }

                var tag = identity == 1 ? candidate[0][i] : (int)hash;
                var id = chunk.Number << ChunkBits | kept;
                for (var at = (int)hash & last;; at = (at + 1) & last)
                {
                    ref var place = ref table[at];
                    var held = Volatile.Read(ref place);
                    if ((int)held == Nothing)
                    {
                        Move(chunk, i, kept);
                        held = Interlocked.CompareExchange(ref place, Slot(tag, CandidateOf(id)), held);
                        if ((int)held == Nothing)
                        {
                            chunk.Hashes[kept++] = (int)hash;
                            break;
                        }
                    }

                    var row = (int)held;
                    if ((int)(held >> 32) != tag || (identity > 1 && !IsClaimedAs(row, chunk, i))) continue;
                    if (!isValued) break;
                    ref var now = ref RowIn(ref place);
                    while (row < Nothing && IsBetterClaim(row, chunk, i))
                    {
                        Move(chunk, i, kept);
                        var other = Interlocked.CompareExchange(ref now, CandidateOf(id), row);
                        if (other == row)
                        {
                            chunk.Hashes[kept++] = (int)hash;
                            break;
                        }

                        row = other;
                    }

                    // A better one than what is known of a row waits for the merge, which decides between all of them.
                    if (row >= 0 && IsBetterClaim(row, chunk, i))
                    {
                        Move(chunk, i, kept);
                        contenders.Add((id, row));
                        chunk.Hashes[kept++] = (int)hash;
                    }

                    break;
                }
            }
        }

        return kept;
    }

    static void Move(Chunk chunk, int from, int to)
    {
        if (from == to) return;
        foreach (var column in chunk.Columns)
            if (column is int[] narrow) narrow[to] = narrow[from];
            else ((long[])column)[to] = ((long[])column)[from];
        for (var w = 0; w < chunk.Words.Length; w++) chunk.Words[w][to] = chunk.Words[w][from];
    }

    /// <summary>The words that a place holds: those of a row, or of a row of a chunk that claimed it.</summary>
    (int[][] Words, int At) Held(int row)
    {
        if (row >= 0) return (words, row);
        var id = CandidateOf(row);
        return (Volatile.Read(ref chunks)[id >> ChunkBits].Words, id & (ChunkRows - 1));
    }

    bool IsClaimedAs(int row, Chunk chunk, int i)
    {
        var (held, at) = Held(row);
        for (var w = 0; w < identity; w++)
            if (held[w][at] != chunk.Words[w][i])
                return false;
        return true;
    }

    bool IsBetterClaim(int row, Chunk chunk, int i)
    {
        var (held, at) = Held(row);
        for (var w = merge.KeyWords; w < all; w++)
        {
            var order = ((uint)chunk.Words[w][i]).CompareTo((uint)held[w][at]);
            if (order == 0) continue;
            if (merge.Combine != GrownCombine.Only) return order > 0 == (merge.Combine == GrownCombine.Largest);
            isBroken = true;
            return false;
        }

        return false;
    }

    /// <summary>Gives the facts that were claimed their rows.</summary>
    /// <returns>How many rows there are, and which of those before got better.</returns>
    (int After, int[] Improved) AddClaimed(int before)
    {
        // Which rows of the chunks still have their places. One that a better one replaced has none, nor has one for a row that is known.
        var (parts, table) = (used, slots);
        var found = new long[parts];
        workers.Each(parts, c =>
        {
            var chunk = chunks[c];
            if (isExact)
            {
                found[c] = chunk.Rows;
                return;
            }

            var places = chunk.Hashes;
            for (var i = 0; i < chunk.Rows; i++)
            {
                if ((i & (AtOnce - 1)) == 0) Fetch(places.AsSpan(i, Math.Min(AtOnce, chunk.Rows - i)));
                var (at, held) = (places[i] & mask, CandidateOf(chunk.Number << ChunkBits | i));
                while ((int)table[at] != held && (int)table[at] != Nothing) at = (at + 1) & mask;
                places[i] = (int)table[at] == held ? at : -1;
                if (places[i] >= 0) found[c]++;
            }
        });
        var after = checked(before + (int)Workers.Accumulate(found));
        MakeRoom(before, after, after);
        workers.Each(parts, c =>
        {
            var chunk = chunks[c];
            var row = before + (int)found[c];
            Span<int> winners = stackalloc int[AtOnce];
            for (var (i, some) = (0, 0); i < chunk.Rows; i++)
            {
                if (isExact || chunk.Hashes[i] >= 0) winners[some++] = i;
                if (some < AtOnce && i + 1 < chunk.Rows) continue;
                for (var k = 0; !isExact && k < some; k++) RowIn(ref table[chunk.Hashes[winners[k]]]) = row + k;
                CopyRows(chunk, row, winners[..some]);
                (row, some) = (row + some, 0);
            }
        });

        var improved = Contend(before);
        used = claimed[Apart] = 0;
        foreach (var claimer in claimers) claimer?.Forget();
        foreach (var held in retired) arrays.Return(held);
        retired.Clear();
        return (after, improved);
    }

    /// <summary>Gives rows one after another the words and columns of some rows of a chunk.</summary>
    void CopyRows(Chunk chunk, int row, ReadOnlySpan<int> rows)
    {
        for (var c = 0; c < merge.Known.Length; c++)
            if (chunk.Columns[c] is int[] narrow) Copy(narrow, columns.Narrow(merge.Known[c]), rows);
            else Copy((long[])chunk.Columns[c], columns.Wide(merge.Known[c]), rows);
        for (var w = StoredFrom; w < all; w++)
            if (sameAs[w] < 0)
                Copy(chunk.Words[w], words[w], rows);

        void Copy<T>(T[] from, T[] to, ReadOnlySpan<int> some)
        {
            var target = to.AsSpan(row, some.Length);
            for (var i = 0; i < target.Length; i++) target[i] = from[some[i]];
        }
    }

    /// <summary>Gives rows that were known the best of the better values that were claimed for them.</summary>
    int[] Contend(int before)
    {
        (int Candidate, int Row)[] every = [.. claimers.SelectMany(c => c?.Contenders ?? [])];
        if (every.Length == 0) return [];
        foreach (var claimer in claimers) claimer?.Contenders.Clear();

        // Their columns and words are put next to each other, as candidates have them.
        for (var c = 0; c < incoming.Length; c++)
        {
            var isWide = chunks[0].Columns[c] is long[];
            Array column = isWide ? new long[every.Length] : new int[every.Length];
            for (var i = 0; i < every.Length; i++)
            {
                var (chunk, at) = (chunks[every[i].Candidate >> ChunkBits], every[i].Candidate & (ChunkRows - 1));
                if (isWide) ((long[])column)[i] = ((long[])chunk.Columns[c])[at];
                else ((int[])column)[i] = ((int[])chunk.Columns[c])[at];
            }

            incoming[c] = column;
        }

        for (var w = 0; w < all; w++)
        {
            given[w] = new int[every.Length];
            for (var i = 0; i < every.Length; i++) given[w][i] = chunks[every[i].Candidate >> ChunkBits].Words[w][every[i].Candidate & (ChunkRows - 1)];
        }

        return Improve(before, [[.. every.Select((one, i) => (i, one.Row))]]);
    }

    void ReleaseClaims()
    {
        for (var c = 0; c < allocated; c++)
        {
            var chunk = chunks[c];
            foreach (var column in chunk.Columns) arrays.Return(column);
            for (var w = 0; w < all; w++)
                if (sameAs[w] < 0)
                    arrays.Return(chunk.Words[w]);
            arrays.Return(chunk.Hashes);
        }

        foreach (var held in retired) arrays.Return(held);
    }
}
