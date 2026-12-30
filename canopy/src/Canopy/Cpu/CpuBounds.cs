namespace Canopy.Cpu;

/// <summary>
/// The numbers of rows, and of other things, from which on the CPU back end goes another way. No result depends on any of them, and
/// each way takes any input, so tests give a device other ones: that small inputs go every way.
/// </summary>
sealed record CpuBounds
{
    public static CpuBounds Usual { get; } = new();

    /// <summary>From how many rows on groups are found by a table rather than a sort. A core takes at least as many.</summary>
    public int GroupByTableRows { get; init => field = Within(value, 1, "The rows are divided by it."); } = 1 << 12;

    /// <summary>Up to how many keys that the cores have found are put together by one of them.</summary>
    public int ListedKeys { get; init; } = 1 << 15;

    /// <summary>Below how many rows a sort compares them.</summary>
    public int SortFewRows { get; init; } = 64;

    /// <summary>How many grains of rows a sort, and a grouping, need for several cores.</summary>
    public int SortGrainsForCores { get; init; } = 32;

    /// <summary>From how many rows on a sort of rows goes over the digit at the top first.</summary>
    public int SortFromTopRows { get; init; } = 1 << 17;

    /// <summary>From how many rows on each core adds up its own.</summary>
    public int SharedRows { get; init; } = 1 << 16;

    /// <summary>The fewest rows of a machine that are classified, given their states and finished a few at a time, because not all of them stay near.</summary>
    public int NearRows { get; init; } = 1 << 16;

    /// <summary>Up to how many rows one core expands without counting first.</summary>
    public int ExpandUncountedRows { get; init; } = 1 << 20;

    /// <summary>Up to how many facts that a round found one core puts them in order.</summary>
    public int OrderedFacts { get; init; } = 1 << 5;

    /// <summary>From how many rows on the cores put together what they made.</summary>
    public int CopiedByCoresRows { get; init; } = 1 << 14;

    /// <summary>How many rows of its way up a tree a core can remember at least.</summary>
    public int ClimbRemembered { get; init => field = Within(value, 1, "A climb that remembers no row never comes back."); } = 1 << 10;

    /// <summary>From how many links and facts a closure is found as bits, and how much of that is a share of its own.</summary>
    public int CloseLinks { get; init; } = 1 << 10;

    /// <summary>What setting up rows of bits costs each link, in words of rows; see <see cref="Limits"/>.</summary>
    public int CloseSetup { get; init; } = 20;

    /// <summary>
    /// How many words of rows of bits cost as much as one fact found round by round, so that rows of bits are taken while they have fewer words to go
    /// through than so many times the facts that there could be; see <see cref="Limits"/>.
    /// </summary>
    public int ClosePrice { get; init; } = 32;

    public int CloseShare { get; init => field = Within(value, 1, "The work is divided by it."); } = 1 << 14;

    /// <summary>From how many links for each row on the links are gone over again and again, as they are, before lists of them are made.</summary>
    public int SweptLinks { get; init; } = 8;

    /// <summary>From how many links on the components of a graph are peeled by several cores.</summary>
    public int SplitLinks { get; init => field = Within(value, 1, "A graph without links has nothing to peel."); } = 1 << 17;

    /// <summary>The rows of a chunk that claimed facts are written into, as a power of two, and the rows that claim at once.</summary>
    public int ClaimChunkBits { get; init => field = Within(value, 5, "A chunk holds a batch, and the number of a row in it and of the chunk fit a place.", 16); } = 12;

    public int ClaimBatch { get; init => field = Within(value, 16, "A kernel puts as many rows at once as a vector has."); } = 512;

    /// <summary>How many times as many parts as a kernel has for other rows, at most, one that claims has.</summary>
    public int ClaimFan { get; init => field = Within(value, 1, "A grain is divided by it."); } = 16;

    /// <summary>For how many more facts a growing table makes room at least.</summary>
    public int GrownRows { get; init; } = 1 << 10;

    /// <summary>Up to how many bytes that a kernel looks in none are asked for ahead: what the last cache holds.</summary>
    public int NearBytes { get; init; } = (int)Math.Min(Sorting.LastCache, int.MaxValue);

    /// <summary>From how many rows on those with the same list are put together for a kernel that keeps a list for each row.</summary>
    public int TogetherRows { get; init; } = 1 << 10;

