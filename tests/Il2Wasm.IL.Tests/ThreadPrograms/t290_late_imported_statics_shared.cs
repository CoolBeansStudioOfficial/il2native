// S3: a method lowering reaches that the thread escape analysis never saw (a late import: the runtime's helpers generated code
// calls, a generic instantiation only the last round names) is outside its call graph, so the statics it touches would look
// the main thread's alone, its Interlocked operations plain and its loads counted plainly. In a threaded build such a function is
// treated as shared in everything it does (FunctionLowering.LateMethod). Here both threads rent and return arrays of ArrayPool<int>.Shared
// (its s_shared static, and the per-core partitions' compare-exchanges) and compare ushorts through EqualityComparer<ushort>.Default
// (a static filled by an Interlocked.CompareExchange); a lost update shows as a rented array another thread wrote into, or a lost count.
using System;
using System.Buffers;
using System.Collections.Generic;
using System.Threading;

static class P
{
    static int s_stop;

    static long Churn(int seed)
    {
        long bad = 0, n = 0;
        var cmp = EqualityComparer<ushort>.Default;
        for (int i = 0; i < 20000; i++)
        {
            var a = ArrayPool<int>.Shared.Rent(32 + (i & 3) * 16);
            for (int k = 0; k < 32; k++) a[k] = seed + k;
            if (cmp.Equals((ushort)(i & 7), 3)) n++;
            for (int k = 0; k < 32; k++) if (a[k] != seed + k) bad++;
            ArrayPool<int>.Shared.Return(a);
            // (the instantiations the runtime's own code names: a long and a char formatted, a list of ints grown, an uninitialized int array)
            n += ((long)i * 1000003L).ToString().Length + ((char)('a' + (i & 7))).ToString().Length + (GC.AllocateUninitializedArray<int>(8).Length == 8 ? 1 : 0);
            if ((i & 1023) == 0) { var l = new List<int>(); for (int k = 0; k < 40; k++) l.Add(k); n += l.Count; }
        }
        return bad * 1000000 + n;
    }

    static void Main()
    {
        long w = 0;
        var t = new Thread(() => w = Churn(1000));
        t.Start();
        long m = Churn(2000);
        t.Join();
        Console.WriteLine("main " + m + " worker " + w);
    }
}
