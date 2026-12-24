using System.Numerics;
using Canopy.Parallel;

namespace Canopy.Cpu;

// A fact that is searched for from many starts at once: one search for each value of the parameter, each apart from all the others, over the rows
// of the fact's own key. So each needs a bit and a word for each row only, and what it finds comes out in the order of the rows. With at least as
// many searches as cores, each core takes one search after another. Otherwise all cores take part in each.

partial class CpuRun
{
    /// <summary>What one search has found: its rows in order, and their values if the fact has any.</summary>
    readonly record struct Hits(int Parameter, int[] Rows, int[]? Words);

    protected void Search(Push push)
    {
        var fact = push.Spreads[0];
        var rows = counts[fact.Rows];
        var (keys, words) = StartsOf();
        var firsts = new List<int>();
        for (var i = 0; i < keys.Length; i++)
            if (i == 0 || keys[i] >> 32 != keys[i - 1] >> 32) firsts.Add(i);
        firsts.Add(keys.Length);
        var searches = firsts.Count - 1;
        var found = new Hits[searches];
        columns.Frontier = [];

        if (workers.Count == 1 || searches >= workers.Count)
        {
            var next = -1;
            workers.Each(Math.Min(workers.Count, searches), _ =>
            {
                var one = new Searching(this, push, rows);
                for (int i; (i = Interlocked.Increment(ref next)) < searches;) found[i] = one.Run(keys.AsSpan(firsts[i]..firsts[i + 1]), words.AsSpan(firsts[i]..firsts[i + 1]));
            });
        }
        else
        {
            // The columns that the commands before have filled serve one search after another, on which all cores go.
            var together = push with { Searches = -1 };
            var (bits, values) = (columns.Narrow(fact.Known), fact.Words < 0 ? null : columns.Narrow(fact.Words));
            for (var i = 0; i < searches; i++)
            {
                var spread = new CpuSpread { Left = int.MaxValue };
                Begin(spread, bits, values, fact.IsSmallest, rows, keys.AsSpan(firsts[i]..firsts[i + 1]), words.AsSpan(firsts[i]..firsts[i + 1]));
                columns.Frontier = [spread];
                Execute(together);
                found[i] = Collect((int)(keys[firsts[i]] >> 32), bits, values, fact.IsSmallest, null);
            }
        }

        var before = new long[searches];
        for (var i = 0; i < searches; i++) before[i] = found[i].Rows.Length;
        var total = counts[push.Found] = checked((int)Workers.Accumulate(before));
        New(push.Parameters, total);
        New(push.Rows, total);
        if (push.Values >= 0) New(push.Values, total);
        var (parameters, places) = (columns.Narrow(push.Parameters), columns.Narrow(push.Rows));
        var results = push.Values >= 0 ? columns.Narrow(push.Values) : null;
        workers.In(total > 1 << 14).Each(searches, i =>
        {
            var (hits, at) = (found[i], (int)before[i]);
            parameters.AsSpan(at, hits.Rows.Length).Fill(hits.Parameter);
            hits.Rows.CopyTo(places, at);
            hits.Words?.CopyTo(results!, at);
        });

        // What each search begins with, by parameter and row.
        (long[] Keys, uint[] Words) StartsOf()
        {
            var parts = columns.Frontier;
            var all = parts.Sum(p => p.Starts.Count);
            var (keys, words) = (new long[all], new uint[all]);
            var at = 0;
            foreach (var part in parts)
                foreach (var (key, word) in part.Starts)
                    (keys[at], words[at++]) = (key, word);
            Array.Sort(keys, words);
            return (keys, words);
        }
    }

    static void Begin(CpuSpread spread, int[] bits, int[]? values, bool isSmallest, int rows, ReadOnlySpan<long> keys, ReadOnlySpan<uint> words)
    {
        for (var i = 0; i < keys.Length; i++)
        {
            var row = (int)keys[i];
            if (values is null) spread.Reach(bits, rows, 0, row);
            else if (isSmallest) spread.Lower(bits, rows, 0, row, values, words[i]);
            else spread.Raise(bits, rows, 0, row, values, words[i]);
        }
    }

