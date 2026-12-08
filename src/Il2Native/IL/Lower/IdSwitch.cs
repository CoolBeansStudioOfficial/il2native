#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using Il2Native.Wasm;
using WOp = Il2Native.Wasm.Op;

namespace Il2Native.IL.Lower;

// A switch on a final type id (the generated type switches: the dispatch stubs, the arenas' dispatch).
//
// The chain these replace, one test per case in order (EmitIdTest, then if), costs a call one compare per case before
// its own: on the self-compile the arenas' chains are about 10,000 tests long and the hot dispatch stubs thousands, which
// was 35-45% of hello by the self-hosted compiler (impl-5-proof3, shift-5 102613). A br_table makes the dispatch one
// indexed branch, as rt.destroy's already is (DestroyDepth.cs, from the old front end's RuntimeFns2.IdSwitch).
//
// The meaning is the chain's by construction: the first case that lists an id owns it, as the chain's first match
// does; an id no case owns, and any id outside the table, falls through past the switch to what follows, as past the
// chain. A short chain stays a chain (a table must not cost small programs), and so does a sparse one (the table's
// size is its span) unless it is long (256 ranges or more: then the table, whatever its span, up to V8's limit).
// IL2NATIVE_NO_ID_SWITCH=1: always the chain; IL2NATIVE_ID_SWITCH_ALWAYS=1: the table wherever it fits.
public sealed partial class IlCompiler
{
    static readonly bool s_noIdSwitch = Environment.GetEnvironmentVariable("IL2NATIVE_NO_ID_SWITCH") == "1";
    /// <summary>IL2NATIVE_ID_SWITCH_ALWAYS=1: the table for every switch the size limit allows (a check that the small
    /// programs' switches mean the same as tables; not a default).</summary>
    static readonly bool s_idSwitchAlways = Environment.GetEnvironmentVariable("IL2NATIVE_ID_SWITCH_ALWAYS") == "1";

    /// <summary>A table is used from this many id ranges in all (fewer: the chain, at most this many compares).</summary>
    const int IdSwitchMinRanges = 6;
    /// <summary>... and while its span is at most this many entries per range (a sparse switch keeps the chain).</summary>
    const int IdSwitchSpanPerRange = 8;
    /// <summary>... or whatever its span when the chain has this many ranges (design-lead-5's 120752): linear work on every call,
    /// and its code (about 10 bytes a range) already in the size class of a table over the whole id space. The every-type
    /// stubs (object.GetHashCode, Equals, ToString) are these: their span is all the ids.</summary>
    const int IdSwitchLongRanges = 256;
    /// <summary>V8 refuses a br_table of more targets (kV8MaxWasmFunctionBrTableSize): a wider span keeps the chain, so
    /// the module always loads.</summary>
    const int IdSwitchMaxTargets = 65520;
    static readonly bool s_idSwitchTrace = Environment.GetEnvironmentVariable("IL2NATIVE_ID_SWITCH_TRACE") == "1";

    /// <summary>The same as <c>foreach case: if (tid is one of Ids) Body();</c>, then on to what follows. Each Body leaves
    /// (a return or a trap) and never falls through, as the chains' bodies already do.</summary>
    internal static void EmitIdSwitch(Emitter e, int tid, List<(IReadOnlyCollection<int> Ids, Action Body)> cases, string? what = null) => EmitIdSwitch(e, tid, cases, what, null);

