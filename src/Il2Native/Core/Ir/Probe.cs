#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Text;

namespace Il2Native.IL.Ir;

/// <summary>TEMPORARY (ME-R4.1 part A, never committed): exclusive thread time, bytes allocated on the thread and whole-body walks
/// (enumerations of a body's block list, either form) per named scope, summed over the threads. On with IL2NATIVE_IL_PHASES.</summary>
public static class Probe
{
    public static readonly bool On = Environment.GetEnvironmentVariable("IL2NATIVE_IL_PHASES") is { Length: > 0 } s && s != "0";

    sealed class Acc { public long Ticks, Bytes, Walks, Count; }
    sealed class PerThread
    {
        public long Walks;
        public long ChildTicks, ChildBytes, ChildWalks;
        public readonly Dictionary<string, Acc> Accs = new(StringComparer.Ordinal);
    }

    [ThreadStatic] static PerThread? t_pt;
    static readonly List<PerThread> s_all = new();

    static PerThread Pt()
    {
        if (t_pt is { } p) return p;
        p = t_pt = new PerThread();
        lock (s_all) s_all.Add(p);
        return p;
    }

    /// <summary>One walk of a body's block list.</summary>
    public static void Walk() { if (On) Pt().Walks++; }

    /// <summary>Walks on all threads so far.</summary>
    public static long Walks() { if (!On) return 0; lock (s_all) return s_all.Sum(p => p.Walks); }

    public static Scope Of(string name) => On ? new Scope(name) : default;
    public static T Sc<T>(string name, Func<T> f) { using var _ = Of(name); return f(); }

    public struct Scope : IDisposable
    {
        readonly string? _name;
        readonly long _t0, _b0, _w0, _ct, _cb, _cw;
        internal Scope(string name)
        {
            var p = Pt();
            _name = name;
            _ct = p.ChildTicks; _cb = p.ChildBytes; _cw = p.ChildWalks;
            p.ChildTicks = 0; p.ChildBytes = 0; p.ChildWalks = 0;
            _w0 = p.Walks;
            _b0 = GC.GetAllocatedBytesForCurrentThread();
            _t0 = Stopwatch.GetTimestamp();
        }
        public void Dispose()
        {
            if (_name == null) return;
            long dt = Stopwatch.GetTimestamp() - _t0;
            long db = GC.GetAllocatedBytesForCurrentThread() - _b0;
            var p = Pt();
            long dw = p.Walks - _w0;
            if (!p.Accs.TryGetValue(_name, out var a)) p.Accs[_name] = a = new Acc();
            a.Ticks += dt - p.ChildTicks; a.Bytes += db - p.ChildBytes; a.Walks += dw - p.ChildWalks; a.Count++;
            p.ChildTicks = _ct + dt; p.ChildBytes = _cb + db; p.ChildWalks = _cw + dw;
        }
    }

    /// <summary>The scopes' sums on stderr ("probe\tname\tms=\tmb=\twalks=\tcount="), and the sums reset.</summary>
    public static void Report(string where)
    {
        if (!On) return;
        var sum = new SortedDictionary<string, Acc>(StringComparer.Ordinal);
        lock (s_all)
            foreach (var p in s_all)
            {
                foreach (var (k, a) in p.Accs)
                {
                    if (!sum.TryGetValue(k, out var x)) sum[k] = x = new Acc();
                    x.Ticks += a.Ticks; x.Bytes += a.Bytes; x.Walks += a.Walks; x.Count += a.Count;
                }
                p.Accs.Clear();
            }
        var sb = new StringBuilder();
        foreach (var (k, a) in sum)
            sb.Append($"probe\t{where}\t{k}\tms={a.Ticks * 1000.0 / Stopwatch.Frequency:F1}\tmb={a.Bytes / 1048576.0:F1}\twalks={a.Walks}\tcount={a.Count}\n");
        Console.Error.Write(sb.ToString());
    }
}

/// <summary>TEMPORARY (part A): a body's block list whose enumerations count as walks.</summary>
public sealed class BlockList : List<Block>, IEnumerable<Block>
{
    public new Enumerator GetEnumerator() { Probe.Walk(); return base.GetEnumerator(); }
    IEnumerator<Block> IEnumerable<Block>.GetEnumerator() { Probe.Walk(); return base.GetEnumerator(); }
    System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() { Probe.Walk(); return base.GetEnumerator(); }
}
