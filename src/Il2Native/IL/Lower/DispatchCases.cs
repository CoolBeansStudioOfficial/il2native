#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using Internal.TypeSystem;

using Il2Native.IL.Ir;

namespace Il2Native.IL.Lower;

/// <summary>The cases of a dispatch stub: the dispatch writer asks for them
/// with the slot and its candidates (each constructed type that implements the slot, and its implementation), and
/// writes one type test and one call per case. box: the implementation is a value type's, so the writer passes the
/// box's value (this + ObjectHeader), as it does today.</summary>
interface IDispatchCases
{
    IReadOnlyList<(int[] typeIds, LowFunction fn, bool box)> Cases(MethodDesc slot, IReadOnlyList<(TypeDesc type, MethodDesc impl)> candidates);
    /// <summary>Cases of every stub at once (DispatchCases.CasesAll).</summary>
    void CasesAll(List<(MethodDesc slot, List<(TypeDesc type, MethodDesc impl)> candidates)> stubs, IReadOnlyList<(int[] typeIds, LowFunction fn, bool box)>?[] into);
}

/// <summary>The cases: one case per class of identical implementations. Candidates whose
/// implementations are one function are one case, as the writer had them (grouped by implementation); and so are
/// candidates whose implementations have the same body, frame and signature (the exact instances of a generic type over
/// reference types, List&lt;A&gt;.GetEnumerator and List&lt;B&gt;.GetEnumerator when their code names no type of its own):
/// one test over all their type ids, a call of the first. Calling either is the same program; a trace names the same
/// frame. Bodies are compared as lowered (after the queue is drained, before the module's passes); a body still empty
/// (an import, a function not lowered yet) is only ever its own class. The universal part adds the universal templates' adapter cases here.</summary>
sealed partial class DispatchCases(Func<TypeDesc, int> idOf, Func<MethodDesc, LowFunction> fnOf, IlCompiler compiler) : IDispatchCases
{
    /// <summary>The compilation the cases are for (part reads its universal templates through it; a primary
    /// constructor's parameter is not in scope in another part of the class).</summary>
    internal IlCompiler Compiler { get; } = compiler;

    static readonly bool s_stats = Environment.GetEnvironmentVariable("IL2NATIVE_DISPATCH_CASES_STATS") == "1";

    public IReadOnlyList<(int[] typeIds, LowFunction fn, bool box)> Cases(MethodDesc slot, IReadOnlyList<(TypeDesc type, MethodDesc impl)> candidates)
    {
        var fns = new LowFunction[candidates.Count];
        for (int i = 0; i < fns.Length; i++) fns[i] = fnOf(candidates[i].impl);
        return Classes(slot, candidates, fns, finished: false);
    }

    /// <summary>Every stub's cases (stubs[k]'s into cases[k]), the same as Cases asked stub by stub: the functions asked in the stubs' order
    /// and each stub's candidates' order, as Cases asks them (fnOf notes each ask); the bodies Same compares closed in the order they are
    /// first met here, on this thread (closing makes a node), and pruned each alone on the pool, as Same's Finish would have; then each
    /// stub's classes on every core. A class reads the stub's own candidates and finished bodies only (Same compares, writes nothing).
    /// The bodies Same compares are those of a stub's functions of one receiver kind when the stub has two or more distinct ones of it
    /// (the first is compared when the second comes, every later one when it comes): the same bodies Cases would have finished, so a body
    /// left open for later code stays open.</summary>
    public void CasesAll(List<(MethodDesc slot, List<(TypeDesc type, MethodDesc impl)> candidates)> stubs, IReadOnlyList<(int[] typeIds, LowFunction fn, bool box)>?[] into)
    {
        var fns = new LowFunction[stubs.Count][];
        var close = new List<LowFunction>();
        var closing = new HashSet<LowFunction>();
        var kind = new List<LowFunction>[2];
        var seen = new HashSet<LowFunction>();
        for (int s = 0; s < stubs.Count; s++)
        {
            var c = stubs[s].candidates;
            var a = fns[s] = new LowFunction[c.Count];
            kind[0]?.Clear(); kind[1]?.Clear(); seen.Clear();
            for (int i = 0; i < c.Count; i++)
            {
                a[i] = fnOf(c[i].impl);
                if (seen.Add(a[i])) (kind[c[i].impl.OwningType.IsValueType ? 1 : 0] ??= []).Add(a[i]);
            }
            foreach (var l in kind)
                if (l is { Count: > 1 })
                    foreach (var f in l) if (closing.Add(f)) close.Add(f);
        }
        var made = new List<FBody>();
        foreach (var f in close) if (f.Builder is { } b && b.FinishCode()) made.Add(b.Body);
        Work.Each(made.Count, i => LowBuilder.Prune(made[i]));
        Work.Each(stubs.Count, s => into[s] = Classes(stubs[s].slot, stubs[s].candidates, fns[s], finished: true));
    }

