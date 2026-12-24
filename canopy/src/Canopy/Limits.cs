using Canopy.Parallel;

namespace Canopy;

/// <summary>What is known about how good a method is.</summary>
public enum Standing
{
    /// <summary>No method can do with less than a constant factor of its work.</summary>
    Proven,

    /// <summary>No better one was found, and neither was a proof that there is none.</summary>
    BestKnown,
}

/// <summary>One kind of operation that a run was made of, and how close it is to the least work that could do it.</summary>
/// <param name="Name">The operation.</param>
/// <param name="Times">How many of them the program has. Those in a repeat count once.</param>
/// <param name="Least">The least that any method has to do.</param>
/// <param name="Method">What this one does.</param>
/// <param name="Source">Where the limit or the method was proven or measured, unless it is plain to see.</param>
/// <param name="Depth">The most steps of it that must happen one after another, however many threads there are.</param>
public sealed record Operation(string Name, int Times, string Least, string Method, Standing Standing, string? Source, string Depth);

static class Limits
{
    const string EachRow = "look at each row once, because any of them could change the result";

    public static IReadOnlyList<Operation> Of(Schedule schedule, Backend on) =>
        [.. All(schedule.Commands).Select(c => (Name: c.GetType().Name, Limit: Of(c, on))).Where(c => c.Limit is not null).GroupBy(c => c)
            .Select(g => new Operation(g.Key.Name, g.Count(), g.Key.Limit!.Value.Least, g.Key.Limit.Value.Method, g.Key.Limit.Value.Standing, g.Key.Limit.Value.Source, g.Key.Limit.Value.Depth))
            .OrderByDescending(o => o.Standing).ThenBy(o => o.Name, StringComparer.Ordinal)];

    static IEnumerable<Command> All(IEnumerable<Command> commands) => commands.SelectMany(c => c is Loop loop ? All(loop.Body).Prepend(c) : [c]);

    // Rounds. Every known way to need fewer of them adds links that skip some, and that alone cannot make them few.
    const string FewerRounds =
        "The fewest rounds known for about linear work are the square root of the number of rows: Jambulapati, Liu and Sidford, arXiv 1905.08841, and arXiv 2605.03892 for dense graphs. "
        + "Added links alone cannot bring them below its 2/9th power, as arXiv 2605.03892 cites. No proof was found for all methods";

    // Depths that several operations share.
    const string Constant = "a constant number, for rows do not wait for each other";
    const string Total = "the logarithm of the number of rows, which combining totals up a tree takes. On processors, a core's share of the rows and then one step for each core";
    const string Tiles = "as many as there are tiles of rows, because each waits for the one before it";
    const string Waits = "as many rounds as the longest chain of facts that wait for each other";
    const string Height = "the height of the tree, the longest chain of rows that wait for each other";
    const string Doubling = "the logarithm of the number of rows, because each round doubles the distance";

    const string LocalSearch = ". Letting each thread go on for several steps is the fastest known in practice: Dong, Gu, Sun and Wang, arXiv 2404.17101";

