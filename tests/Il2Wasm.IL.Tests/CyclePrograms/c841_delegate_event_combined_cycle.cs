// live: 0
// B8 (SHIFT-5.md 2.9, C4): an EventHandler that is combined and removed (+=, -=) on a Source that its handlers' targets hold: a
// cycle through the event's invocation list, which the list rule keeps (EventHandler is WithList's receiver). Each round's
// source and listeners are freed with their group. The invocation order, Remove's last-match rule and the list length are as .NET's.
using System;
using System.Collections.Generic;

class Tracked
{
    public static int Live;
    public Tracked() { Live++; }
    ~Tracked() { Live--; }
}

sealed class Source : Tracked
{
    public event EventHandler? Changed;
    public int Count => Changed?.GetInvocationList().Length ?? 0;
    public void Fire() => Changed?.Invoke(this, EventArgs.Empty);
}

sealed class Listener : Tracked
{
    public readonly int Id;
    public readonly Source Src;
    public int Hits;
    public static readonly List<int> Order = new();
    public Listener(int id, Source s) { Id = id; Src = s; s.Changed += OnChanged; }
    void OnChanged(object? sender, EventArgs e) { Hits++; if (Order.Count < 20) Order.Add(Id); }
    public void Leave() => Src.Changed -= OnChanged;
}

static class Program
{
    static int Round(int r)
    {
        var s = new Source();
        var ls = new List<Listener>();
        for (int i = 0; i < 5; i++) ls.Add(new Listener(r * 10 + i, s));
        s.Fire();
        ls[1].Leave();
        s.Fire();
        int before = s.Count;
        ls[0].Leave(); ls[0].Leave();
        s.Fire();
        int hits = 0;
        foreach (var l in ls) hits += l.Hits;
        return hits * 10 + before;
    }

    static void Main()
    {
        long total = 0;
        for (int r = 0; r < 16; r++)
        {
            total += Round(r);
            if (r % 4 == 3)
            {
                for (int i = 0; i < 3; i++) { GC.Collect(); GC.WaitForPendingFinalizers(); }
                Console.WriteLine(r + ": " + Tracked.Live + " live");
            }
        }
        Console.WriteLine(total);
        Console.WriteLine(string.Join(",", Listener.Order));
    }
}
