#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using Il2Native.IL.Ir;

namespace Il2Native.IL.Opt;

/// <summary>
/// Calls that never come back (section 5). A function that always throws (the helpers behind a null check, a bounds
/// check, a failed cast, a division by zero) is called from the middle of hot code, and an engine that compiles one
/// function at a time cannot know the call does not return: it keeps every value the code after the call uses alive
/// across it, in memory, which puts a store and a load into loops whose values would otherwise stay in registers. Here
/// a function no path of which returns is known as one, and its calls end their blocks with `unreachable`: the code
/// after them goes, and the back end writes the one byte that says so. A function whose calls of such functions were
/// cut may in turn return no more: again until nothing changes.
/// </summary>
public static class NoReturn
{
    public static void Run(LowModule m)
    {
        // (rounds over a set frozen for the round: each body cut by the calls of the functions found so far and looked at for
        // a return, alone, on every core; the new ones joined in list order; the next round only their callers, which are
        // the bodies a larger set can change. So the result does not depend on the order the bodies are looked at.)
        var fns = Graph.Scans(m);
        var index = new Dictionary<LowFunction, int>(fns.Count);
        for (int i = 0; i < fns.Count; i++) index[fns[i]] = i;
        bool Open(LowFunction f) => !f.IsImport && f.ForwardTo == null && f.Body != null && !f.Dead;
        // (each function's callers, from the scans: a superset once cuts took calls out)
        var callers = new List<int>?[fns.Count];
        for (int i = 0; i < fns.Count; i++)
            if (Open(fns[i]))
                foreach (var g in fns[i].CallScan!.Calls)
                    if (index.TryGetValue(g, out int k) && (callers[k] ??= []) is var l && (l.Count == 0 || l[^1] != i)) l.Add(i);
        var never = new HashSet<LowFunction>();
        var work = new List<int>();
        for (int i = 0; i < fns.Count; i++) if (Open(fns[i])) work.Add(i);
        var touched = new bool[fns.Count];
        while (work.Count > 0)
        {
            var none = new bool[work.Count];
            var cut = new bool[work.Count];
            var round = work;
            BodyKey.Each(round.Count, k =>
            {
                var body = fns[round[k]].Body!;
                if (never.Count > 0 && Cut(body, never)) { LowBuilder.Prune(body); cut[k] = true; }
                none[k] = !Returns(body);
            });
            var found = new List<int>();
            for (int k = 0; k < round.Count; k++)
            {
                if (cut[k]) touched[round[k]] = true;
                if (none[k] && never.Add(fns[round[k]])) found.Add(round[k]);
            }
            var next = new SortedSet<int>();
            foreach (int g in found)
                if (callers[g] is { } cs) foreach (int c in cs) if (!never.Contains(fns[c])) next.Add(c);
            work = [.. next];
        }
        // (the functions found last: their callers that were looked at before them)
        var last = new SortedSet<int>();
        foreach (var g in never) if (callers[index[g]] is { } cs) foreach (int c in cs) last.Add(c);
        var final = new List<int>(last);
        var did = new bool[final.Count];
        BodyKey.Each(final.Count, k =>
        {
            var body = fns[final[k]].Body!;
            if (Cut(body, never)) { LowBuilder.Prune(body); Graph.Simplify(body); did[k] = true; }
        });
        for (int k = 0; k < final.Count; k++) if (did[k]) touched[final[k]] = true;
        for (int i = 0; i < fns.Count; i++) if (touched[i]) Graph.Touch(fns[i]);
    }

    /// <summary>A block ends in a return (read off the body's census: LowCensus.HasRet).</summary>
    static bool Returns(FBody body) => LowCensus.Of(body).HasRet;

    /// <summary>Each call of a function that never returns ends its block with `unreachable`, when nothing after it in
    /// the block is used elsewhere. Returns whether anything changed.</summary>
    static bool Cut(FBody body, HashSet<LowFunction> never)
    {
        // (a body that calls none of them has nothing to cut: its census's calls are every call the walk below looks at)
        bool calls = false;
        foreach (var g in LowCensus.Of(body).Calls) if (never.Contains(g)) { calls = true; break; }
        if (!calls) return false;
        bool any = false;
        HashSet<FNode>? usedOutside = null;
        foreach (var b in body.Blocks)
        {
            for (int i = 0; i < b.Code.Count - 1; i++)
            {
                var n = b.Code[i];
                if (n.Op != Opc.Call || n.X is not LowFunction g || !never.Contains(g)) continue;
                if (i == b.Code.Count - 2 && b.Code[^1].Op == Opc.Unreachable) break;
                // (the nodes some other block uses: once, for the body; what a cut takes out only uses fewer)
                if (usedOutside == null)
                {
                    usedOutside = [];
                    foreach (var o in body.Blocks)
                    {
                        foreach (var x in o.Phis) foreach (var a in x.A) if (a.Block != o) usedOutside.Add(a);
                        foreach (var x in o.Code) foreach (var a in x.A) if (a.Block != o) usedOutside.Add(a);
                    }
                }
                bool used = false;
                for (int k = i + 1; k < b.Code.Count && !used; k++) used = usedOutside.Contains(b.Code[k]);
                if (used) break;
                var t = body.Low(Opc.Unreachable, VK.Void, id: body.NextId(), pos: n.Pos, scope: n.Scope);
                b.Code.RemoveRange(i + 1, b.Code.Count - i - 2);
                Graph.SetTerminator(b, t);
                any = true;
                break;
            }
        }
        return any;
    }
}
