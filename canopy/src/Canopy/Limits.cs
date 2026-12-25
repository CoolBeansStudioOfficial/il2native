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

    // Depths, in steps that wait for each other. n is the rows a command looks at, p the processor's cores, g the groups, c the longest
    // chain of facts or rows that wait for each other, and r the rounds that values or links take to stop changing. All lg are to base 2.
    const string Constant = "1: no row waits for another. n/p on p cores";
    const string Total = "2 lg n up and down a tree of totals, then 1 to put each row. On p cores 2 n/p + p";
    const string Tiles = "n/4,096 tiles one after another, of 16 rows for each thread";
    const string HalfTiles = "n/2,048 tiles one after another, of 8 rows for each thread";

    const string OnePass = "Merrill and Garland, NVR-2016-002, for one pass over tiles that wait for each other, which was the fastest on graphics cards. A tree of totals needs only 2 lg n steps, but goes over the rows twice, so tiles are not proven to be the fewest steps";
    const string Waits = "c rounds, each a constant number of steps deep";
    const string Height = "h, the height of the tree";
    // Of the columns of a repeat on a graphics card. The bound has a condition, because the room behind a column is not held for it: others take it when
    // there is no other, so that a run needs no more memory than what it really holds.
    const string Lengthening = "A column of what grows has room for exactly its rows. It gets longer where it is while what is behind it is free, and else is copied to a place with as much free behind it. While that room stays free, all copies together are of a constant number of times the rows, and else a column can move in each round";
    const string Doubling = "lg n rounds, because each doubles the distance";
    const string TreeSteps = "Tree contraction needs lg n rounds in place of the height, at several times the work (Miller and Reif, FOCS 1985). Only cards use it";

    const string Passes = "a constant number of passes, one for each digit of the words. ";

    const string LocalSearch = ". Letting each thread go on for several steps is the fastest known in practice: Dong, Gu, Sun and Wang, arXiv 2404.17101";

    /// <summary>The limit of a command, or null for one that only keeps books.</summary>
    public static (string Depth, string Least, string Method, Standing Standing, string? Source)? Of(Command command, Backend on)
    {
        return command switch
        {
            Along => BestKnown(
                "n on one core. On p cores a pass over n/p rows, p steps that carry over what the cores found, and a second pass over n/p rows, or over the rows before the state is known where nothing is added up across rows",
                EachRow, "one pass on one core. On several, each core first finds which states its rows end in for every state they may begin in, and these lead to the same one after a few rows. From there on results are made at once where nothing is added up across rows, and otherwise only the totals are found, and a second pass makes the results. "
                    + "Where a state has at most 16 values and its next value needs one byte of the row alone, and nothing is added up, a table of 256 shuffles moves all states on at once (Mytkowicz, Musuvathi and Schulte, ASPLOS 2014), the states before all rows go into a column, and the rows are gone over with them several at a time. On 100 M rows of comma separated text with a 6-state machine on a 7800X3D (2026-12-24, nothing else running) that was 93 against 312 ms on one core and 17 against 44 ms on 16 threads. Where no table drives them, each core goes over its rows once for each state that they may begin in, and states that have become the same are followed once. Where, from 65,536 rows on, more than half as many states as there are cores are still apart after 2,048 rows of the second part, one core goes over all rows alone, because following them would be more work for each core than that: with 32 states that never become the same and 4 M rows, 16 threads took 115 ms and one core 114, where following each on its own had taken 550 (the same processor, 2026-12-25). Following many states at once by shuffles, 16 an instruction and more by several and a blend, is published for this (the same paper) and needs a table by what a row is to the step; it is not built here",
                "Mytkowicz, Musuvathi and Schulte, ASPLOS 2014, which was not timed against this"),
            Fold when on == Backend.Cuda => BestKnown(HalfTiles, EachRow, "one pass for every state at once, in which each tile of rows waits for what the one before it carries, and the same again if so much memory is in use that its results find no room. No method does less work", OnePass + "." + " Measured against CUB doing the same on the same data, on an RTX 4070 SUPER, 2026-12-24, in ms on the card, Canopy / CUB: the ends of fields of a CSV text by 6 states, 1 M, 10 M and 100 M characters, 0.07 / 0.03, 0.49 / 0.26 and 4.2 / 2.7, and rows filtered with a value computed for each, which is a fold here, 0.05 / 0.02, 0.33 / 0.13 and 3.1 / 1.8. CUB is faster: the second look at the rows reads their columns again"),
            Fold => Proven("2 passes of at most 4 rows for each thread, and between them n/262,144 steps, one for each 1,024 rows shared by 256 threads", EachRow, "two passes, each for every state at once, and one step for each 1,024 rows shared by 256 threads"),
            Mark { Swept: >= 0 } when on != Backend.Cpu => BestKnown(
                "a constant number for what is so from the start. Then at most 16 passes over the rows of all rules, one after another, before the lists are built",
                "look at each row and each link that counts once",
                "where rows of rules are at least 8 for each row of the fact, all of them are gone over in their order, again and again, while that finds much that is new or ever less, so that no list is built and nothing is looked up. If that stops before all is found, the lists and the queue do the rest",
                "Roy, Mihailovic and Zwaenepoel, SOSP 2013, for passes over links as they lie, where building the reversed lists that direction reversal needs took 7 to 8 times as long as their whole run. "
                + "Beamer, Asanovic and Patterson, SC 2012, look from the rows not reached as well, which on a web graph of a million rows and 16 M links looks at 0.9 M links in place of 16 M, counted level by level. It needs the lists of both directions, "
                + "and those of one took 4 to 9 ms here, while four passes over all links found all that is reached, 4.7 ms in all on a laptop card in place of 14.1."
                + " Measured on an RTX 4070 SUPER, in ms, host arrays to host arrays, Canopy on CUDA / on WebGPU / cuGraph: a web graph of a million rows and 16 M links 13.4 / 22.3 / 32.1 and a more uneven one 12.7 / 21.1 / 31.7 (2026-12-25, nothing else running), roads 10 / 17 / 606, a road map 7 / 16 / 916, a line of 20,000 rows 0.7 / 4 / 8878 (2026-12-24). cuGraph's search alone, with its graph built before, took 2.5 and 2.9 ms on the two web graphs, where Canopy on CUDA with what it builds took 5.0 and 4.4 on the card. How much of that is search was not measured, so a faster search may be known"),
            Apply or Count or Mark => Proven(Constant, EachRow, "one look at each row"),
            Produce => BestKnown(
                "m, the most matches that one row leads to, which one thread goes over",
                "look at each row and each match once, or what a circle of joins can have at most",
                "no row is gone over that leads to nothing. Without circles that is proven to be the least if results keep what the rows were joined by. In a circle the joins that say which values one variable may have meet on processors: their lists, in the order of that variable, are gone along together, so that no more is looked at than the fewest of them has (generic join and leapfrog). Lists that stay while an inner loop changes another one are marked in an array once, and the other one only looks its values up, and where only a sum is asked the rows are counted and not gone over. Cards do not make this command: their joins are gathers and expansions, followed by compactions or emplacements, where each row of a circle takes the shorter way and lists are not gone along together. "
                + "Faster methods are known that are not used here. Where results leave out what rows were joined by, many matches can give one result: pairs are found as bits if a rule joins two sides, and otherwise a method with fewer steps in the worst case is proven and was not built. "
                + "Lists are built whole and in order before a rule runs, not as far as they are asked. Measured on a Ryzen 7800X3D, 2026-12-25, in ms, among 101,737 links of an R-MAT graph of 8,192 vertices, one core, Canopy / a loop by hand: triangles 12 / 19, diamonds 19 / 19 to 21, circles of four 180 to 185 / 126, cliques of four 116 to 121 / 115 to 130. So on circles of four the loop by hand is faster. On 16 cores Canopy took 9, 13, 35 and 16 to 24. These are times after a few runs: the first runs of a pattern in a new process are mostly the JIT's, and triangles and diamonds then took up to four times as long. First runs, one core, ms, first / second / warm, the median of 7 new processes on that machine while it did other work: triangles 158 / 74 / 13, diamonds 225 / 120 / 23, 10 M operations 120 / 36 / 24, a chain of 1 M 77 / 9.7 / 8.7, reachability 81 / 9.7 / 6.4, ownership in rounds 73 / 4.4 / 3.7, by tree 69 / 4.1 / 3.7, by group 66 / 4.1 / 3.7. The first run is mostly compiling, which only compiling ahead of the run takes away (section 3.5 of CANOPY.md; not measured). No setting of the runtime's tiers took it away: without tiers, with full compiling of methods with loops, without the wait before calls are counted and without profiles it took 0.6 to 1.9 times as long. Full compiling of every method with a loop also leaves ownership in rounds and by tree 2.4 times slower when warm, as it goes without the profile. DuckDB 2.0.1 gave the same counts and took, on 16 threads, 148 for triangles, 798 for diamonds, 216 for circles of four and 99 s for cliques of four, and on one thread 158 for triangles and 539 for circles of four. Umbra and the program of Free Join were not timed",
                "Yannakakis, VLDB 1981, without circles, and Hu, arXiv 2406.05536, for results that leave out what rows were joined by. Ngo, Porat, Re and Rudra, arXiv 1203.1952, and Veldhuizen, arXiv 1210.0481, with circles. Freitag and others, PVLDB 13, 2020, for hash tries built as they are asked, and Wang, Willsey and Suciu, arXiv 2301.10841, for plans between joins of two sides and of one value at a time"),
            Keep or Divide or RunningTotal or Expand or Emplace when on == Backend.WebGpu => BestKnown(
                Tiles,
                "read each row and write each result once",
                "one pass over the rows where the device has subgroups of at least 8 (RunningTotal, Divide, Expand, Emplace and the counts of Gather too; on NVIDIA all but Keep only from 65,536 rows of input on, below which the tree is a little faster), in which each tile of rows waits for where the one before it ends and finds that out itself if the wait is long. "
                + "Elsewhere a total combined up a tree, and then another pass. No method does less work",
                "Smith, Levien and Owens, Decoupled Fallback, SPAA 2025. A tree of totals needs only 2 lg n steps, but goes over the rows twice, so tiles are not proven to be the fewest steps"),
            Emplace when on == Backend.Cuda => BestKnown(Tiles, "read each row and write each result once", "a total of how many each row makes, in one pass over tiles that wait for each other, and then every one in its place. The rows themselves are gone over twice", OnePass),
            Emplace => Proven(Total, "read each row and write each result once", "a total of how many each row makes, and then every one in its place. The rows themselves are gone over twice"),
            Compact => BestKnown(Tiles, "read each row and write each result once", "one pass, in which each tile of rows waits for where the one before it ends. No method does less work", OnePass),
            Update when on == Backend.Cuda => BestKnown(
                "a climb of 32 rows on average, up to 4,096. Where one would be longer, which takes links that form a loop or rows laid out against the way they are picked, lg n rounds over doubling distances",
                EachRow, "each row is changed once, or gives what it has to another's place, on a climb to a row picked by a hash of its number. Where a climb gives up, every row is solved by doubling, which is lg n times as much work. "
                + "Where states are put together from the leaves, in any order of children, and a state put together with itself stays what it is, each row instead climbs from the leaves and puts its state into its parent's, if 1,024 rows that are tried all reach a root within 128 links. What such a climb leaves is solved as above",
                "Helman and JaJa, for lists. Whole solves of trees on an RTX 4070 SUPER, 2026-12-25, nothing else running, in ms on the card, Canopy / CUB, answers not compared. From the roots down, where CUB jumps over doubling distances: a random tree of 1 M rows 0.77 / 0.28 and of 10 M 6.38 / 4.76, a chain of 1 M 1.24 / 0.81. From the leaves up, where Canopy asks whether any row is so and CUB adds up with atomics: random trees 1.07 / 0.12 and 17.7 / 5.71, a chain 2.94 / 428. So CUB is faster on random trees. "
                + "Trees that add up, or take the least or the most, still have the children of each row put in order. Climbing with atomics, as CUB does, is faster on random trees and is not built for them"),
            Update when on == Backend.WebGpu => BestKnown(
                "a climb of 32 rows on average, up to 4,096. Where one would be longer, which takes links that form a loop or rows laid out against the way they are picked, lg n rounds over doubling distances",
                EachRow, "each row is changed once, or gives what it has to another's place, on a climb to a row picked by a hash of its number. Where a climb gives up, every row is solved by doubling, which is lg n times as much work",
                "Helman and JaJa, for lists. From the leaves up, the children of each row are put in order. Climbing from the leaves with atomics was faster on random trees on CUDA, nothing in it is known to need CUDA, and it is not built here. Trees on WebGPU were not timed against anything"),
            Update => Proven(Constant, EachRow, "each row is changed once, or gives what it has to another's place"),
            Cover when on != Backend.Cpu => Proven(Constant, "give each row of the table a place where its fact is found by the row's number", "the entries of rows that came since are filled. " + Lengthening),
            Cover => Proven(Constant, "give each row of the table a place where its fact is found by the row's number", "the entries of rows that came since are filled. A column that is full gets one twice as large, so all copies together take less than one for each row"),
            Take or Concat or Scatter or Pick => Proven(Constant, "read each row and write each result once", "every row is copied to its place, which is known without a total"),
            Keep or Expand or Unpack when on == Backend.Cuda => BestKnown(Tiles + ". For Unpack four times as many tiles, of 4 words for each thread", "read each row and write each result once", "a total of the sizes, in one pass over tiles that wait for each other, and then every row in its place. No method does less work", OnePass + "." + " Measured against CUB doing the same on the same data, on an RTX 4070 SUPER, 2026-12-24, in ms on the card, Canopy / CUB: Expand of 10 M rows into 35 M 3.3 / 5.2 and of 30 M into 105 M 9.8 / 16.4. Unpack of 100 M bits of which 1, 30 and 95 % are set 0.08 / 0.35, 0.35 / 0.43 and 1.01 / 0.93, of 10 M with 30 % 0.047 / 0.037"),
            Unpack when on == Backend.WebGpu => BestKnown(
                Total, "read each row and write each result once",
                "a total of how many bits each word has set, up a tree, and then every row in its place. A faster total is published, in one pass over tiles that wait for each other, and is used by other commands here but not by this one",
                "Smith, Levien and Owens, Decoupled Fallback, SPAA 2025"),
            Keep or Expand or Unpack => Proven(Total, "read each row and write each result once", "a total of the sizes, and then every row in its place"),
            WriteBytes when on == Backend.Cpu => Proven(Total, "read each piece and write each byte once", "a total of the sizes, and then every piece in its place"),
            WriteBytes when on == Backend.Cuda => BestKnown(
                "n/4,096 tiles one after another for the sizes, lg(pieces + bytes) to find where a warp begins, and then its share of pieces and bytes",
                "read each piece and write each byte once", "a total of the sizes, and then pieces and bytes are merged, so that every warp takes an equal share of both together, whatever the sizes are. No method does less work",
                "Green, McColl and Bader, GPU Merge Path, 2012, for the shares. " + OnePass),
            WriteBytes => BestKnown(
                "n/4,096 tiles one after another for the sizes, one search of lg(pieces) steps for each 1,024 bytes, and then those bytes. Without subgroups of at least 8, and on NVIDIA up to 65,536 pieces, 2 lg n for the sizes",
                "read each piece and write each byte once",
                "a total of the sizes, in one pass over tiles that wait for each other or else up a tree, and then one search among all pieces for each 1,024 bytes. Each word is looked for only among the pieces between, which takes no more steps than there are words and pieces, up to a constant. It was not timed against anything",
                "Smith, Levien and Owens, Decoupled Fallback, SPAA 2025, for the sizes"),
            PickBest or GroupTotal => Proven("lg g to find the first group of a share, then n/p rows on p cores or threads. A group that spans shares adds one atomic step for each of them, one after another", EachRow, "one pass over the groups that were found already. Only what a group has of several cores' rows is put together in the end"),
            Divide or RunningTotal when on == Backend.Cuda => BestKnown(HalfTiles, EachRow, "a total in one pass over tiles that wait for each other. No method does less work", OnePass + "." + " Measured against CUB doing the same on the same data, on an RTX 4070 SUPER, 2026-12-24, in ms on the card, Canopy / CUB: Divide of 100 M sorted keys in groups of 2 rows 1.6 / 1.8, in groups of 1,000 1.3 / 0.9"),
            RunningTotal when on == Backend.Cpu => Proven(Total, EachRow, "a total for each core's rows, and then each core writes its own from what came before them, a vector at a time and past the caches where the column is larger than these. "
                + "Blocks that fit a core's cache, each waiting for the total before it (arXiv 2312.14874), were not faster: 100 M rows on 8 cores took 45 ms against 40 to 43, and 10 M rows several times as long while other programs ran"),
            Divide when on == Backend.Cpu => Proven("n/p rows on p cores, then p counts added up one after another", EachRow, "each core counts its rows, and the counts are added up one after another"),
            Divide or RunningTotal => Proven(Total, EachRow, "a total, combined up a tree"),
            Compose => BestKnown(
                "m/512, where m is the most that one row leads to, because its bits are put together 512 at a time and by one thread",
                "look at each row of both sides once, and give each pair once",
                "all that one row leads to is found together, as bits, so no pair is stored more often than it is given. Keys that lead to many have rows of bits, which are taken together 512 at a time. "
                + "In steps that is as many as there are rows that meet, divided by up to 512 where they are many. A method with fewer steps in the worst case is proven. It was not built here. Timed on a Ryzen 7 7800X3D, 2026-12-24, the pairs two links apart, 1 M links among 100,000 rows, on 16 threads and on one: "
                + "SuiteSparse:GraphBLAS took 28 and 239 ms, Canopy 60 and 326, of which finding the pairs was 17 and 126 and the rest sorting and taking them again, though they are distinct already. So GraphBLAS has a faster method, which is not used here",
                "Hu, arXiv 2406.05536, for the fewest steps. Deep, Hu and Koutris, SIGMOD 2020, for keys with many rows as matrices. Huang and Chen, PVLDB 15, 2022, for bits in place of numbers, which was faster"),
            Lookup => BestKnown(
                "2 lg(places) for the totals. Rows of one place add to its count one after another, so at most the rows of the fullest place, which for keys that a hash spreads evenly is lg n / lg lg n with high probability (Pagh, Pagh and Ruzic)",
                EachRow, "a count for each place, a total of the counts, and every row in its place. Numbers that are close to each other are places themselves. Otherwise a hash gives the place, and the words of the key are kept with the row, "
                + "so that a look reads the count, the rows of one place, and nothing else. Where there are more places than the caches hold, rows whose places are near each other are first brought together.",
                "Schuh, Chen and Dittrich, SIGMOD 2016, where arrays were the fastest for numbers, and still did well where only one of 20 was there. Birler, Schmidt, Fent and Neumann, DaMoN 2024, for rows next to each other, which was the fastest for hashes"
                + ". Where lists are met, the rows of each place are put in the order of one word more, and the lists are met by the leapfrog join, which looks at no more rows than the fewest of them has, times logarithms, and is worst-case optimal up to such a factor (Veldhuizen, arXiv 1210.0481). Measured on a Ryzen 7800X3D, 2026-12-25, 16 threads, in ms, a join and a sum over its pairs, added where they are found, Canopy / Polars: 10 M rows against 1 M 19.5 / 14.6 and 100 M against 1 M 194 / 117, where Polars is faster, and 10 M against 10 M 51 / 75"),
            Gather when on == Backend.Cuda => BestKnown(
                "the rows of the key that has most, which add to one count one after another, at most one for each 32 threads, then one tile of 4,096 keys after another", EachRow,
                "a count for each key, which also tells each row its rank among the rows of its key, a total of the counts, and every row in its place, at the start of its key and as far on as its rank, so that placing changes no number twice. Rows with the same key that 32 threads look at together are counted at once. A faster method is published and not built here: joins that first part both sides by hash into pieces that fit a cache",
                OnePass + ". Sioulas, Chatzopoulos, Athanassoulis and Ailamaki, ICDE 2019, for partitioned joins. Joins of two tables that give pairs of rows (Gather, Expand and Compact), measured on an RTX 4070 SUPER, in ms on the card, Canopy / cuDF, 10 M rows on both sides, 2026-12-25, nothing else running: "
                + "one match for each row 15.22 / 19.90, four matches 22.10 / 26.23, Canopy faster. Keys of the looking side as Zipf has them 9.29 / 8.81, and four matches with keys of the other side as Zipf has them 18.27 / 13.13, cuDF faster. With other numbers of rows, rows of the side that looks, measured before the ranks, 2026-12-24: one match of 100 M against 10 M 120 / 128, Zipf keys of 1 M 0.60 / 0.49 and of 100 M 63 / 26, and four matches of 1 M 2.6 / 0.74 and 2.6 / 4.6"),
            Gather when on == Backend.WebGpu => BestKnown(
                "the rows of the key that has most, which add to one count one after another, once to be counted and once to be placed, then the total as for Expand", EachRow,
                "an atomic count for each key, a total of the counts, and every row in its place by one more atomic change. A faster method is published and not built here: joins that first part both sides by hash into pieces that fit a cache. No library was timed against this",
                "Sioulas, Chatzopoulos, Athanassoulis and Ailamaki, ICDE 2019, for partitioned joins on CUDA"),
            Gather => Proven("the rows of the key that has most, which add to one count one after another, then 2 lg(keys)", EachRow, "a count for each key, a total of the counts, and every row in its place"),
            Settle => Proven(Total, EachRow, "one look at each fact if they are in order. Otherwise each goes to the place of its row, and those places are gone over once"),
            Prefer => BestKnown(
                "c parts, one after another, each the best of what waits",
                "go on with each fact once, when its value is final", "the best of what waits first, in parts large enough for all cores",
                "Dijkstra 1959, and for many at a time Meyer and Sanders 2003, also for how many at a time: here at least 1,024, because each time runs all the commands of the repeat. Measured on a Ryzen 7800X3D, 2026-12-24, in ms, distances from 16 sources at once on a grid of 100,000 rows. Where all are one repeat over facts of source and row, as this command does them, they took 375 on one core and 424 on 16 threads. A source that rules only hand on is now searched by itself, without this command: 148 on one core and 26 on 8 cores. The GAP benchmark suite, run once for each source, took 57 and, on 8 threads, 19. GAP is faster: it keeps an array for each source. " + FewerRounds),
            Flow { Closure.Length: > 0 } when on == Backend.Cuda => BestKnown(
                "as many rows of bits one after another as the longest chain of strong groups has. A closure that has found few facts, or whose rows of bits have no room, c, without rounds",
                "each fact once, and each link once for each fact it passes on",
                "a closure along links with several links for each place begins fact by fact. Once it has found more than a number of facts, about as many as rows of bits cost to set up, it begins anew as rows of bits: places that lead to each other are one node, each row is computed once, after those it needs, and a link costs one operation for 32 facts at a time, so at most about that number is found twice. Otherwise each fact is taken once, by whoever has nothing to do, and looked up",
                "Fan and others, arXiv 1812.03975, for bits. Chen and others, Atos, ICPP 2022, for queues instead of rounds"),
            Close => BestKnown(
                "as many rows of bits one after another as the longest chain of strong groups has. On p cores, p shares of the words, each going through all of them",
                "look at each link once for each fact it passes on",
                "rows of bits before the rounds, if several links lead from each place and there are many places: places that lead to each other are one node, each row is computed once, after those it needs, and a link costs one operation for 64 facts at a time, or more with vectors. No core waits for another. "
                + "If the numbers do not call for it, nothing is done and the rounds find the facts",
                "Fan and others, arXiv 1812.03975, for rows of bits, which there were far faster than joins on dense graphs. Measured on a Ryzen 7800X3D, 2026-12-24, in ms, closure of graphs on 16 threads, Canopy / Souffle 2.5 / FlowLog 0.9.1: 3.9 M pairs 10 / 481 / 1515, 24.6 M 51 / 7385 / 6981, 87.7 M 99 / 13165 / 12190, a chain of 8 M pairs 270 / 5584 / 29485"),
            Flow => BestKnown(
                "c, without rounds",
                "go on with each fact once", "each fact is taken once, by whoever has nothing to do, and looked up in a constant number of steps on average. Blocks of threads share out whatever their facts lead to, and all blocks what a single one does if that is much. Nobody waits for others, so the time is that of the longest chain of facts or of all the work",
                "Chen and others, Atos, ICPP 2022, for queues instead of rounds: there queues that stay in one launch were faster where little waits at a time and whole blocks share their work, and rounds where much waits. So a faster method is published for repeats where much waits: Canopy uses queues for every size, and has not timed where rounds would be faster. No published system for rules in rounds was timed against this. Shmueli, 1993, for why no method can know the fewest facts"),
            Advance { Closure.Length: > 0 } => BestKnown(
                "as many rows of bits one after another as the longest chain of strong groups has, fewer if one workgroup goes on along it. A closure that has found few facts, or whose rows of bits have no room, takes as many rounds as facts must wait for each other",
                "each fact once, and each link once for each fact it passes on",
                "a closure along links with several links for each place begins round by round. Once it has found more than a number of facts it begins anew as rows of bits: places that lead to each other are one node, each row is computed once, after those it needs, and a link costs one operation for 32 facts at a time. Threads may not wait for each other, so the graph is gone through level by level. Otherwise the facts are found round by round",
                "Fan and others, arXiv 1812.03975 (RecStep), for rows of bits, which there were far faster than joins on dense graphs. Measured on an RTX 4070 SUPER, 2026-12-25, in ms, lists and then bits, with the MB of room, on random graphs: 3,000 places and 30,000 links 62 (741) and 12 (137), 5,000 and 50,000 204 (1,574) and 32 (381), 600 and 60,000 14 (724) and 4.9 (5), 800 and 4,100 8.2 (69) and 4.6 (9); 4,000 places of which each needs the next five, 185 (373) and 56 (122). " + FewerRounds),
            Advance => BestKnown(
                Waits,
                "as many rounds as facts must wait for each other, and each fact once", "each fact is gone on with in the round after it was found, and looked up in a constant number of steps on average. A round has the same few kernels however many rules there are",
                "Sun and others, arXiv 2604.20073, for the same phases of several rules together. " + FewerRounds),
            Merge when on == Backend.Cpu => BestKnown(
                "a constant number on average over keys that a hash spreads as evenly as chance does (Pagh, Pagh and Ruzic). Rows of one key are combined one after another",
                EachRow, "a look in a hash table for each row, which takes a constant number of steps on average if the hash spreads keys as evenly as chance does. Each slot has the key or its hash beside the row, so words are read only where they are the same, and memory is asked for the slots of 64 rows at once. In a round of a repeat, the kernel of a join looks its rows up as it makes them, and only new or better ones are written; where a fact is two words, the slot is the fact itself",
                "Pagh, Pagh and Ruzic, arXiv cs/0612055, for how evenly is enough. Gross, ten Wolde and Boncz, CIDR 2025, for hashes in slots, and Chen, Ailamaki, Gibbons and Mowry, TODS 2007, for asking at once. Both were measured to be faster here too. Measured on a Ryzen 7800X3D, 2026-12-24, in ms, rules that find facts in rounds, Canopy / Souffle 2.5 / FlowLog 0.9.1: which variables point to what, 3.8 M facts, on one thread 7283 / 9150, on 16 threads 1193 / 1986; the same generation in a graph, 3.9 M facts, on 16 threads 265 / 605. FlowLog was not run again; before the kernel of a join looked its rows up it took 21904, 4910 and 1235"),
            Chain when on == Backend.Cpu => Proven(Constant, EachRow, "each row is put before the others with its hash"),
            Chain => BestKnown(
                "a constant number: each row is put before the others with its hash. Who looks goes over all of them, one after another", EachRow,
                "lists of rows by a hash of their key, to which each row adds itself with one atomic operation. A key with many rows has a long list, which every row that looks for it walks to the end, and faster methods are known: sorted arrays over hashing, and splitting heavy keys",
                "Sun and others, arXiv 2604.20073, for skewed keys, 1.1 to 35.8 times as fast for each kernel. WGLog, arXiv 2607.17571, for sorted arrays, 2.46 times as fast as hashing. Neither was timed against Canopy"),
            Merge => BestKnown("a constant number on average over keys that a hash spreads as evenly as chance does (Pagh, Pagh and Ruzic). Rows of one key wait for each other", EachRow, "every row that a round makes is written, then looked up in a hash table, which takes a constant number of steps on average if the hash spreads keys as evenly as chance does, and what is new is brought together. " + (on == Backend.Cpu ? "" : Lengthening),
                "Pagh, Pagh and Ruzic, arXiv cs/0612055, for how evenly is enough. The published systems for rules in rounds on cards, GPUlog, FVlog and SRDatalog, were not timed against this. Which variables point to what, 3.8 M facts, took 256 to 275 ms on CUDA and 252 ms on WebGPU, where 16 threads of a Ryzen 7800X3D take about 1,190 (RTX 4070 SUPER, 2026-12-25, with other programs running)"),
            Climb => BestKnown("at most c. Where a chain would keep one core too long it is divided at rows picked at random, one in 32, so pieces are 32 rows long on average", EachRow, "each row is solved once, which is the least work. A chain that would keep one core busy too long is divided at rows picked at random", "Helman and JaJa, for lists. Ways with fewer steps need more work"),
            Rise => BestKnown(Height, EachRow, "each row is solved once, and handed to its parent, which is the least work. Trying all states has shown that the order of children does not matter", TreeSteps),
            Ascend => BestKnown(Height, EachRow, "each row is solved once, after its children, which is the least work", TreeSteps),
            Walk => BestKnown("c, the longest path that is walked", EachRow, "each row is marked once, by whichever core comes first, which is the least work", "Fewer steps are possible by jumping over links that double, at more work. " + FewerRounds),
            Collapse { IsEitherWay: true } when on == Backend.Cpu => BestKnown(
                "O(lg n) for each link with high probability over the order of the rows, however long the chains are (Jayanti and Tarjan)",
                "look at each row and each link once",
                "every row knows one before it that is in its group. Each link brings two of these together, and whoever looks for the first of a group halves the way there, so a look takes a few steps however long the chains are",
                "Jayanti and Tarjan, arXiv 1612.01514, for how few steps that is with many threads at once. Faster is known on lists of links that are there already: the GAP benchmark suite and ConnectIt. Measured on a Ryzen 7800X3D, 2026-12-24, nothing else running, in ms, graphs of a million rows, Canopy from the table of links / GAP / ConnectIt. On one core: roads 42.9 / 26.3 / 45.2, random links 36.9 / 29.2 / 36.1, a web graph of 16 M links 87.8 / 12.2 / 22.9. "
                + "On 16 threads: 9.4 / 3.1 / 5.0, 7.7 / 4.2 / 4.1 and 30.3 / 1.3 / 2.7. Making the lists, which their times leave out, took GAP 25 to 645"),
            Collapse { IsEitherWay: true } => BestKnown(
                "O(lg n) for each link with high probability over the order of the rows, however long the chains are (Jayanti and Tarjan)",
                "look at each row and each link once",
                "every row knows one before it that is in its group. Each link brings two of these together, and whoever looks for the first of a group halves the way there, so a look takes a few steps however long the chains are",
                "Jayanti and Tarjan, arXiv 1612.01514, for how few steps that is with many threads at once. Hong, Dhulipala and Shun, arXiv 2008.11839, where this way was among the two fastest on graphics cards. Measured on an RTX 4070 SUPER, 2026-12-24, in ms, host arrays to host arrays, CUDA / WebGPU / cuGraph: a web graph of 16 M links 16 / 22 / 66, a more uneven one 14 / 20 / 69, roads 5 / 6 / 77, a road map 3 / 4 / 64. Canopy is faster on all of them."),
            Collapse when on == Backend.Cpu => BestKnown(
                "n + links on one core. On several, r rounds, where r is at most the longest chain of links that is left",
                "look at each row and each link once", "one core walks through everything once, which is proven to be the least. Several first take off what is in no group, then take out all that one row leads to and that leads to it, looking from whichever end of the links is less work, then split what is left in rounds as long as that is faster",
                "Tarjan 1972 for one core. Slota, Rajamanickam and Madduri, IPDPS 2014, for several, and Beamer, Asanovic and Patterson, SC 2012, for the end that is looked from. Wang and others, arXiv 2404.17101 (PASGAL), were up to 14 times as fast as such steps on road graphs on 96 cores. On 16 threads and the same graphs of a million rows it took 8 to 30 ms where links the other way are there already, and 1.8 s along one way; here both lists are built as well, which is most of the time on web-like graphs (homelab, 2026-12-24). " + FewerRounds + LocalSearch),
            Collapse when on == Backend.Cuda => BestKnown(
                "r rounds, at most the longest chain of links, and lg n where long chains learn over doubling distances",
                "look at each row and each link once", "rows in no circle are peeled off, and where long chains leave few of them ready, all rows of the chains learn over doubling distances whether they are. Then all that one row leads to and that leads to it is found, or less if few rows are ready. What is left learns through its links in rounds, and rows that lead to each other learn as one. Links are put in the order of the rows that they lead out of, so that a block learns through links that follow each other",
                "Slota, Rajamanickam and Madduri, IPDPS 2014, for the first two. Alabandi, Sands, Biros and Burtscher, SC 2023, for the rest, where it was the fastest on graphics cards. " + "Measured on an RTX 4070 SUPER, 2026-12-24, in ms, host arrays to host arrays, Canopy / cuGraph 26.12 (which goes forward and back from one row at a time): web graphs of 16 M links 36 / 68 and 36 / 63, roads 14 / 1138, a graph without circles 10 / 62, a random one of 300,000 rows whose groups form chains 19,000 long 36 / 9,300, and a ring and 100,000 rings of 1 M rows 13 and 6, where cuGraph gave no answer in 9 minutes. One core takes 483, 201, 56, 103, 25, 27 and 62: on the random graph, where the groups form long chains, one core is faster. ECL-SCC reports 4 to 13 ms on an A100 for meshes of 200,000 to 500,000 rows with chains of at most 1,500, without transfers. " + FewerRounds),
            Collapse => BestKnown(
                "r rounds, at most the longest chain of links, and lg n where long chains learn over doubling distances",
                "look at each row and each link once", "every link in every round until nobody learns more, in the order of the rows that they lead out of. If that takes many rounds, rows of long chains learn over doubling distances whether they are in a circle, threads go over links near each other several times in a round, and rows that lead to each other learn as one",
                "Alabandi, Sands, Biros and Burtscher, SC 2023, where it was the fastest on graphics cards. " + "On WebGPU, measured on an RTX 4070 SUPER, 2026-12-24, in ms, host arrays to host arrays, Canopy / cuGraph 26.12: web graphs of 16 M links 34 / 68 and 52 / 63, roads 24 / 1138, a graph without circles 17 / 62, a ring and 100,000 rings of 1 M rows 8 and 9, where cuGraph gave no answer in 9 minutes, and a random graph of 300,000 rows whose groups form long chains 50 / 9,300, where one core takes 25. " + FewerRounds),
            Sort when on == Backend.Cpu => BestKnown(
                Passes + "Each is n on one core, and n/p + p on several",
                EachRow, "nothing more if rows are in order. Otherwise the words become numbers of 64 bits with no more of them than the values need, and a pass for each 11 of those bits puts them in order, or for each 10 if one core sorts more than the last cache holds. "
                + "Several cores begin such a sort with the highest bits, write whole lines past the caches, and then each sorts what fits in its own. Few rows are compared instead, which is faster for them. "
                + "Where only what each group of equal rows has is wanted, and a sample shows that groups are at most a 32nd of the rows, a table finds them and only they are sorted: each core has its own, and these are put together at the end, by several cores where there are many. Keys whose values need up to 20 bits are places of an array themselves. "
                + "Counted in steps that is a constant number for each row, which is the least. How often rows must go to memory and back is not known",
                "Xue and Marcus, arXiv 2505.04153, for tables that each core has of its own where groups are few. Farhadi, Hajiaghayi, Larsen and Shi, arXiv 1811.01313, for what is not known. Liu, Arman and Loguinov, IEEE BigData 2025, for lines past the caches, which was the fastest they measured. Here it is faster on several cores only. "
                + "Timed on a Ryzen 7 7800X3D, 2026-12-24, 10 M rows with their numbers, keys of 32 and of 64 bits: on one core 75 and 184 ms, and vqsort 111 and 283; on 16 threads 20 and 79 ms, DuckDB 176 and 186, Polars 177 and 174. Grouping 10 M rows with the groups in the order of their keys, on 16 threads, Canopy / DuckDB / Polars, 2026-12-24: 1,000 groups 17.5 / 11 / 8.2, 100,000 39 / 62 / 23, 10 M 57 / 177 / 74, the distinct of 1,000 14 / 9.7 / 5.6. So Polars is faster where groups are fewer than rows by far. Their paper's figures for in-place sorting by scrambled slices are higher than these; it needs a right that was not given here"),
            Grouping when on == Backend.WebGpu => BestKnown(
                "a constant number on average where a table finds the groups, and then the groups are sorted. Otherwise as for Sort",
                EachRow, "from 2,097,152 rows on, where a sample shows at least 64 groups, at most 524,288 and at most one for 8 rows, a hash table finds them and only they are sorted. Otherwise all rows are sorted. "
                + "A faster way is published for more groups than that and is not built here: grouping by partitions, on CUDA, with nothing in it known to need CUDA",
                "Wu, Koutsoukos and Alonso, arXiv 2312.00720. Of 10 M rows in 100 to 100,000 groups the table took 5.0 to 5.2 ms against 8.6 to 10.1 by sorting (RTX 5070 Laptop, 2026-12-24), and in 400,000 groups 2.75 against 7.6 (RTX 4070 SUPER). From a million groups on the laptop card was 20 % slower than before the table. No library was timed against this"),
            Grouping grouping => Of(grouping.Sort, on),
            Sort when on == Backend.Cuda => BestKnown(
                Passes + "In each, n/3,072 tiles one after another, of 12 rows for each thread",
                EachRow, "nothing more if rows are in order. Otherwise the words become one number with no more bits than the values need, and a pass for each 8 of those bits puts them in order. One launch does all of it, and one block alone if it has room for the rows. Where many rows are only sorted to group them, and a sample shows few groups, a hash table finds those and only they are sorted",
                "Adinets and Merrill, arXiv 2206.01784, for the passes. Wu, Koutsoukos and Alonso, arXiv 2312.00720, for the table, and for grouping by partitions, which was up to 68 % faster than sorting above a million groups and is not built here. "
                + "Measured on an RTX 4070 SUPER, in ms on the card. The sort alone, of keys with row numbers, Canopy / CUB SortPairs, 2026-12-24: 32-bit keys 10 M 1.88 / 1.65 and 100 M 18.0 / 16.3, keys below 1,000 10 M 0.94 / 1.60. So CUB is faster on keys that use all 32 bits. "
                + "Each row of a table given its place in the order of 32-bit keys, Canopy / cuDF, 2026-12-24: 1 M rows 0.27 / 0.36 and 10 M 3.61 / 2.9. Before a fact that one rule makes once for each row was only scattered, 100 M took 211 / 51, and 64-bit keys of 1 M, 10 M and 100 M 0.70 / 0.47, 14.7 / 6.0 and 258 / 76; these were not timed again. "
                + "Sums by group, 2026-12-24: of 100 groups Canopy is faster, 10 M rows 1.6 / 3.6 and 100 M 15.7 / 17.5. Of a million groups 5.7 / 4.9 and 81 / 79. Where all 100 M rows are groups of their own cuDF is faster, 121 / 94, giving groups in no order; in order it takes 3443"),
            Sort => BestKnown(Passes + "In each, 2 lg n for the totals of the digits", EachRow, "a pass for each digit in which the words differ, of 8 bits if threads of a subgroup can work together and otherwise of 4. If a sample shows that it helps, all rows are looked at before: nothing more is done if they are in order, and otherwise the words become one number with no more bits than the values need. Few rows are merged instead, which is faster for them. Faster is published and not built here: one pass for each digit, over tiles that wait for each other, where this takes a pass to count and a pass to place",
                "Adinets and Merrill, arXiv 2206.01784, for the passes, and Smith, Levien and Owens, SPAA 2025, for waiting in WebGPU. 4 M keys took 2.4 ms on an RTX 5070 Laptop (2026-12-23), 1,700 M a second. Gridwise, on CUDA, reports 7,000 M a second for 16 M keys on a V100. It was not timed here"),
            Push { Spreads: { } nearest } when on == Backend.Cuda && nearest.Any(s => s.Words >= 0) => BestKnown(
                "c, without rounds, and lg c where long chains are followed over doubling distances",
                "go on with each row once, when its value is final",
                "near values first, up to a limit that rises when next to nothing else is left, and without rounds. If only long chains are left, values go along whole chains at once, over doubling distances",
                "Wang, Fussell and Lin, PPoPP 2021. A faster method is published and not built here: Hu and others, arXiv 2602.10080, were 1.9 to 2.7 times as fast on average as ADDS, by the card, with queues for threads, warps and the whole card, chosen for each graph. Their code was not timed here. Of what they do, longer lists for each warp, and the near or the nearest rows of them first, were not faster here on graphs of a million rows. Several lists of far rows were only counted, not built: along roads they save at most 7 % of the steps, and of the rows of a web graph 7 to 22 %, by how well their width fits it. A limit that rises by steps 4 times as wide, or a quarter as wide, changed nothing on graphs of a million rows, road and web-like ones (zephyrus, 2026-12-24). " + "Measured on an RTX 4070 SUPER, 2026-12-24, in ms, host arrays to host arrays, Canopy / cuGraph: a web graph of 16 M links 38 / 61, a more uneven one 31 / 60, roads 23 / 2447, a road map 17 / 2704, a line of 20,000 rows 1.3 / 11763. Canopy is faster than cuGraph on all of them, and on the two web graphs still was on 2026-12-25, nothing else running: 34.2 / 55.5 and 28.9 / 50.6. " + FewerRounds),
            Push { Spreads: { } spreads } when spreads.Any(s => s.Words >= 0) => on != Backend.Cpu
                ? BestKnown(
                    Waits,
                    "go on with each row once, when its value is final",
                    "every row whose value got better goes on in the next round, whether it is final or not. If long chains are left after some rounds, values go along whole chains at once, over doubling distances",
                    "A faster method is published and not built here: the queues by distance of Hu and others, arXiv 2602.10080, measured on CUDA, and nothing in them is known to need CUDA. Davidson and others, IPDPS 2014, wait with worse values and save work. Over 9 million links that could save 14 to 30 % here at most, and where rounds are many it costs more than it saves. " + "On WebGPU, measured on an RTX 4070 SUPER, in ms, host arrays to host arrays, Canopy / cuGraph: roads 58 / 2447 and a road map 22 / 2704 (2026-12-24), web graphs of 16 M links 45.9 / 55.5 and, more uneven, 51.7 / 50.6 (2026-12-25, nothing else running). " + FewerRounds)
                : BestKnown(
                    Waits,
                    "go on with each row once, when its value is final", "wherever no value leads to a better one, one core takes exactly the best that waits, which is that. Once enough waits, several go on together without rounds, each with the best levels of what it finds, and take from whoever has better ones, so some is done again",
                    "Faster is known: the GAP benchmark suite, with the buckets of Meyer and Sanders 2003, on lists of links that are there already. Measured on a Ryzen 7800X3D, 2026-12-25, nothing else running, in ms, graphs of a million rows, Canopy from the table of links / GAP's search and, after the plus, its making of lists, GAP on Linux under Windows. On one core: roads 129 / 47 + 125, a road map 64 / 25 + 54, a web graph of 16 M links 414 / 78 + 570, random links 96 / 44 + 95. "
                    + "On 16 threads: 33 / 14 + 26, 20 / 18.5 + 15, 97 / 9 + 90 and 24 / 8 + 22. Canopy takes no more than GAP with its lists, but GAP's search alone is faster in every case, on the road map on 16 threads by little. "
                    + "The order is that of Dijkstra 1959. On one core values near the last one have a bucket each (Dial 1969) and the others are in the radix heap of Ahuja, Mehlhorn, Orlin and Tarjan 1990. For many at a time D'Antonio and others (Wasp), SC 2025, who were 1.8 times as fast as GAP on 128 threads with a width of levels chosen for each graph. Here each core finds the width from the first links it goes along: twice what a link adds to a value, divided by the links of a row, as Meyer and Sanders 2003 choose it by the number of links. Along one way, a line or a line with short teeth, one row waits at a time, so no number of cores is faster than one: there it was 50 and 58 ms against 55 and 65 of one core (zephyrus, 2026-12-24). " + FewerRounds),
            Push { Links.Length: > 0 } => BestKnown(
                Waits,
                "look at each row once for each fact it waits for, and wait no longer than the longest of the shortest chains",
                "exactly that, one step after another. If only long chains are left, each row picks one it waits for and follows it over doubling distances, and rows that wait for each other do so as one. That begins once waiting has cost about as much, so both together take at most about twice as long as the better one",
                "Karlin, Manasse, Rudolph and Sleator 1988 for when to begin, and Hirschberg 1976 for doubling. " + FewerRounds),
            Push => BestKnown(Waits, "look at each row once for each fact it waits for", "exactly that, over all rounds together, which is the least work", "How few rounds do with that work is not known. " + FewerRounds
                + " Beamer, Asanovic and Patterson, SC 2012, search from the unreached rows once much waits, which looks at fewer links but needs them listed by their targets as well, and a run has only the lists by their sources. On one core of a 7800X3D (2026-12-24, 2^20 vertices and 16 M links of the R-MAT kind) that looked at 2.2 M links in place of 16.6 M, 25 against 76 ms, but listing the links by their targets took 166 ms, so a run would be slower"),
            Loop { Rounds: not Rounds.Waits } => BestKnown(Doubling, EachRow,
                "each round doubles the distance for one row of 32, picked by a hash of its number, so all rounds together take less than one step for each row. Where a climb of a tree is longer than 4,096 rows, all rows double, which is lg n times as much work",
                "Helman and JaJa, for lists"),
            Loop => BestKnown("c rounds, each a constant number of steps deep, fewer where threads go on for several steps", "as many rounds as facts must wait for each other", "rounds in which, in kernels of cards and where facts spread on a processor, each thread goes on with what it finds for several steps, up to as many as leave no other waiting long. Rounds that grow facts on a processor go one step at a time", FewerRounds + LocalSearch),
            _ => null,
        };

        static (string, string, string, Standing, string?)? Proven(string depth, string least, string method, string? source = null) => (depth, least, method, Standing.Proven, source);

        static (string, string, string, Standing, string?)? BestKnown(string depth, string least, string method, string source) => (depth, least, method, Standing.BestKnown, source);
    }
}
