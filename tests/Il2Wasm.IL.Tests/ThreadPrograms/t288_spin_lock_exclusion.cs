// live: 0
// A lock on a static word, taken by a compare-exchange loop and given back by an atomic store, taken by two threads a million
// times in all, with a large allocation under it now and then (the memory grows): nobody is ever inside with another, and a
// counter bumped under it loses nothing. (Written while a table's lock seemed to let two threads in; the lock holds.)
using System;
using System.Threading;

static class Program
{
    static int s_lock;
    static int s_in;
    static int s_bad;
    static int s_count;
    static byte[]? s_keep;

    static void Spin()
    {
        for (int i = 0; i < 500000; i++)
        {
            while (Interlocked.CompareExchange(ref s_lock, 1, 0) != 0) { }
            if (Interlocked.Increment(ref s_in) != 1) s_bad++;
            s_count++;
            if (i % 5000 == 0) s_keep = new byte[2000000];
            Interlocked.Decrement(ref s_in);
            Volatile.Write(ref s_lock, 0);
        }
    }

    static void Main()
    {
        var a = new Thread(Spin); var b = new Thread(Spin);
        a.Start(); b.Start(); a.Join(); b.Join();
        s_keep = null;
        Console.WriteLine("count " + s_count + " two inside " + s_bad);
    }
}
