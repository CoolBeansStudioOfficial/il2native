#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Text;
using Il2Wasm.IL.Memory;
using Internal.TypeSystem;

namespace Il2Wasm.IL.Lower;

// Shift 1, query Q2 (docs/design/SHIFT-1.md 3.2): what lowering one method in a round that is not encoded asks of the
// compiler, as an ordered log of distinct requests. PROTOTYPE, check mode only (IL2WASM_Q2=check): every method is still
// lowered; when its import is the one a round before used (the same MethodSummary, ImportCache's hit), the log is
// compared with that round's, and the counts and the lowering time of such methods are reported at the end. A log that
// is always the same where the import is the same is the premise of replaying it instead of lowering.

public sealed partial class IlCompiler
{
    internal Q2Check? Q2 = Q2Check.Create();
}

internal sealed class Q2Check
{
    public static Q2Check? Create() => Environment.GetEnvironmentVariable("IL2WASM_Q2") is "check" ? new Q2Check() : null;

    sealed class Log
    {
        public readonly List<string> Items = [];
        public readonly HashSet<string> Seen = new(StringComparer.Ordinal);
    }

    readonly Dictionary<MethodSummary, (int Round, string Text)> _byImport = new(ReferenceEqualityComparer.Instance);
    Log? _open;
    MethodDesc? _method;
    MethodSummary? _key;
    int _round;
    readonly Stopwatch _clock = new();
    public int Lowered, Keyed, Same, Differ;
    public long MsAll, MsKeyed, MsSame;
    readonly Dictionary<char, int> _differKinds = new();
    readonly List<string> _examples = [];

    public sealed class Scope(Q2Check q) { public void End() => q.End(); }

    public Scope Begin(IlCompiler c, MethodDesc m, MethodSummary? key)
    {
        _open = new Log(); _method = m; _key = key; _round = c.RoundNumber;
        _clock.Restart();
        return new Scope(this);
    }

    public void Note(char kind, object what)
    {
        if (_open == null) return;
        var s = kind + " " + what;
        if (_open.Seen.Add(s)) _open.Items.Add(s);
    }

    void End()
    {
        long ms = _clock.ElapsedTicks;
        var log = _open!; _open = null;
        Lowered++; MsAll += ms;
        if (_key == null) return;
        var text = string.Join("\n", log.Items);
        if (_byImport.TryGetValue(_key, out var before) && before.Round != _round)
        {
            Keyed++; MsKeyed += ms;
            if (before.Text == text) { Same++; MsSame += ms; }
            else
            {
                Differ++;
                var a = before.Text.Split('\n').ToHashSet(); var b = log.Items.ToHashSet();
                foreach (var x in a.Except(b).Concat(b.Except(a))) { char k = x.Length > 0 ? x[0] : '?'; _differKinds[k] = _differKinds.GetValueOrDefault(k) + 1; }
                if (a.SetEquals(b)) _differKinds['o'] = _differKinds.GetValueOrDefault('o') + 1;
                if (_examples.Count < 12) _examples.Add($"{_method}: -[{string.Join("; ", a.Except(b).Take(3))}] +[{string.Join("; ", b.Except(a).Take(3))}]");
            }
        }
        _byImport[_key] = (_round, text);
    }

    public void Report()
    {
        double f = 1000.0 / Stopwatch.Frequency;
        Console.Error.WriteLine($"q2: non-final lowering: {Lowered} methods, {MsAll * f:F0} ms; import reused from an earlier round: {Keyed} ({MsKeyed * f:F0} ms), same log {Same} ({MsSame * f:F0} ms), different {Differ}; kinds differing: {string.Join(" ", _differKinds.OrderBy(k => k.Key).Select(k => k.Key + "=" + k.Value))}");
        foreach (var e in _examples) Console.Error.WriteLine("q2:   " + e);
    }
}