    /// <summary>force: true, the table wherever it fits; false, the chain; null, by the rule (IdSwitchProbe's modes).</summary>
    static void EmitIdSwitch(Emitter e, int tid, List<(IReadOnlyCollection<int> Ids, Action Body)> cases, string? what, bool? force)
    {
        // the first case that lists an id owns it
        var owner = new Dictionary<int, int>();
        for (int k = 0; k < cases.Count; k++) foreach (var id in cases[k].Ids) owner.TryAdd(id, k);
        bool table = owner.Count > 0 && (force ?? !s_noIdSwitch) && IdSwitchWorth(owner.Keys, cases, out int ranges, out long span, force == true);
        if (s_idSwitchTrace)
        {
            IdSwitchRanges(cases, out ranges); span = owner.Count == 0 ? 0 : (long)MaxOf(owner.Keys) - MinOf(owner.Keys) + 1;
            Console.Error.WriteLine($"id switch: {(table ? "table" : "chain")} {what ?? "?"}: {cases.Count} cases, {ranges} ranges, span {span}");
        }
        if (!table)
        {
            foreach (var (ids, body) in cases) { EmitIdTest(e, tid, ids); e.If(); body(); e.End(); }
            return;
        }
        int lo = MinOf(owner.Keys), hi = MaxOf(owner.Keys);
        var dflt = e.Block();
        var labels = new Label[cases.Count];
        for (int k = cases.Count - 1; k >= 0; k--) labels[k] = e.Block();
        var targets = new Label[hi - lo + 1];
        Array.Fill(targets, dflt);
        foreach (var (id, k) in owner) targets[id - lo] = labels[k];
        // (unsigned: an id below lo wraps past the table, to the default)
        e.Get(tid); if (lo != 0) { e.I32(lo); e.Op(WOp.I32Sub); }
        e.BrTable(targets, dflt);
        // (a case that owns no id keeps its body, unreached, so what it calls is still asked for; after each body a trap,
        // dead when the body leaves as it must, so one that fell through would trap rather than run the next case's body)
        foreach (var (_, body) in cases) { e.End(); body(); e.Op(WOp.Unreachable); }
        e.End();
    }

    /// <summary>Whether a table pays: enough ranges of consecutive ids for the chain to be long, and a span not much
    /// larger than they are.</summary>
    static int MinOf(IEnumerable<int> xs) { int m = int.MaxValue; foreach (var x in xs) if (x < m) m = x; return m; }
    static int MaxOf(IEnumerable<int> xs) { int m = int.MinValue; foreach (var x in xs) if (x > m) m = x; return m; }

    static bool IdSwitchWorth(IEnumerable<int> owned, List<(IReadOnlyCollection<int> Ids, Action Body)> cases, out int ranges, out long span, bool always = false)
    {
        IdSwitchRanges(cases, out ranges);
        span = (long)MaxOf(owned) - MinOf(owned) + 1;
        if (span > IdSwitchMaxTargets) return false;
        return always || s_idSwitchAlways || ranges >= IdSwitchMinRanges && (span <= (long)IdSwitchSpanPerRange * ranges || ranges >= IdSwitchLongRanges);
    }

    /// <summary>The chain's tests: the ranges of consecutive ids EmitIdTest compares, over every case.</summary>
    static void IdSwitchRanges(List<(IReadOnlyCollection<int> Ids, Action Body)> cases, out int ranges)
    {
        ranges = 0;
        foreach (var (ids, _) in cases)
        {
            var s = ids.Distinct().OrderBy(x => x).ToList();
            for (int i = 0; i < s.Count; i++) if (i == 0 || s[i] != s[i - 1] + 1) ranges++;
        }
    }

    /// <summary>For the suite's check (IdSwitchChecks): a module of one exported function (id) -> case number, or -1
    /// past the switch, per named list of cases; whether each took the table.</summary>
    public static byte[] IdSwitchProbe(IReadOnlyList<(string Name, int[][] Cases, bool? Force)> switches, out bool[] tables)
    {
        var m = new WasmModule();
        tables = new bool[switches.Count];
        for (int s = 0; s < switches.Count; s++)
        {
            var (name, cs, force) = switches[s];
            var f = m.AddFunction(name, new FuncType([ValType.I32], [ValType.I32]));
            f.Exports.Add(name);
            var e = new Emitter(f);
            var list = new List<(IReadOnlyCollection<int> Ids, Action Body)>();
            for (int k = 0; k < cs.Length; k++) { int kk = k; list.Add((cs[k], () => { e.I32(kk); e.Op(WOp.Return); })); }
            EmitIdSwitch(e, 0, list, null, force);
            e.I32(-1);
            bool hasTable = false;
            foreach (var i in f.Body) if (i.Op == WOp.BrTable) { hasTable = true; break; }
            tables[s] = hasTable;
        }
        return m.Encode(optimize: false).Bytes;
    }
}
