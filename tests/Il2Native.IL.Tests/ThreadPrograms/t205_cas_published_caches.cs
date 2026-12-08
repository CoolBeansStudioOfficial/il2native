// live: 0
// Objects published by Interlocked.CompareExchange of a reference from many threads at once (RuntimeType's lazily made TypeCache is such a one): every thread ends with the one
// object the slot holds, none is freed while the slot or a thread holds it (its flags stay what the threads wrote), and every object is freed in the end.
using System;
using System.Threading;

sealed class Info { public int V; }

sealed class Cache
{
    public int Flags;
    public int Cached;
    public object? Extra;
    public Info? Info;
}

sealed class Holder
{
    Cache? cache;
    public Cache Cache => Volatile.Read(ref cache) ?? Interlocked.CompareExchange(ref cache, new Cache(), null) ?? cache!;

    // (the same through the object overloads, as a field of type object: Volatile.Read(ref object), Interlocked.CompareExchange(ref object, object, object))
    object? raw;
    public Cache Raw => (Cache)(Volatile.Read(ref raw) ?? Interlocked.CompareExchange(ref raw, new Cache(), null) ?? raw!);

    public void SetFlag(int flag, bool value)
    {
        Cache c = Cache;
        int old = c.Flags;
        int next = value ? (old | flag) : old;
        if (Interlocked.CompareExchange(ref c.Flags, next, old) == old)
        {
            int oc = c.Cached;
            Interlocked.CompareExchange(ref c.Cached, oc | flag, oc);
        }
    }

    public bool Flag(int flag)
    {
        Cache c = Cache;
        if ((c.Cached & flag) != 0) return (c.Flags & flag) != 0;
        SetFlag(flag, (flag & 5) != 0);
        return (Cache.Flags & flag) != 0;
    }
}

static class Program
{
    static void Main()
    {
        const int Holders = 400, Threads = 8;
        var all = new Holder[Holders];
        for (int i = 0; i < Holders; i++) all[i] = new Holder();
        var go = new ManualResetEventSlim();
        long wrong = 0;
        var threads = new Thread[Threads];
        for (int t = 0; t < Threads; t++)
        {
            int id = t;
            threads[t] = new Thread(() =>
            {
                go.Wait();
                for (int i = 0; i < Holders; i++)
                {
                    var h = all[(i + id * 7) % Holders];
                    // the flags 1 and 4 are true, the others false, whichever thread asks first
                    for (int f = 1; f <= 16; f <<= 1)
                        if (h.Flag(f) != ((f & 5) != 0)) Interlocked.Increment(ref wrong);
                    var c = h.Cache;
                    if (h.Raw.Flags != 0 && h.Raw.Info != null && h.Raw.Flags < 0) Interlocked.Increment(ref wrong);
                    h.Raw.Extra ??= "x";
                    var info = new Info { V = id };
                    Interlocked.CompareExchange(ref c.Info, info, null);
                    if (c.Info == null) Interlocked.Increment(ref wrong);
                }
            });
            threads[t].Start();
        }
        go.Set();
        foreach (var t in threads) t.Join();
        int same = 0;
        foreach (var h in all) if (ReferenceEquals(h.Cache, h.Cache) && h.Cache.Info != null) same++;
        Console.WriteLine("wrong " + wrong + " published " + same);
        for (int i = 0; i < Holders; i++) all[i] = null!;
    }
}
