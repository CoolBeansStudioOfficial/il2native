namespace Canopy.Cuda;

/// <summary>
/// The numbers of rows, and of other things, from which on the CUDA back end goes another way. No result depends on any of them, so tests
/// give a device other ones: that small inputs go every way.
/// </summary>
sealed record CudaBounds
{
    public static CudaBounds Usual { get; } = new();

    /// <summary>From how many rows on groups may be found by a hash table rather than a sort.</summary>
    public uint HashRows { get; init; } = 1u << 22;

    /// <summary>How many times its links a closure finds in facts before it is found as rows of bits instead, or <see cref="int.MaxValue"/> for never.</summary>
    public int CloseAfter { get; init; } = CudaClosing.After;

    /// <summary>The fewest number that the places which only commands need have, so that tests number them as a program with very many columns does.</summary>
    public int SlotsFrom { get; init; }

    /// <summary>Above how many places components are peeled by rounds.</summary>
    public int ComponentsFew { get; init; } = CudaComponents.Few;

    /// <summary>Above how many rows a sort takes more than one block. One block takes <see cref="CudaSorting.RowsInBlock"/> at most.</summary>
    public int SortBlockRows
    {
        get;
        init => field = value >= 0 && value <= CudaSorting.RowsInBlock ? value : throw new ArgumentOutOfRangeException(nameof(value), value, "One block sorts no more rows than that.");
    } = CudaSorting.RowsInBlock;

    /// <summary>
    /// Above how many rows kernels that can have fewer threads in a block do, with more rows for each. On an RTX 5070 Laptop filters took 7 to 16 % longer with those for 300,000 rows,
    /// and 5 to 13 % less for 1,000,000 (2026-12-31).
    /// </summary>
    public int ManyRows { get; init => field = Math.Max(value, 0); } = 3 << 18;

    /// <summary>
    /// Above how many rows what is written to places in any order is first put together by regions of them. Fewer places than that are in the card's cache anyway.
    /// </summary>
    public int FarRows { get; init => field = Math.Max(value, CudaSorting.RowsInBlock); } = 1 << 22;

    /// <summary>
    /// Above how many rows the next 32 bits of long keys move along while the first are sorted by. With fewer, reading them afterwards takes less.
    /// </summary>
    public int CarryRows { get; init => field = Math.Max(value, CudaSorting.RowsInBlock); } = 1 << 22;

    /// <summary>For how many rows more than others found the tables of a flow have room at first, if there is enough memory. They never begin with less than 64.</summary>
    public int FlowRows { get; init; } = 4096;

    /// <summary>How many rounds of a loop with few commands the card does each time it goes round. With more commands these are fewer.</summary>
    public int RoundsAtOnce { get; init; } = 4;

    /// <summary>How many times the most room that all counted results could need has to be free, so that they are recorded without a second pass.</summary>
    public int AmpleTimes { get; init; } = 2;

    /// <summary>Whether the heap is pushed together after every preparation, not only when a column finds no stretch, so that tests find whatever keeps an address.</summary>
    public bool PushesAlways { get; init; }

    /// <summary>Whether the block that prepares carries out commands with few rows itself.</summary>
    public bool CarriesOutFew { get; init; } = true;

    /// <summary>
    /// For how many nanoseconds a kernel goes on that ends only when nothing is left to do. Then another one goes on. An operating system that
    /// shows something with the card stops a kernel that takes two seconds, and does not show anything until it ends.
    /// </summary>
    public ulong LongestKernel { get; init; } = 200_000_000;

    /// <summary>Bounds that are each the usual one, the lowest that is right, or any between it and more than the usual one.</summary>
    /// <param name="isLowest">All are the lowest.</param>
    public static CudaBounds Chosen(Random random, bool isLowest)
    {
        int One(int usual, int lowest) =>
            isLowest ? lowest : random.Next(3) switch { 0 => usual, 1 => lowest, _ => Math.Max(lowest, (int)Math.Pow(2, random.NextDouble() * (Math.Log2(usual) + 1))) };
        return new()
        {
            HashRows = (uint)One(1 << 22, 0), CloseAfter = !isLowest && random.Next(4) == 0 ? int.MaxValue : One(CudaClosing.After, 0),
            ComponentsFew = One(CudaComponents.Few, 0), SortBlockRows = Math.Min(CudaSorting.RowsInBlock, One(CudaSorting.RowsInBlock, 0)),
            CarriesOutFew = !isLowest && random.Next(2) == 0, SlotsFrom = isLowest || random.Next(3) == 0 ? 70_000 : 0, LongestKernel = !isLowest && random.Next(3) == 0 ? 1_000_000UL : 200_000_000,
            FarRows = One(1 << 22, CudaSorting.RowsInBlock), ManyRows = One(3 << 18, 0), CarryRows = One(1 << 22, CudaSorting.RowsInBlock), PushesAlways = !isLowest && random.Next(4) == 0, RoundsAtOnce = One(4, 1), FlowRows = One(4096, 64), AmpleTimes = random.Next(2) == 0 ? 2 : int.MaxValue,
        };
    }
}
