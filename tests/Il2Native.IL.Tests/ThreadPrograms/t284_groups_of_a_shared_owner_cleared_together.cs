// A shared owner holds many cycle groups that refer back to it (each member has Up = the owner, and a finalizer), in a
// list and in an array, and lets go of them all in one Clear (or one store): 9 to 200 destructions wait for the one
// region's exit and run there, each finalizer with its group whole. (AnalyzedArguments.Clear of the Roslyn binder holds
// bound nodes that way: tools/selfhost-csc.sh.)
// escape: shared Owner
using System;
using System.Collections.Generic;
using System.Threading;

sealed class Res
{
    public static int Bad, Ran;
    public Res? Peer; public Owner? Up; public string Name;
    public Res(string n) { Name = n; }
    ~Res()
    {
        Interlocked.Increment(ref Ran);
        if (Up == null || Up.Label != "owner") Interlocked.Increment(ref Bad);
        if (Peer == null || Peer.Name.Length == 0) Interlocked.Increment(ref Bad);
        Peer = null; Up = null;
    }
}
sealed class Owner { public string Label = "owner"; public List<Res> All = new(); public Res?[] Slots = new Res?[256]; public int Count; }

static class Program
{
    static Owner s_owner = new();

    static Res Pair(Owner o, int i) { var a = new Res("a" + i) { Up = o }; var b = new Res("b" + i) { Up = o }; a.Peer = b; b.Peer = a; return a; }

    static void Main()
    {
        var o = s_owner;
        int seen = 0;
        var worker = new Thread(() => { for (int i = 0; i < 200; i++) { if (o.Label == "owner") Interlocked.Increment(ref seen); Thread.Yield(); } });
        worker.Start();
        int total = 0;
        foreach (int count in new[] { 1, 8, 9, 10, 13, 17, 40, 200 })
        {
            for (int i = 0; i < count; i++) o.All.Add(Pair(o, i));
            o.All.Clear();
            for (int i = 0; i < count; i++) o.Slots[i] = Pair(o, i);
            Array.Clear(o.Slots, 0, count);
            for (int i = 0; i < count; i++) o.Slots[i] = Pair(o, i);
            for (int i = 0; i < count; i++) o.Slots[i] = null;
            total += 3 * count;
        }
        worker.Join();
        GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect(); GC.WaitForPendingFinalizers();
        Console.WriteLine(Res.Bad + " " + (Res.Ran == 2 * total) + " " + (seen > 0));
    }
}
