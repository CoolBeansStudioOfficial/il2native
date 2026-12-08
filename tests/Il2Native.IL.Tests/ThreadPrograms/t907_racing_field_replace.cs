// Shared reference fields in the threaded build (Lower/FunctionLowering.Threads.cs, locked refs): a load of a field another
// thread may store takes the value counted under the lock, a store exchanges it there, so a reader racing a writer that
// replaces the field sees the old object still counted or the new one, never a freed one. Here two writers keep replacing
// a static and a field while two readers, started together with them, read through them.
// IL2NATIVE_LOCKED_REFS_BREAK=1 (plain loads and stores, as IL2NATIVE_NO_LOCKED_REFS=1, a measurement) lets a reader read
// an object a writer just freed. IL2NATIVE_THREAD_ESCAPE_BREAK=1 (every value of the program's methods taken as one
// thread's: plain counts and slots) fails the same way.
using System;
using System.Threading;

sealed class Item { public string Tag; public long V; public Item(int v) { V = v; Tag = v % 2 == 0 ? "even" : "odd"; } }
sealed class Box { public Item Cur = new Item(0); }

static class Program
{
    static Item s_item = new Item(0);
    static readonly Box s_box = new();
    static readonly int[] s_ready = new int[4];
    static volatile bool s_go;
    static long s_seen;

    static void Wait(int w) { Volatile.Write(ref s_ready[w], 1); while (!s_go) Thread.SpinWait(1); }

    static void Writer(int w)
    {
        Wait(w);
        for (int i = 1; i <= 100000; i++) { s_item = new Item(i); s_box.Cur = new Item(i + 1); }
    }

    static void Reader(int w)
    {
        Wait(w);
        long seen = 0;
        for (int i = 0; i < 100000; i++) { var a = s_item; var b = s_box.Cur; seen += a.Tag.Length + b.Tag.Length + (a.V >= 0 ? 1 : 0); }
        Interlocked.Add(ref s_seen, seen > 0 ? 1 : 0);
    }

    static void Main()
    {
        var ts = new Thread[4];
        for (int w = 0; w < 4; w++) { int k = w; ts[w] = new Thread(() => { if (k < 2) Writer(k); else Reader(k); }); ts[w].Start(); }
        for (int w = 0; w < 4; w++) while (Volatile.Read(ref s_ready[w]) == 0) Thread.Sleep(1);
        s_go = true;
        foreach (var t in ts) t.Join();
        Console.WriteLine("readers done " + s_seen);
        Console.WriteLine(s_item.Tag + " " + s_box.Cur.Tag);
    }
}
