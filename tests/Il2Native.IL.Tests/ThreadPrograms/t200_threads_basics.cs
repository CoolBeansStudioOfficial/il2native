// live: 1
// (what its statics and its lambdas' cache keep: the rest is freed)
// Threads in the IL front end (docs/MEMORY-IR.md section 6): a volatile flag and Volatile.Read/Write spun on by two threads,
// a lock taken by four, a static constructor raced by four threads (it runs once, the others wait for it), [ThreadStatic]
// statics each thread's own (references in them let go when the thread ends: counted by finalizers), Task.Run results
// and an async method's, every object freed once all is let go.
using System;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;

sealed class Obj
{
    public static int Live;
    public int V;
    public Obj(int v) { V = v; Interlocked.Increment(ref Live); }
    ~Obj() { Interlocked.Decrement(ref Live); }
}

static class Slow
{
    public static readonly int Value;
    public static int Runs;
    static Slow() { Interlocked.Increment(ref Runs); Thread.Sleep(20); Value = 7; }
}

static class P
{
    static volatile bool s_go;
    static bool s_done;
    static long s_value;
    [ThreadStatic] static Obj? t_obj;
    [ThreadStatic] static int t_n;

    static async Task<Obj> MakeAsync(int k) { await Task.Yield(); var o = new Obj(k); await Task.Delay(1); return o; }
    [MethodImpl(MethodImplOptions.NoInlining)] static int Pool() { var ts = new Task<Obj>[4]; for (int i = 0; i < 4; i++) { int k = i; ts[i] = Task.Run(() => new Obj(k * 10)); } int s = 0; foreach (var t in ts) s += t.Result.V; return s; }
    [MethodImpl(MethodImplOptions.NoInlining)] static int Async() => MakeAsync(5).GetAwaiter().GetResult().V;
    static int Left() { for (int i = 0; i < 50 && Volatile.Read(ref Obj.Live) > 0; i++) { Thread.Sleep(10); GC.Collect(); GC.WaitForPendingFinalizers(); } return Volatile.Read(ref Obj.Live); }

    static void Main()
    {
        var t = new Thread(() => { while (!s_go) { } s_value = 42; Volatile.Write(ref s_done, true); });
        t.Start();
        Thread.Sleep(5);
        s_go = true;
        while (!Volatile.Read(ref s_done)) { }
        t.Join();
        Console.WriteLine("flag " + s_value);

        var gate = new object();
        int n = 0;
        var ws = new Thread[4];
        for (int i = 0; i < 4; i++) { ws[i] = new Thread(() => { for (int k = 0; k < 5000; k++) lock (gate) n++; }); ws[i].Start(); }
        foreach (var w in ws) w.Join();
        Console.WriteLine("lock " + n);

        var seen = new int[4];
        for (int i = 0; i < 4; i++) { int k = i; ws[i] = new Thread(() => seen[k] = Slow.Value); }
        foreach (var w in ws) w.Start();
        foreach (var w in ws) w.Join();
        Console.WriteLine("cctor " + string.Join(",", seen) + " ran " + Slow.Runs);

        t_n = 1; t_obj = new Obj(-1);
        var sums = new int[3];
        for (int i = 0; i < 3; i++) { int k = i; ws[i] = new Thread(() => { t_obj = new Obj(k); for (int j = 0; j <= k; j++) t_n++; sums[k] = t_n * 10 + t_obj.V; }); ws[i].Start(); }
        for (int i = 0; i < 3; i++) ws[i].Join();
        Console.WriteLine("thread statics " + string.Join(",", sums) + " main " + t_n + " " + t_obj.V);
        t_obj = null;
        Console.WriteLine("left " + Left());

        Console.WriteLine("pool " + Pool() + " left " + Left());
        Console.WriteLine("async " + Async() + " left " + Left());
    }
}
