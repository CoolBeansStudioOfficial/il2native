// live: 1
// (what its statics and its lambdas' cache keep: the rest is freed)
// S3 round 3 (docs/MEMORY-IR.md 6.3, allocation-site objects in the type sets): of the three places this program makes a Counter,
// one makes the object a worker reads through a static, the other two make objects that stay on the main thread. By type
// Counter may be shared; by site only the first allocation may. (IL2NATIVE_NO_SITE_TOKENS=1: the analysis says 3/3, the output is the same.)
// escape: shared Counter
// tokens: Counter 1/3
using System;
using System.Threading;

sealed class Counter
{
    public int N;
}

static class Program
{
    static Counter s_handed = new Counter { N = 5 };

    static void Main()
    {
        var mine = new Counter();
        var also = new Counter();
        mine.N = 3;
        also.N = 4;
        int seen = 0;
        var t = new Thread(() => { seen = s_handed.N * 10; });
        t.Start();
        t.Join();
        long sum = 0;
        for (int i = 0; i < 1000; i++) { mine.N += also.N; sum += mine.N; }
        Console.WriteLine(seen + " " + sum);
    }
}
