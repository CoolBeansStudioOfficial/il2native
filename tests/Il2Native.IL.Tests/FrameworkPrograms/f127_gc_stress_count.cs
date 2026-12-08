// gc-stress
// A build for collection stress (--gc-stress, IL2NATIVE_GC_STRESS=1) counts each allocation as a collection in
// GC.CollectionCount, as a runtime that collects before every allocation does: NetWasm's cases of that name probe it with
// `!RuntimeFeature.IsDynamicCodeSupported && GC.CollectionCount(0) == collections` (desktop .NET only computes the expected
// value). A counter and no collector: the counts of a program without the flag are unchanged (f60-f62's).
using System;
using System.Runtime.CompilerServices;

static class Program
{
    static object? Probe;

    static void Main()
    {
        Probe = new object();
        var collections = GC.CollectionCount(0);
        Probe = new object();
        bool counted = GC.CollectionCount(0) != collections;
        Console.WriteLine(RuntimeFeature.IsDynamicCodeSupported ? "counted" : counted ? "counted" : "not counted");
        int before = GC.CollectionCount(0);
        GC.Collect();
        Console.WriteLine(GC.CollectionCount(0) > before);
        Console.WriteLine(GC.CollectionCount(2) >= 1);
    }
}