    /// <summary>
    /// How many rows a core goes over before it moves what they made to its place: what they make and read stays in its second cache, also where two threads share that. Measured warm with 16 threads on a
    /// Ryzen 7800X3D, blocks of 8,192, 16,384, 32,768, 65,536 and 131,072: a filter that keeps half of 10 M rows 0.63, 0.52, 0.59, 0.97 and 1.47 ms, one that keeps 1 % of 1 M rows 0.061, 0.056, 0.075, 0.076
    /// and 0.077, a rule that follows a reference from 1 M rows 0.31, 0.32, 0.37, 0.38 and 0.53. Code that .NET has not translated to the end yet needs a long start for each block, so of two sizes that are as
    /// good the larger one is right. Four times as many rows are the fewest for which a core does so, and a kernel that looks at some rows to see how to go on has enough of them.
    /// </summary>
    public int TurnRows { get; init => field = Within(value, 1, "A block without rows never ends."); } = 1 << 14;

    /// <summary>From how many rows on a part of a kernel looks how many of 256 of them find a key, and below how many a filter says first which keys are not there.</summary>
    public int SampledRows { get; init; } = 1 << 14;

    public int SeldomFound { get; init; } = 96;

    /// <summary>Up to how many slots none is asked for ahead.</summary>
    public int NearSlots { get; init; } = 1 << 18;

    /// <summary>From how many rows on a kernel that makes a set looks for rows that are there twice.</summary>
    public int LookTwiceRows { get; init; } = 1 << 16;

    /// <summary>How few of the best facts are not worth another bucket, on one core and for each of several.</summary>
    public int BestFew { get; init; } = 128;

    public int PreferredFew { get; init; } = 1024;

    public int BestTogetherFacts { get; init; } = 1024;

    /// <summary>How much of what spreads a core takes, and how long it goes on with it.</summary>
    public int PushShare { get; init => field = Within(value, 1, "What waits is divided by it."); } = 256;

    public int PushTurn { get; init => field = Within(value, 1, "A core that takes nothing never ends."); } = 1 << 14;

    public int ImproveShare { get; init => field = Within(value, 1, "What was found is divided by it."); } = 64;

    /// <summary>How many facts the cores that go on together hand each other at once.</summary>
    public int TogetherChunk { get; init => field = Within(value, 1, "A chunk without room takes nothing."); } = 64;

    /// <summary>Up to how much work the closure of a composition puts few rows in order.</summary>
    public int CompositionFew { get; init; } = 16;

    static int Within(int value, int least, string why, int most = int.MaxValue) =>
        value >= least && value <= most ? value : throw new ArgumentOutOfRangeException(nameof(value), value, why);

    /// <summary>Bounds that are each the usual one, the lowest that is right, or any between it and several times the usual one.</summary>
    /// <param name="isLowest">All are the lowest.</param>
    public static CpuBounds Chosen(Random random, bool isLowest)
    {
        int One(int usual, int lowest) =>
            isLowest ? lowest : random.Next(3) switch { 0 => usual, 1 => lowest, _ => Math.Max(lowest, (int)Math.Pow(2, random.NextDouble() * (Math.Log2(Math.Max(usual, 1)) + 1))) };
        var bits = Math.Clamp(One(12, 5), 5, 16);
        return new()
        {
            GroupByTableRows = One(1 << 12, 1), ListedKeys = One(1 << 15, 0), SortFewRows = One(64, 0), SortGrainsForCores = One(32, 0),
            SortFromTopRows = One(1 << 17, 1), SharedRows = One(1 << 16, 1), NearRows = One(1 << 16, 1), ExpandUncountedRows = One(1 << 20, 0), OrderedFacts = One(1 << 5, 0),
            CopiedByCoresRows = One(1 << 14, 0), ClimbRemembered = One(1 << 10, 1), CloseLinks = One(1 << 10, 0), CloseSetup = One(20, 0),
            ClosePrice = isLowest || random.Next(3) == 0 ? int.MaxValue : One(32, 1),
            CloseShare = One(1 << 14, 1), SweptLinks = One(8, 0), SplitLinks = One(1 << 17, 1), ClaimChunkBits = bits, ClaimBatch = Math.Clamp(One(512, 16), 16, 1 << bits),
            ClaimFan = One(16, 1), GrownRows = One(1 << 10, 1), NearSlots = One(1 << 18, 0), LookTwiceRows = One(1 << 16, 1), BestFew = One(128, 1),
            PreferredFew = One(1024, 1), BestTogetherFacts = One(1024, 1), PushShare = One(256, 1), PushTurn = One(1 << 14, 1), ImproveShare = One(64, 1),
            TogetherChunk = One(64, 1), CompositionFew = One(16, 0), NearBytes = One(Usual.NearBytes, 0), TogetherRows = One(1 << 10, 2), SampledRows = One(1 << 14, 1), TurnRows = One(1 << 14, 8), SeldomFound = isLowest ? 257 : random.Next(258),
        };
    }
}
