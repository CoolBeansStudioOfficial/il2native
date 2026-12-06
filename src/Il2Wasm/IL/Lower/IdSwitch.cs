#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using Il2Wasm.Wasm;
using WOp = Il2Wasm.Wasm.Op;

namespace Il2Wasm.IL.Lower;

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
// size is its span). IL2WASM_NO_ID_SWITCH=1: always the chain.
public sealed partial class IlCompiler
{
    static readonly bool s_noIdSwitch = Environment.GetEnvironmentVariable("IL2WASM_NO_ID_SWITCH") == "1";

    /// <summary>A table is used from this many id ranges in all (fewer: the chain, at most this many compares).</summary>
    const int IdSwitchMinRanges = 6;
    /// <summary>... and while its span is at most this many entries per range (a sparse switch keeps the chain).</summary>
    const int IdSwitchSpanPerRange = 8;

    /// <summary>The same as <c>foreach case: if (tid is one of Ids) Body();</c>, then on to what follows. Each Body leaves
    /// (a return or a trap) and never falls through, as the chains' bodies already do.</summary>
    internal static void EmitIdSwitch(Emitter e, int tid, List<(IReadOnlyCollection<int> Ids, Action Body)> cases)
    {
        // the first case that lists an id owns it
        var owner = new Dictionary<int, int>();
        for (int k = 0; k < cases.Count; k++) foreach (var id in cases[k].Ids) owner.TryAdd(id, k);
        if (s_noIdSwitch || owner.Count == 0 || !IdSwitchWorth(owner.Keys, cases))
        {
            foreach (var (ids, body) in cases) { EmitIdTest(e, tid, ids); e.If(); body(); e.End(); }
            return;
        }
        int lo = owner.Keys.Min(), hi = owner.Keys.Max();
        var dflt = e.Block();
        var labels = new Label[cases.Count];
        for (int k = cases.Count - 1; k >= 0; k--) labels[k] = e.Block();
        var targets = new Label[hi - lo + 1];
        Array.Fill(targets, dflt);
        foreach (var (id, k) in owner) targets[id - lo] = labels[k];
        // (unsigned: an id below lo wraps past the table, to the default)
        e.Get(tid); if (lo != 0) { e.I32(lo); e.Op(WOp.I32Sub); }
        e.BrTable(targets, dflt);
        // (a case that owns no id keeps its body, unreached, so what it calls is still asked for)
        foreach (var (_, body) in cases) { e.End(); body(); }
        e.End();
    }

    /// <summary>Whether a table pays: enough ranges of consecutive ids for the chain to be long, and a span not much
    /// larger than they are.</summary>
    static bool IdSwitchWorth(IEnumerable<int> owned, List<(IReadOnlyCollection<int> Ids, Action Body)> cases)
    {
        int ranges = 0;
        foreach (var (ids, _) in cases)
        {
            var s = ids.Distinct().OrderBy(x => x).ToList();
            for (int i = 0; i < s.Count; i++) if (i == 0 || s[i] != s[i - 1] + 1) ranges++;
        }
        if (ranges < IdSwitchMinRanges) return false;
        long span = (long)owned.Max() - owned.Min() + 1;
        return span <= (long)IdSwitchSpanPerRange * ranges;
    }
}
