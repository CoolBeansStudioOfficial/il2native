// A finalizer (run at a deferred destruction's end, after the lock) lets go of many groups that each have finalizers:
// their destructions queue up behind the one running, 9 to 200 of them at once, so the queue of deferred destructions
// grows while it is being run. Each group's finalizer runs once, with its members whole.
// escape: shared Shared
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
sealed class Boss
{
    public static int Ran;
    public Boss? Self; public Res?[]? Kids; public List<Res>? More;
    ~Boss() { Interlocked.Increment(ref Ran); Kids = null; More = null; Self = null; }
}
sealed class Shared { public Boss? Slot; public int Tick; }

static class Program
{
    static Shared s_shared = new();
    static Res Pair(int i) { var a = new Res("a" + i); var b = new Res("b" + i); a.Peer = b; b.Peer = a; return a; }

    static void Main()
    {
        var sh = s_shared;
        var worker = new Thread(() => { for (int i = 0; i < 100; i++) { Interlocked.Increment(ref sh.Tick); Thread.Yield(); } });
        worker.Start();
        int groups = 0, bosses = 0;
        foreach (int count in new[] { 3, 8, 9, 10, 17, 40, 200 })
        {
            for (int round = 0; round < 3; round++)
            {
                var boss = new Boss();
                boss.Self = boss;                    // a cycle of its own, with a finalizer
                boss.Kids = new Res?[count];
                for (int i = 0; i < count; i++) boss.Kids[i] = Pair(i);
                boss.More = new List<Res>();
                for (int i = 0; i < count; i++) boss.More.Add(Pair(i));
                sh.Slot = boss; boss = null;
                sh.Slot = null;                      // dies here; its finalizer drops the groups
                groups += 2 * count; bosses++;
            }
        }
        worker.Join();
        for (int i = 0; i < 4; i++) { GC.Collect(); GC.WaitForPendingFinalizers(); }
        Console.WriteLine(Res.Bad + " " + (Res.Ran == 2 * groups) + " " + (Boss.Ran == bosses) + " " + (sh.Tick > 0));
    }
}