    /// <summary>The limit of a command, or null for one that only keeps books.</summary>
    public static (string Depth, string Least, string Method, Standing Standing, string? Source)? Of(Command command, Backend on)
    {
        return command switch
        {
            Along => Proven("one core goes over all rows. Several go over their shares, and then one step for each core", EachRow, "one pass on one core, and on several a second one that first finds what is carried to each core's rows"),
            Fold when on == Backend.Cuda => Proven(Tiles, EachRow, "one pass for every state at once, in which each tile of rows waits for what the one before it carries, and the same again if so much memory is in use that its results find no room", "Merrill and Garland, NVR-2016-002"),
            Fold => Proven("the rows of a tile in each of two passes, and one step for each tile divided by the threads that share them", EachRow, "two passes, each for every state at once, and one step for each 1,024 rows shared by 256 threads"),
            Apply or Count or Mark => Proven(Constant, EachRow, "one look at each row"),
            Produce => BestKnown(
                "as many steps as one row leads to matches, which one thread goes over",
                "look at each row and each match once, or what a circle of joins can have at most",
                "no row is gone over that leads to nothing, and in a circle each row takes the shorter way. Without circles that is proven to be the least if results keep what the rows were joined by. "
                + "Where they do not, many matches can give one result. The CPU then finds pairs as bits if a rule joins two sides, and otherwise a method that needs fewer steps in the worst case is proven but not used. "
                + "It is proven for the worst case of a single circle too. For inputs with few results in it, better may be possible, and for several circles through each other this is not proven",
                "Yannakakis, VLDB 1981, without circles, and Hu, arXiv 2406.05536, for results that leave out what rows were joined by. Ngo, Porat, Re and Rudra, arXiv 1203.1952, with circles"),
            Emplace => Proven(Total, "read each row and write each result once", "a total of how many each row makes, and then every one in its place. The rows themselves are gone over twice"),
            Compact => Proven(Tiles, "read each row and write each result once", "one pass, in which each tile of rows waits for where the one before it ends", "Merrill and Garland, NVR-2016-002"),
            Update => Proven("a climb of 32 steps on average", EachRow, "each row is changed once, or gives what it has to another's place, on a climb of 32 steps on average", "Helman and JaJa, for lists"),
            Keep when on == Backend.WebGpu => Proven(
                Tiles,
                "read each row and write each result once",
                "one pass over the rows where the device has subgroups of at least 8, in which each tile of rows waits for where the one before it ends and finds that out itself if the wait is long. "
                + "Elsewhere a total of the flags, and then every row in its place", "Smith, Levien and Owens, Decoupled Fallback, SPAA 2025"),
            Keep or Expand or Take or Concat or Scatter or Pick or Unpack => Proven(Total, "read each row and write each result once", "a total of the sizes, and then every row in its place"),
            WriteBytes when on == Backend.Cpu => Proven(Total, "read each piece and write each byte once", "a total of the sizes, and then every piece in its place"),
            WriteBytes when on == Backend.Cuda => Proven(
                Total,
                "read each piece and write each byte once", "a total of the sizes, and then pieces and bytes are merged, so that every warp takes an equal share of both together, whatever the sizes are",
                "Green, McColl and Bader, GPU Merge Path, 2012"),
            WriteBytes => Proven(
                Total,
                "read each piece and write each byte once",
                "a total of the sizes, and then one search among all pieces for each 1,024 bytes. Each word is looked for only among the pieces between, which takes no more steps than there are words and pieces, up to a constant"),
            PickBest or GroupTotal => Proven("the logarithm of the rows of the largest group. On processors, a core's share of the rows and then one step for each core", EachRow, "one pass over the groups that were found already. Only what a group has of several cores' rows is put together in the end"),
            Divide or RunningTotal => Proven(Total, EachRow, "a total, combined up a tree"),
            Compose => BestKnown(
                "as long as putting together all that the row which leads to most leads to",
                "look at each row of both sides once, and give each pair once",
                "all that one row leads to is found together, as bits, so no pair is stored more often than it is given. Keys that lead to many have rows of bits, which are taken together 512 at a time. "
                + "In steps that is as many as there are rows that meet, divided by up to 512 where they are many. A method with fewer steps in the worst case is proven, but it was not found to be faster anywhere",
                "Hu, arXiv 2406.05536, for the fewest steps. Deep, Hu and Koutris, SIGMOD 2020, for keys with many rows as matrices. Huang and Chen, PVLDB 15, 2022, for bits in place of numbers, which was faster"),
            Lookup => BestKnown(
                Total,
                EachRow, "a count for each place, a total of the counts, and every row in its place. Numbers that are close to each other are places themselves. Otherwise a hash gives the place, and the words of the key are kept with the row, "
                + "so that a look reads the count, the rows of one place, and nothing else. Where there are more places than the caches hold, rows whose places are near each other are first brought together",
                "Schuh, Chen and Dittrich, SIGMOD 2016, where arrays were the fastest for numbers, and still did well where only one of 20 was there. Birler, Schmidt, Fent and Neumann, DaMoN 2024, for rows next to each other, which was the fastest for hashes"),
            Gather when on == Backend.Cuda => Proven(Total, EachRow, "a count for each key, a total of the counts, and every row in its place. Rows with the same key that 32 threads look at together are counted at once"),
            Gather => Proven(Total, EachRow, "a count for each key, a total of the counts, and every row in its place"),
            Settle => Proven(Total, EachRow, "one look at each fact if they are in order. Otherwise each goes to the place of its row, and those places are gone over once"),
            Prefer => BestKnown(
                Waits,
                "go on with each fact once, when its value is final", "the best of what waits first, in parts large enough for all cores",
                "Dijkstra 1959, and for many at a time Meyer and Sanders 2003. " + FewerRounds),
            Flow => BestKnown(
                "the longest chain of facts that wait for each other",
                "go on with each fact once", "each fact is taken once, by whoever has nothing to do, and looked up in a constant number of steps on average. Blocks of threads share out whatever their facts lead to, and all blocks what a single one does if that is much. Nobody waits for others, so the time is that of the longest chain of facts or of all the work",
                "Chen and others, Atos, ICPP 2022, for queues instead of rounds, where blocks that share their work were the fastest. Shmueli, 1993, for why no method can know the fewest facts"),
            Advance => BestKnown(
                Waits,
                "as many rounds as facts must wait for each other, and each fact once", "each fact is gone on with in the round after it was found, and looked up in a constant number of steps on average. A round has the same few kernels however many rules there are",
                "Sun and others, arXiv 2604.20073, for the same phases of several rules together. " + FewerRounds),
            Merge when on == Backend.Cpu => BestKnown(
                "constant on average. Rows that meet one slot are combined one after another",
                EachRow, "a look in a hash table for each row, which takes a constant number of steps on average if the hash spreads keys as evenly as chance does. Each slot has the key or its hash beside the row, so words are read only where they are the same, and memory is asked for the slots of 64 rows at once",
                "Pagh, Pagh and Ruzic, arXiv cs/0612055, for how evenly is enough. Gross, ten Wolde and Boncz, CIDR 2025, for hashes in slots, and Chen, Ailamaki, Gibbons and Mowry, TODS 2007, for asking at once. Both were measured to be faster here too"),
            Chain when on == Backend.Cpu => Proven(Constant, EachRow, "each row is put before the others with its hash"),
            Chain or Merge => BestKnown("constant on average. Rows that meet one slot wait for each other", EachRow, "a look in a hash table for each row, which takes a constant number of steps on average if the hash spreads keys as evenly as chance does",
                "Pagh, Pagh and Ruzic, arXiv cs/0612055, for how evenly is enough"),
            Climb => Proven("the longest piece of a chain, where long chains are divided at rows picked at random", EachRow, "each row is solved once. A chain that would keep one core busy too long is divided at rows picked at random"),
            Rise => Proven(Height, EachRow, "each row is solved once, and handed to its parent. Trying all states has shown that the order of children does not matter"),
            Ascend => Proven(Height, EachRow, "each row is solved once, after its children"),
            Walk => Proven("the longest path that is walked", EachRow, "each row is marked once, by whichever core comes first"),
            Collapse { IsEitherWay: true } => BestKnown(
                "a number that grows with the logarithm of the rows, for each link, however long the chains are (Jayanti and Tarjan)",
                "look at each row and each link once",
                "every row knows one before it that is in its group. Each link brings two of these together, and whoever looks for the first of a group halves the way there, so a look takes a few steps however long the chains are",
                "Jayanti and Tarjan, arXiv 1612.01514, for how few steps that is with many threads at once. Hong, Dhulipala and Shun, arXiv 2008.11839, where this way was among the two fastest on graphics cards"),
            Collapse when on == Backend.Cpu => BestKnown(
                "one core takes all rows one after another. Several take as many rounds as the longest chain of links that is left",
                "look at each row and each link once", "one core walks through everything once, which is proven to be the least. Several first take off what is in no group, then take out all that one row leads to and that leads to it, then split what is left in rounds as long as that is faster",
                "Tarjan 1972 for one core. Slota, Rajamanickam and Madduri, IPDPS 2014, for several. " + FewerRounds + LocalSearch),
            Collapse when on == Backend.Cuda => BestKnown(
                "as many rounds as the longest chain of links, fewer where distances double",
                "look at each row and each link once", "rows in no circle are peeled off, and where long chains leave few of them ready, all rows of the chains learn over doubling distances whether they are. Then all that one row leads to and that leads to it is found, or less if few rows are ready. What is left learns through its links in rounds, and rows that lead to each other learn as one",
                "Slota, Rajamanickam and Madduri, IPDPS 2014, for the first two. Alabandi, Sands, Biros and Burtscher, SC 2023, for the rest, where it was the fastest on graphics cards. " + FewerRounds),
            Collapse => BestKnown(
                "as many rounds as the longest chain of links, fewer where distances double",
                "look at each row and each link once", "every link in every round until nobody learns more. If that takes many rounds, rows of long chains learn over doubling distances whether they are in a circle, threads go over links near each other several times in a round, and rows that lead to each other learn as one",
                "Alabandi, Sands, Biros and Burtscher, SC 2023, where it was the fastest on graphics cards. " + FewerRounds),
            Sort when on == Backend.Cpu => BestKnown(
                "a constant number of passes. On one core, the rows; on several, a core's share for each pass",
                EachRow, "nothing more if rows are in order. Otherwise the words become numbers of 64 bits with no more of them than the values need, and a pass for each 11 of those bits puts them in order, or for each 10 if one core sorts more than the last cache holds. "
                + "Several cores begin such a sort with the highest bits, write whole lines past the caches, and then each sorts what fits in its own. Few rows are compared instead, which is faster for them. "
                + "Counted in steps that is a constant number for each row, which is the least. How often rows must go to memory and back is not known",
                "Farhadi, Hajiaghayi, Larsen and Shi, arXiv 1811.01313, for what is not known. Liu, Arman and Loguinov, IEEE BigData 2025, for lines past the caches, which was the fastest they measured. Here it is faster on several cores only"),
            Cuda.Grouping grouping => Of(grouping.Sort, on),
            Sort when on == Backend.Cuda => BestKnown(
                "a constant number of passes, in each of which tiles of rows wait for the one before them",
                EachRow, "nothing more if rows are in order. Otherwise the words become one number with no more bits than the values need, and a pass for each 8 of those bits puts them in order. One launch does all of it, and one block alone if it has room for the rows. Where many rows are only sorted to group them, and a sample shows few groups, a hash table finds those and only they are sorted",
                "Adinets and Merrill, arXiv 2206.01784, for the passes. Wu, Koutsoukos and Alonso, arXiv 2312.00720, for the table"),
            Sort => BestKnown("a constant number of passes, each with a total whose depth is the logarithm of the rows", EachRow, "a pass for each digit in which the words differ, of 8 bits if threads of a subgroup can work together and otherwise of 4. If a sample shows that it helps, all rows are looked at before: nothing more is done if they are in order, and otherwise the words become one number with no more bits than the values need. Few rows are merged instead, which is faster for them",
                "Adinets and Merrill, arXiv 2206.01784, for the passes"),
            Push { Spreads: { } nearest } when on == Backend.Cuda && nearest.Any(s => s.Words >= 0) => BestKnown(
                "the longest chain that values go along, without rounds",
                "go on with each row once, when its value is final",
                "near values first, up to a limit that rises when next to nothing else is left, and without rounds. If only long chains are left, values go along whole chains at once, over doubling distances",
                "Wang, Fussell and Lin, PPoPP 2021. Hu and others, arXiv 2602.10080, were 1.9 to 2.7 times as fast on average, by the card, with queues for threads, warps and the whole card, chosen for each graph. Of those, longer lists for each warp, and the near or the nearest rows of them first, were not faster here on graphs of a million rows. Several lists of far rows were only counted, not built: along roads they save at most 7 % of the steps, and of the rows of a web graph 7 to 22 %, by how well their width fits it. " + FewerRounds),
            Push { Spreads: { } spreads } when spreads.Any(s => s.Words >= 0) => on != Backend.Cpu
                ? BestKnown(
                    Waits,
                    "go on with each row once, when its value is final",
                    "every row whose value got better goes on in the next round, whether it is final or not. If long chains are left after some rounds, values go along whole chains at once, over doubling distances",
                    "Davidson and others, IPDPS 2014, wait with worse values and save work. Over 9 million links that could save 14 to 30 % here at most, and where rounds are many it costs more than it saves. " + FewerRounds)
                : BestKnown(
                    Waits,
                    "go on with each row once, when its value is final", "wherever no value leads to a better one, one core takes exactly the best that waits, which is that. Once enough waits, several take the best parts of it together, and do some again",
                    "Dijkstra 1959, with the heap of Ahuja, Mehlhorn, Orlin and Tarjan 1990, and for many at a time Meyer and Sanders 2003. " + FewerRounds),
            Push { Links.Length: > 0 } => BestKnown(
                Waits,
                "look at each row once for each fact it waits for, and wait no longer than the longest of the shortest chains",
                "exactly that, one step after another. If only long chains are left, each row picks one it waits for and follows it over doubling distances, and rows that wait for each other do so as one. That begins once waiting has cost about as much, so both together take at most about twice as long as the better one",
                "Karlin, Manasse, Rudolph and Sleator 1988 for when to begin, and Hirschberg 1976 for doubling. " + FewerRounds),
            Push => Proven(Waits, "look at each row once for each fact it waits for", "exactly that, over all rounds together"),
            Loop { Rounds: not Rounds.Waits } => Proven(Doubling, EachRow, "each round doubles the distance for one row of 32 picked at random, so all rounds together take less than one step for each row"),
            Loop => BestKnown(Waits, "as many rounds as facts must wait for each other", "rounds in which each thread goes on with what it finds for several steps, up to as many as leave no other waiting long", FewerRounds + LocalSearch),
            _ => null,
        };

        static (string, string, string, Standing, string?)? Proven(string depth, string least, string method, string? source = null) => (depth, least, method, Standing.Proven, source);

        static (string, string, string, Standing, string?)? BestKnown(string depth, string least, string method, string source) => (depth, least, method, Standing.BestKnown, source);
    }
}