    /// <summary>Takes what a search has found, and leaves the bits and values as they were before it.</summary>
    /// <param name="touched">The rows that have a bit, in any order, if they were noted and are few.</param>
    static Hits Collect(int parameter, int[] bits, int[]? values, bool isSmallest, List<int>? touched)
    {
        int[] rows;
        if (touched is not null && touched.Count < bits.Length / 8)
        {
            touched.Sort();
            rows = [.. touched];
        }
        else
        {
            var count = 0;
            foreach (var word in bits) count += BitOperations.PopCount((uint)word);
            rows = new int[count];
            for (var (i, at) = (0, 0); i < bits.Length; i++)
                for (var word = (uint)bits[i]; word != 0; word &= word - 1) rows[at++] = 32 * i + BitOperations.TrailingZeroCount(word);
        }

        var words = values is null ? null : new int[rows.Length];
        for (var i = 0; i < rows.Length; i++)
        {
            var row = rows[i];
            bits[row >> 5] = 0;
            if (values is null) continue;
            words![i] = values[row];
            values[row] = isSmallest ? -1 : 0;
        }

        return new(parameter, rows, words);
    }

    /// <summary>One core's searches, one after another, with bits and values of its own.</summary>
    sealed class Searching
    {
        readonly Push push;
        readonly CpuKernel kernel;
        readonly CpuColumns own;
        readonly int rows;
        readonly int[] bits;
        readonly int[]? values;
        readonly bool isSmallest, isOrdered;
        readonly List<int> touched = [];
        readonly List<long> found = [], later = [];
        readonly List<(int Fact, long Entry)> best = [];
        readonly CpuSpread spread;
        readonly CpuRows made;
        int[] next = new int[256];

        public Searching(CpuRun run, Push push, int rows)
        {
            this.push = push;
            this.rows = rows;
            var fact = push.Spreads[0];
            kernel = run.program.Cpu[push.Kernel];
            bits = new int[(rows + 31) / 32];
            if (fact.Words >= 0)
            {
                values = new int[rows];
                if (fact.IsSmallest) values.AsSpan().Fill(-1);
            }

            isSmallest = fact.IsSmallest;
            isOrdered = push.Improving >= 0 && run.counts[push.Improving] == 0;
            own = run.columns.With(values is null ? [(fact.Known, bits)] : [(fact.Known, bits), (fact.Words, values)]);
            spread = new CpuSpread { Left = int.MaxValue, Touched = touched, Found = values is null ? [] : [found] };
            made = new CpuRows("") { Spread = spread };
        }

        public Hits Run(ReadOnlySpan<long> keys, ReadOnlySpan<uint> words)
        {
            touched.Clear();
            spread.Left = int.MaxValue;
            Begin(spread, bits, values, isSmallest, rows, keys, words);
            if (values is null) kernel(own, 0, 0, made);
            else if (isOrdered) InOrder();
            else InRounds();
            return Collect((int)(keys[0] >> 32), bits, values, isSmallest, touched);
        }

        /// <summary>Goes on with exactly the best that waits, so each row is gone on with once.</summary>
        void InOrder()
        {
            var waiting = new MonotoneQueue(!isSmallest);
            while (true)
            {
                foreach (var entry in found) waiting.Add(0, entry);
                found.Clear();
                if (waiting.Take(best).Count == 0) return;
                if (2 * best.Count > next.Length) next = new int[4 * best.Count];
                var count = 0;
                foreach (var (_, entry) in best) count = Choose(entry, count);
                if (count > 0) GoOn(count);
            }
        }

        /// <summary>Goes on with all that is new, where a better value may still come of a worse one.</summary>
        void InRounds()
        {
            while (found.Count > 0)
            {
                later.Clear();
                later.AddRange(found);
                found.Clear();
                if (2 * later.Count > next.Length) next = new int[4 * later.Count];
                var count = 0;
                foreach (var entry in later) count = Choose(entry, count);
                if (count > 0) GoOn(count);
            }
        }

        // A row may have got a better value since, which waits for itself.
        int Choose(long entry, int count)
        {
            var row = BestFirst.PlaceOf(entry);
            if ((uint)values![row] != (uint)entry) return count;
            (next[count], next[count + 1]) = (0, row);
            return count + 2;
        }

        void GoOn(int count)
        {
            spread.Give(new(next, 0, count));
            spread.Left = int.MaxValue;
            kernel(own, 0, 0, made);
        }
    }
}
