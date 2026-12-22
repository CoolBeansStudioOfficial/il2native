using Canopy.Parallel;

namespace Canopy.Cpu;

/// <summary>
/// Lets a repeat go on with its best values first, where no value can lead to a better one. Then most values are final when
/// they are gone on with, and not each of them again and again as it improves. The others wait. Once none of the better
/// ones is left, the best part of what waits is next: at least so many that the cores have enough to do.
/// </summary>
sealed class BestFirst(Grown[] facts, bool isLargest, Workers workers)
{
    const int Samples = 256;

    /// <summary>How many facts should be gone on with together.</summary>
    readonly int enough = workers.Count == 1 ? 128 : 1024 * workers.Count;

    /// <summary>For each fact the places that wait. One may be there although it was gone on with since.</summary>
    readonly int[][] waiting = [.. facts.Select(_ => Array.Empty<int>())];

    /// <summary>For each place the value that it was last gone on with, one more than that so that zero is none, and whether it waits.</summary>
    readonly (long Done, bool Waits)[][] states = [.. facts.Select(_ => Array.Empty<(long, bool)>())];

    /// <summary>Values up to this one are gone on with at once.</summary>
    uint limit;

    uint RankOf(int fact, int place) => isLargest ? ~facts[fact].ValueAt(place) : facts[fact].ValueAt(place);

    /// <summary>Leaves of what is new only what should be gone on with now.</summary>
    public void Choose()
    {
        var near = new int[facts.Length][];
        for (var f = 0; f < facts.Length; f++)
        {
            if (states[f].Length < facts[f].Count) Array.Resize(ref states[f], Math.Max(facts[f].Count, 2 * states[f].Length));
            var (now, later) = Divide(f, facts[f].New);
            (near[f], waiting[f]) = (now, later.Length == 0 ? waiting[f] : [.. waiting[f], .. later]);
        }

        while (near.All(n => n.Length == 0) && waiting.Any(w => w.Length > 0))
        {
            limit = NextLimit();
            for (var f = 0; f < facts.Length; f++)
            {
                foreach (var place in waiting[f]) states[f][place].Waits = false;
                (near[f], waiting[f]) = Divide(f, waiting[f]);
            }
        }

        for (var f = 0; f < facts.Length; f++) facts[f].GoOnWith(near[f]);
    }

    /// <summary>Divides places, each of which is there once, into those to go on with and those that begin to wait.</summary>
    (int[] Near, int[] Waiting) Divide(int fact, int[] places)
    {
        var (near, later) = (new List<int>[workers.PartsOf(places.Length)], new List<int>[workers.PartsOf(places.Length)]);
        workers.For(places.Length, (part, from, to) =>
        {
            var (now, rest) = (near[part] = [], later[part] = []);
            for (var i = from; i < to; i++)
            {
                ref var state = ref states[fact][places[i]];
                var rank = RankOf(fact, places[i]);
                if (state.Done == rank + 1L) continue;
                if (rank <= limit)
                {
                    state.Done = rank + 1L;
                    now.Add(places[i]);
                }
                else if (!state.Waits)
                {
                    state.Waits = true;
                    rest.Add(places[i]);
                }
            }
        });
        return ([.. near.SelectMany(n => n)], [.. later.SelectMany(l => l)]);
    }

    /// <summary>A limit that lets about enough of what waits go on, judged by some of it.</summary>
    uint NextLimit()
    {
        var all = waiting.Sum(w => w.Length);
        var ranks = new List<uint>();
        for (var f = 0; f < facts.Length; f++)
            for (var i = 0L; i < waiting[f].Length; i += Math.Max(all / Samples, 1))
                ranks.Add(RankOf(f, waiting[f][(int)i]));
        ranks.Sort();
        return ranks[(int)Math.Min((long)enough * ranks.Count / all, ranks.Count - 1)];
    }
}
