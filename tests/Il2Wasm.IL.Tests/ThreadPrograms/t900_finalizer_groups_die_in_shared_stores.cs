// Cycle groups with finalizers die through a store into a shared object (the store lets go of the last reference under the
// region's lock, so the group's destruction is deferred to the lock's exit, and its finalizers run after): the members of
// the group are still there for each finalizer, and a ConditionalWeakTable (its container has a finalizer) in a group is
// no different. The Roslyn binder reached this with a list of arguments held by a pooled builder (tools/selfhost-csc.sh).
// escape: shared Owner, Shared
using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Threading;

sealed class Res
{
    public static int Bad, Ran;
    public Res? Peer; public Owner? Up; public readonly List<Res> Kids = new(); public string Name;
    public Res(string n) { Name = n; }
    ~Res()
    {
        Interlocked.Increment(ref Ran);
        if (Up == null || Up.Label != "owner") Interlocked.Increment(ref Bad);
        if (Peer == null || Peer.Name.Length == 0) Interlocked.Increment(ref Bad);
        foreach (var k in Kids) if (k.Name != "kid") Interlocked.Increment(ref Bad);
        Peer = null; Up = null;
    }
}
sealed class Owner { public string Label = "owner"; public List<Res> All = new(); public Res? First; public Res? Second; }
sealed class Shared { public Res? Slot; public object? Other; public ConditionalWeakTable<object, Res>? Table; }

static class Program
{
    static Owner s_keep = new();
    static Shared s_shared = new();

    static Res Make(Owner o)
    {
        var a = new Res("a") { Up = o }; var b = new Res("b") { Up = o };
        a.Peer = b; b.Peer = a;
        for (int i = 0; i < 3; i++) { var k = new Res("kid") { Up = o }; k.Peer = k; a.Kids.Add(k); }
        o.All.Add(a); o.All.Add(b);
        return a;
    }

    static void Main()
    {
        var seen = 0;
        var worker = new Thread(() => { for (int i = 0; i < 1000; i++) { if (s_keep.Label == "owner") Interlocked.Increment(ref seen); Thread.Yield(); } });
        worker.Start();
        for (int round = 0; round < 40; round++)
        {
            var o = new Owner();
            s_shared.Slot = Make(o);               // the group is held by a shared object's field
            s_keep.First = Make(o);                // and by a shared owner's
            s_shared.Slot = null;                  // the store lets go of one
            s_keep.First = null;                   // and of the other: the groups die here
            o.All.Clear();
            // a group through a ConditionalWeakTable's container
            var t = new ConditionalWeakTable<object, Res>();
            var key = new object(); var r = Make(o);
            t.Add(key, r); r.Peer = r;
            s_shared.Table = t; s_shared.Other = key;
            s_shared.Table = null; s_shared.Other = null;
        }
        worker.Join();
        GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect(); GC.WaitForPendingFinalizers();
        Console.WriteLine(Res.Bad + " " + (Res.Ran >= 400) + " " + (seen > 0));
    }
}
