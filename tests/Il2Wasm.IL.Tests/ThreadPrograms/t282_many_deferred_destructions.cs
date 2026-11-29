// A store into a shared object lets go of many cycle groups at once (each with a finalizer, so each destruction is deferred
// to the lock's exit and finalized there): more of them than the thread's queue of deferred destructions holds at first.
// The queue grows, and every group's finalizer runs with its members whole. (The Roslyn binder let go of thirteen in one
// store: tools/selfhost-csc.sh.)
// escape: shared Holder
using System;
using System.Collections.Generic;
using System.Threading;

sealed class Res
{
    public static int Bad, Ran;
    public Res? Peer; public string Name;
    public Res(string n) { Name = n; }
    ~Res()
    {
        Interlocked.Increment(ref Ran);
        if (Peer == null || Peer.Name.Length == 0) Interlocked.Increment(ref Bad);
        Peer = null;
    }
}
sealed class Holder { public Res[]? Groups; public List<Res>? List; public int Tick; }

static class Program
{
    static Holder s_holder = new();

    static Res Pair(int i) { var a = new Res("a" + i); var b = new Res("b" + i); a.Peer = b; b.Peer = a; return a; }

    static void Main()
    {
        var worker = new Thread(() => { for (int i = 0; i < 100; i++) { Interlocked.Increment(ref s_holder.Tick); Thread.Yield(); } });
        worker.Start();
        foreach (int count in new[] { 3, 8, 9, 13, 40, 200 })
        {
            var arr = new Res[count];
            for (int i = 0; i < count; i++) arr[i] = Pair(i);
            s_holder.Groups = arr;
            arr = null;
            s_holder.Groups = null;               // all the groups die in this store
            var list = new List<Res>();
            for (int i = 0; i < count; i++) list.Add(Pair(i));
            s_holder.List = list;
            list = null;
            s_holder.List = null;
        }
        worker.Join();
        GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect(); GC.WaitForPendingFinalizers();
        Console.WriteLine(Res.Bad + " " + (Res.Ran == 2 * 2 * (3 + 8 + 9 + 13 + 40 + 200)) + " " + (s_holder.Tick > 0));
    }
}
