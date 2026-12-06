// live: 0
// Parameter-store summaries through virtual calls (docs/design/SHIFT-5.md 2.3, 3.3): a virtual setter whose base implementation stores
// its parameter into the base class's field, overridden by one subclass that stores elsewhere and by one that calls the base. Each call
// applies the store of the target it dispatches to, with its own receiver and argument. The long-lived registry's entries only ever
// hold registry entries; the work items hold each other (cycles) and entries; every work item is freed phase by phase.
using System;
using System.Collections.Generic;

class Tracked
{
    public static int Live;
    public Tracked() { System.Threading.Interlocked.Increment(ref Live); }
    ~Tracked() { System.Threading.Interlocked.Decrement(ref Live); }
}

abstract class Item : Tracked
{
    public Item Link;
    public virtual void SetLink(Item x) { Link = x; }
    public virtual string Describe() => GetType().Name + (Link != null ? "->" + Link.GetType().Name : "");
}

sealed class Entry : Item { public string Key; public Entry(string k) { Key = k; } }

sealed class WorkItem : Item
{
    public Item Other;
    public List<WorkItem> Peers = new();
    public override void SetLink(Item x) { if (x is WorkItem w) { Other = w; w.Peers.Add(this); } else base.SetLink(x); }
    public override string Describe() => base.Describe() + (Other != null ? "~" + Other.GetType().Name : "");
}

sealed class Tagged : Item
{
    public int Sets;
    public override void SetLink(Item x) { Sets++; base.SetLink(x); }
}

sealed class Registry { public List<Entry> Entries = new(); }

static class P
{
    static void Collect() { for (int i = 0; i < 3; i++) { GC.Collect(); GC.WaitForPendingFinalizers(); } }

    static string Phase(Registry reg, int n)
    {
        var items = new List<Item>();
        for (int i = 0; i < 12; i++) items.Add(i % 3 == 0 ? new Tagged() : new WorkItem());
        for (int i = 0; i < items.Count; i++)
        {
            Item target = i % 2 == 0 ? items[(i + 1) % items.Count] : reg.Entries[(i + n) % reg.Entries.Count];
            items[i].SetLink(target);
        }
        var s = new System.Text.StringBuilder();
        foreach (var it in items) s.Append(it.Describe()).Append(' ');
        return s.ToString().TrimEnd();
    }

    static void Run()
    {
        var reg = new Registry();
        for (int i = 0; i < 5; i++) reg.Entries.Add(new Entry("e" + i));
        for (int i = 1; i < reg.Entries.Count; i++) reg.Entries[i].SetLink(reg.Entries[i - 1]);
        reg.Entries[0].SetLink(reg.Entries[reg.Entries.Count - 1]);
        int baseLive = Tracked.Live;
        for (int p = 0; p < 3; p++)
        {
            string d = Phase(reg, p);
            Collect();
            Console.WriteLine($"phase {p}: {d}");
            Console.WriteLine($"  work left {Tracked.Live - baseLive}");
        }
        foreach (var e in reg.Entries) Console.WriteLine(e.Key + " " + e.Describe() + " " + ((Entry)e.Link).Key);
        GC.KeepAlive(reg);
    }

    static void Main()
    {
        Run();
        Collect();
        Console.WriteLine("live " + Tracked.Live);
    }
}
