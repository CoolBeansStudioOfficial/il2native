// Many cycle groups let go one after another inside a lock (each store of null, or a List's Clear, ends one group while the
// lock is held, so the destructions wait for the lock's exit: 9 to 200 of them, with and without a finalizer). Each
// group's finalizer runs once, with its members whole. (The Roslyn binder's AnalyzedArguments.Clear: tools/selfhost-csc.sh.)
// escape: shared Holder
using System;
using System.Collections.Generic;
using System.Threading;

sealed class Fin
{
    public static int Bad, Ran;
    public Fin? Peer; public string Name;
    public Fin(string n) { Name = n; }
    ~Fin()
    {
        Interlocked.Increment(ref Ran);
        if (Peer == null || Peer.Name.Length == 0) Interlocked.Increment(ref Bad);
        Peer = null;
    }
}
sealed class Plain { public static int Made; public Plain? Peer; public int V; public Plain(int v) { V = v; Made++; } }
sealed class Holder { public Fin?[] Fins = new Fin?[300]; public Plain?[] Plains = new Plain?[300]; public List<Fin> List = new(); public List<Plain> PList = new(); public int Tick; }

static class Program
{
    static Holder s_holder = new();

    static Fin FinPair(int i) { var a = new Fin("a" + i); var b = new Fin("b" + i); a.Peer = b; b.Peer = a; return a; }
    static Plain PlainPair(int i) { var a = new Plain(i); var b = new Plain(i + 1); a.Peer = b; b.Peer = a; return a; }

    static void Main()
    {
        var h = s_holder;
        var worker = new Thread(() => { for (int i = 0; i < 100; i++) { Interlocked.Increment(ref h.Tick); Thread.Yield(); } });
        worker.Start();
        int total = 0;
        foreach (int count in new[] { 1, 7, 8, 9, 10, 13, 17, 40, 200 })
        {
            for (int i = 0; i < count; i++) { h.Fins[i] = FinPair(i); h.Plains[i] = PlainPair(i); }
            lock (h) { for (int i = 0; i < count; i++) { h.Fins[i] = null; h.Plains[i] = null; } }
            for (int i = 0; i < count; i++) { h.List.Add(FinPair(i)); h.PList.Add(PlainPair(i)); }
            lock (h) { h.List.Clear(); h.PList.Clear(); }
            total += 2 * count;
        }
        worker.Join();
        GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect(); GC.WaitForPendingFinalizers();
        Console.WriteLine(Fin.Bad + " " + (Fin.Ran == 2 * total) + " " + Plain.Made + " " + (h.Tick > 0));
    }
}
