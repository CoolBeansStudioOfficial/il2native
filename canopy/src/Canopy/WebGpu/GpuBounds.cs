namespace Canopy.WebGpu;

/// <summary>
/// The numbers of rows, and of other things, from which on the WebGPU back end goes another way. No result depends on any of them, so
/// tests give a device other ones: that small inputs go every way.
/// </summary>
sealed record GpuBounds
{
    /// <summary>The bounds of a card.</summary>
    /// <param name="isDedicated">
    /// The adapter says that it is a card of its own, with memory of its own. Passes that move every row are cheap there, and dear where
    /// the card shares the processor's memory. A browser does not say, so it is false there.
    /// </param>
    public static GpuBounds Usual(bool isDedicated) => new() { AtOnceFrom = isDedicated ? 17 : 0, SortsBucketsFrom = isDedicated ? 0 : 64,
        DigitsFrom = isDedicated ? GpuRecording.UsualDigitsFrom : GpuRecording.UsualDigitsFromInProcessor, FarFrom = isDedicated ? 22 : 31 };

    /// <summary>
    /// The fewest rounds that are recorded of a loop without a limit. Where a 256th of it for each unit of the square root of an
    /// input's rows is more, that many are recorded.
    /// </summary>
    public int FirstRounds
    {
        get;
        init => field = value >= 1 ? value : throw new ArgumentOutOfRangeException(nameof(value), value, "A repeat that records no round goes nowhere.");
    } = 64;

    /// <summary>In how many parts the kernels of rules are run, or zero for what the longest input and the chip call for.</summary>
    public int Parts { get; init; }

    /// <summary>From how many rows on, as a power of two, sorting goes by digits and not by merging.</summary>
    public int DigitsFrom { get; init; } = GpuRecording.UsualDigitsFrom;

    /// <summary>From how many rows of the longest input on, as a power of two, totals are found in one pass, see <see cref="GpuRecording"/>.</summary>
    public int AtOnceFrom { get; init; }

    /// <summary>
    /// From how many rows of the longest input on, as a power of two, the rows of a join's buckets are put in order by sorting all rows, where
    /// sorting goes by digits in one pass. On a card of its own (RTX 4070 SUPER) that is faster than putting each row in its bucket and then
    /// each bucket in order: 10 million rows with 10 million take 16.9 ms and not 23.9. On a chip in the processor (AMD) it is slower, 39.6 ms
    /// and not 34.3 for 1 million rows that each have one match, 62.9 and not 57.8 for four.
    /// </summary>
    public int SortsBucketsFrom { get; init; }

    /// <summary>
    /// Up to how many rows, as a power of two, the sort in one sweep tells its passes apart by what their tiles say, for which 28 bits are left to count.
    /// With more rows it clears that before each pass.
    /// </summary>
    public int SweptRowsInAPass { get; init; } = 28;

    /// <summary>
    /// Above how many rows, as a power of two, those that go to places in any order are first put together by where that is, so that what is written at about the
    /// same time is in the card's cache. A chip in the processor never does it.
    /// </summary>
    public int FarFrom { get; init; } = 22;

    /// <summary>The most words of the heap that a kernel may see through one binding, as a power of two.</summary>
    public int WindowBits
    {
        get;
        init => field = value >= 18 ? value : throw new ArgumentOutOfRangeException(nameof(value), value, "A window holds the heads of a script and the smallest heap.");
    } = 30;

    /// <summary>From how many rows on groups may be found by a hash table rather than a sort.</summary>
    public uint HashRows { get; init; } = 1u << GpuHashing.LeastRows;

    /// <summary>How many times its links a closure finds in facts before it is found as rows of bits instead, or <see cref="int.MaxValue"/> for never.</summary>
    public int CloseAfter { get; init; } = GpuClosing.After;

    /// <summary>The fewest links for each place for which a closure is found as rows of bits, or 0 for any.</summary>
    public int CloseLinksForPlace { get; init; } = GpuClosing.LinksForPlace;

    /// <summary>The fewest number that the places which only commands need have, so that tests number them as a program with very many columns does.</summary>
    public int SlotsFrom { get; init; }

    /// <summary>After how many rounds of a repeat facts are peeled, and links are found that lead further than one.</summary>
    public int RoundsBeforePeeling { get; init; } = 15;

    public int RoundsBeforeShortcuts { get; init; } = 8;

    /// <summary>
    /// A window for tests. The least heap of a run is seen through four of these. The narrowest that is right would do as well, but as a kernel has few
    /// bindings, a run would then have five megabytes, which many small programs need more than.
    /// </summary>
    public const int NarrowWindow = 20;

    /// <summary>Bounds that are each the usual one, the lowest that is right, or any between it and more than the usual one.</summary>
    /// <param name="isLowest">All are the lowest.</param>
    public static GpuBounds Chosen(Random random, bool isLowest, bool isDedicated)
    {
        var usual = Usual(isDedicated);
        int One(int value, int lowest) =>
            isLowest ? lowest : random.Next(3) switch { 0 => value, 1 => lowest, _ => random.Next(lowest, 2 * value + 2) };
        return new()
        {
            FirstRounds = One(usual.FirstRounds, 1), DigitsFrom = One(usual.DigitsFrom, 0), AtOnceFrom = One(17, 0), SweptRowsInAPass = One(usual.SweptRowsInAPass, 0), FarFrom = Math.Min(30, One(usual.FarFrom, 0)), SortsBucketsFrom = isLowest || random.Next(2) == 0 ? 0 : 64,
            WindowBits = !isLowest && random.Next(2) == 0 ? usual.WindowBits : NarrowWindow, HashRows = 1u << Math.Min(30, One(GpuHashing.LeastRows, 0)),
            RoundsBeforePeeling = One(usual.RoundsBeforePeeling, 1), RoundsBeforeShortcuts = One(usual.RoundsBeforeShortcuts, 1),
            SlotsFrom = isLowest || random.Next(3) == 0 ? 70_000 : 0, Parts = isLowest || random.Next(4) == 0 ? 3 : 0,
            CloseAfter = random.Next(4) == 0 && !isLowest ? int.MaxValue : One(usual.CloseAfter, 0), CloseLinksForPlace = One(usual.CloseLinksForPlace, 0),
        };
    }
}
