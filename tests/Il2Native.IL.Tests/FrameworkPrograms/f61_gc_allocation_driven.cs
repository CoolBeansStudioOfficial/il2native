// What allocation does to the GC's counts (SPEC 5.4): GC.GetAllocatedBytesForCurrentThread and GetTotalAllocatedBytes
// grow by what the program allocates, whether the objects live or not; and allocating, without GC.Collect, makes
// generation 0 collections (CollectionCount(0), GCMemoryInfo.Index), as .NET's gen0 budget does. .NET's exact counts and
// sizes are its own (its budget, its object sizes, a background GC), so every check is a lower bound, a delta or an
// ordering. GetGCMemoryInfo by kind: the last collection of the kind.
using System;

static class Program
{
    static object? s_sink;

    static void Main()
    {
        long a0 = GC.GetAllocatedBytesForCurrentThread(), t0 = GC.GetTotalAllocatedBytes(true);
        // (each dies at the next store: the allocator reuses its block, the count still grows)
        for (int i = 0; i < 1000; i++) s_sink = new byte[100];
        long a1 = GC.GetAllocatedBytesForCurrentThread(), t1 = GC.GetTotalAllocatedBytes(true);
        Console.WriteLine("thread bytes grew by the arrays: " + (a1 - a0 >= 100 * 1000));
        Console.WriteLine("total bytes grew by the arrays: " + (t1 - t0 >= 100 * 1000));
        Console.WriteLine("thread bytes never shrink: " + (GC.GetAllocatedBytesForCurrentThread() >= a1));

        int c0 = GC.CollectionCount(0), c1 = GC.CollectionCount(1), c2 = GC.CollectionCount(2);
        long index = GC.GetGCMemoryInfo().Index;
        // 256 MB in small arrays, none kept
        for (int i = 0; i < 256 * 1024; i++) s_sink = new byte[1000];
        s_sink = null;
        int d0 = GC.CollectionCount(0), d1 = GC.CollectionCount(1), d2 = GC.CollectionCount(2);
        Console.WriteLine("allocating collected generation 0: " + (d0 > c0));
        Console.WriteLine("ordered: " + (d0 >= d1 && d1 >= d2) + ", gen1 and gen2 never fell: " + (d1 >= c1 && d2 >= c2));
        var info = GC.GetGCMemoryInfo();
        Console.WriteLine("GCMemoryInfo.Index rose: " + (info.Index > index) + ", generation in range: " + (info.Generation >= 0 && info.Generation <= GC.MaxGeneration));
        Console.WriteLine("available memory: " + (info.TotalAvailableMemoryBytes > 0));
        Console.WriteLine("heap size: " + (info.HeapSizeBytes > 0) + ", committed: " + (info.TotalCommittedBytes > 0));

        GC.Collect();
        var full = GC.GetGCMemoryInfo(GCKind.FullBlocking);
        Console.WriteLine("full blocking: index " + (full.Index > 0) + ", generation " + full.Generation);
        var any = GC.GetGCMemoryInfo(GCKind.Any);
        Console.WriteLine("any is the latest: " + (any.Index >= full.Index));
        GC.Collect(0);
        var eph = GC.GetGCMemoryInfo(GCKind.Ephemeral);
        Console.WriteLine("ephemeral after Collect(0): index " + (eph.Index > full.Index) + ", generation below 2 " + (eph.Generation < 2));
        Console.WriteLine("any after Collect(0) is it: " + (GC.GetGCMemoryInfo().Index >= eph.Index));
        try { GC.GetGCMemoryInfo((GCKind)7); Console.WriteLine("kind 7: no exception"); }
        catch (ArgumentOutOfRangeException e) { Console.WriteLine("kind 7: ArgumentOutOfRangeException " + e.ParamName); }
        Console.WriteLine("pause duration not negative: " + (GC.GetTotalPauseDuration() >= TimeSpan.Zero));
    }
}
