// The shape of Roslyn's NullableWalker results: a struct (VisitResult) holding an Optional<T> of a struct with references and a
// BitVector-like pair (LocalState), made default, copied, passed by value and by `in`/`out`, returned, assigned conditionally,
// stored into arrays and lists, and dropped in loops and after calls that throw: every reference in them counted and released once.
using System;
using System.Collections.Generic;

struct Bits
{
    public ulong Low;
    public ulong[]? High;
    public Bits Clone() { var r = this; if (High != null) r.High = (ulong[])High.Clone(); return r; }
}

struct LocalState
{
    public Bits Assigned;
    public Bits Slots;
    public string? Name;
    public int Version;
    public bool Reachable;
    public LocalState(string name, int version) { Assigned = new Bits { Low = 1, High = new ulong[] { 2, 3 } }; Slots = default; Name = name; Version = version; Reachable = true; }
}

readonly struct Optional<T>
{
    public readonly bool HasValue;
    public readonly T Value;
    public Optional(T value) { HasValue = true; Value = value; }
    public static implicit operator Optional<T>(T v) => new(v);
}

struct VisitResult
{
    public object? Rvalue;
    public Optional<LocalState> State;
    public int Index;
    public VisitResult(object? r, Optional<LocalState> s, int i) { Rvalue = r; State = s; Index = i; }
}

static class Program
{
    static int Live;
    sealed class Tracked { public Tracked() { Live++; } ~Tracked() { Live--; } }

    static VisitResult Make(int i) => i % 3 == 0 ? default : new VisitResult(i % 3 == 1 ? "r" + i : null, new Optional<LocalState>(new LocalState("s" + i, i)), i);

    static void Out(int i, out VisitResult r) { r = Make(i); if (i == 4) r = default; }

    static int Use(in VisitResult r) => r.Index + (r.State.HasValue ? r.State.Value.Version : -1) + (r.Rvalue?.ToString()?.Length ?? 0);

    static VisitResult Pass(VisitResult r, bool modify)
    {
        if (modify) r.Index += 100;
        return r;
    }

    static int Throwing(VisitResult r, int i)
    {
        var copy = r;
        if (i % 2 == 0) throw new InvalidOperationException("x" + copy.Index);
        return copy.Index;
    }

    static void Main()
    {
        int total = 0;
        var list = new List<VisitResult>();
        var array = new VisitResult[4];
        for (int i = 0; i < 12; i++)
        {
            var r = Make(i);
            total += Use(in r);
            Out(i, out var o);
            total += Use(in o);
            var p = Pass(r, i % 2 == 0);
            total += p.Index;
            list.Add(p);
            array[i % 4] = o;
            try { total += Throwing(r, i); } catch (InvalidOperationException e) { total += e.Message.Length; }
            VisitResult cond = i > 6 ? p : default;
            total += cond.State.HasValue ? cond.State.Value.Name!.Length : 0;
        }
        Console.WriteLine(total);
        foreach (var r in list) Console.Write((r.State.HasValue ? r.State.Value.Name : "-") + ":" + r.Index + " ");
        Console.WriteLine();
        foreach (var r in array) Console.Write((r.Rvalue ?? "null") + ":" + (r.State.HasValue ? r.State.Value.Assigned.High![1] : 0UL) + " ");
        Console.WriteLine();
        var states = new Dictionary<int, Optional<LocalState>>();
        for (int i = 0; i < 5; i++) states[i] = i % 2 == 0 ? new Optional<LocalState>(new LocalState("d" + i, i)) : default;
        foreach (var kv in states) Console.Write(kv.Key + "=" + (kv.Value.HasValue ? kv.Value.Value.Name : "none") + " ");
        Console.WriteLine();
        for (int i = 0; i < 3; i++) { var t = new Tracked(); GC.KeepAlive(t); }
        GC.Collect();
        GC.WaitForPendingFinalizers();
        Console.WriteLine(Live);
    }
}
