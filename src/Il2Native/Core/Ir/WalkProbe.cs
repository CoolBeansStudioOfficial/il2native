#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;

namespace Il2Native.IL.Ir;

/// <summary>PROBE (never lands): walks of a body's block list, nodes in the body at each walk, calls and exclusive thread time per
/// named scope. IL2NATIVE_WALK_PROBE=1; the table on stderr at exit.</summary>
public static class WalkProbe
{
    public static readonly bool On = Environment.GetEnvironmentVariable("IL2NATIVE_WALK_PROBE") == "1";
    static readonly Dictionary<string, int> s_ids = new();
    static readonly List<string> s_names = new();
    static readonly List<Data> s_all = new();

    sealed class Data
    {
        public long[] Walks = new long[512], Nodes = new long[512], Calls = new long[512], Ticks = new long[512];
        public int[] Stack = new int[256];
        public int Depth;
        public long Mark;
    }

    [ThreadStatic] static Data? t_d;

    static Data D()
    {
        if (t_d != null) return t_d;
        var d = new Data();
        lock (s_all) s_all.Add(d);
        d.Mark = Stopwatch.GetTimestamp();
        return t_d = d;
    }

    static WalkProbe()
    {
        if (!On) return;
        Id("(none)");
        AppDomain.CurrentDomain.ProcessExit += (_, _) => Report();
    }

    public static int Id(string name)
    {
        lock (s_ids)
        {
            if (s_ids.TryGetValue(name, out int i)) return i;
            i = s_names.Count; s_names.Add(name); s_ids[name] = i; return i;
        }
    }

    public readonly struct Scope : IDisposable
    {
        readonly bool _on;
        internal Scope(bool on) => _on = on;
        public void Dispose()
        {
            if (!_on) return;
            var d = t_d!;
            long now = Stopwatch.GetTimestamp();
            d.Ticks[d.Stack[d.Depth]] += now - d.Mark;
            d.Mark = now;
            d.Depth--;
        }
    }

    public static Scope Enter(string name)
    {
        if (!On) return default;
        int id = Id(name);
        var d = D();
        long now = Stopwatch.GetTimestamp();
        d.Ticks[d.Stack[d.Depth]] += now - d.Mark;
        d.Mark = now;
        d.Stack[++d.Depth] = id;
        d.Calls[id]++;
        return new Scope(true);
    }

    public static void Walk(int nodes)
    {
        if (!On) return;
        var d = D();
        int id = d.Stack[d.Depth];
        d.Walks[id]++;
        d.Nodes[id] += nodes;
    }

    static void Report()
    {
        int n = s_names.Count;
        var w = new long[n]; var nd = new long[n]; var c = new long[n]; var t = new long[n];
        lock (s_all)
            foreach (var d in s_all)
                for (int i = 0; i < n; i++) { w[i] += d.Walks[i]; nd[i] += d.Nodes[i]; c[i] += d.Calls[i]; t[i] += d.Ticks[i]; }
        Console.Error.WriteLine("WALKPROBE scope\tcalls\twalks\tnodes\tms");
        foreach (int i in Enumerable.Range(0, n).OrderBy(i => s_names[i], StringComparer.Ordinal))
            Console.Error.WriteLine($"WALKPROBE {s_names[i]}\t{c[i]}\t{w[i]}\t{nd[i]}\t{t[i] * 1000 / Stopwatch.Frequency}");
    }
}