    /// <summary>The cases of one stub from its candidates' functions. <paramref name="finished"/>: every body compared is already closed
    /// (CasesAll), and a comparison may run on any thread.</summary>
    List<(int[], LowFunction, bool)> Classes(MethodDesc slot, IReadOnlyList<(TypeDesc type, MethodDesc impl)> candidates, LowFunction[] fns, bool finished)
    {
        var cases = new List<(List<int> ids, LowFunction fn, bool valueThis)>();
        var byFn = new Dictionary<LowFunction, int>();
        for (int i = 0; i < candidates.Count; i++)
        {
            var (type, impl) = candidates[i];
            var fn = fns[i];
            bool valueThis = impl.OwningType.IsValueType; // (box: the writer passes a box's value; cases must agree)
            if (!byFn.TryGetValue(fn, out int k))
            {
                k = -1;
                for (int j = 0; j < cases.Count && k < 0; j++)
                    if (cases[j].valueThis == valueThis && (finished ? SameClosed(cases[j].fn, fn) : Same(cases[j].fn, fn))) k = j;
                if (k < 0) { k = cases.Count; cases.Add(([], fn, valueThis)); }
                byFn[fn] = k;
            }
            cases[k].ids.Add(idOf(type));
        }
        // (the universal templates' adapters, after the merged classes: UniversalAdapters.Cases, each keyed by
        // its template's id)
        var universal = new List<(TypeDesc template, LowFunction fn)>();
        UniversalCases(slot, universal);
        foreach (var (template, fn) in universal) cases.Add(([idOf(template)], fn, false));
        // (IL2NATIVE_DISPATCH_CASES_STATS=1: per stub with candidates, how many and how many cases)
        if (s_stats && candidates.Count > 0) Console.Error.WriteLine($"dispatch cases: {candidates.Count}\t{byFn.Count}\t{cases.Count}\t{slot}");
        var result = new List<(int[], LowFunction, bool)>(cases.Count);
        foreach (var c in cases) result.Add((c.ids.ToArray(), c.fn, c.valueThis));
        return result;
    }

    /// <summary>Hook (it implements it in its own part of this class, as
    /// `into.AddRange(Compiler.UniversalCases(slot));`): the adapter cases of a slot's universal templates. Without
    /// that part, none (C#: a partial method with no implementation is not called).</summary>
    partial void UniversalCases(MethodDesc slot, List<(TypeDesc template, LowFunction fn)> into);

    /// <summary>Two functions any call may take for one another.</summary>
    internal static bool Same(LowFunction a, LowFunction b)
    {
        a.Builder?.Finish(); b.Builder?.Finish();
        return SameClosed(a, b);
    }

    /// <summary>Same of two functions whose bodies are closed (no builder open: CasesAll closed them).</summary>
    static bool SameClosed(LowFunction a, LowFunction b)
    {
        if (a.Builder != null || b.Builder != null) throw new InvalidOperationException($"dispatch cases: {(a.Builder != null ? a : b).Name} compared with its body still open");
        if (a.IsImport || b.IsImport || a.Body == null || b.Body == null) return false;
        if (a.FrameName != b.FrameName || a.ProgramCode != b.ProgramCode || !a.Sig.Equals(b.Sig)) return false;
        return LowCompare.Same(a.Body, b.Body);
    }
}
