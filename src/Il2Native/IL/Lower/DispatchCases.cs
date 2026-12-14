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
        var cases = new List<(List<int> ids, LowFunction fn, bool valueThis)>();
        var byFn = new Dictionary<LowFunction, int>();
        var fns = new LowFunction[candidates.Count];
        bool building = false;
        for (int c = 0; c < candidates.Count; c++) { fns[c] = fnOf(candidates[c].impl); building |= fns[c].Builder != null; }
        // (the cases a function can be the same as: those of its class (Same's own tests that need no comparison, and the body's
        // LowCompare.Hash, which bodies that are the same share), in the cases' order, so the first that is the same is the one the
        // scan over every case found. With a body still being built, Same finishes the bodies it compares: the scan over every case)
        Dictionary<(bool, string?, bool, LowSig, long), List<int>>? classes = building ? null : new();
        for (int c = 0; c < candidates.Count; c++)
        {
            var (type, impl) = candidates[c];
            var fn = fns[c];
            bool valueThis = impl.OwningType.IsValueType; // (box: the writer passes a box's value; cases must agree)
            if (!byFn.TryGetValue(fn, out int k))
            {
                k = -1;
                if (classes == null)
                {
                    for (int j = 0; j < cases.Count && k < 0; j++)
                        if (cases[j].valueThis == valueThis && Same(cases[j].fn, fn)) k = j;
                    if (k < 0) { k = cases.Count; cases.Add(([], fn, valueThis)); }
                }
                else if (fn.IsImport || fn.Body == null) { k = cases.Count; cases.Add(([], fn, valueThis)); }
                else
                {
                    var cls = (valueThis, fn.FrameName, fn.ProgramCode, fn.Sig, HashOf(fn.Body));
                    if (!classes.TryGetValue(cls, out var members)) classes[cls] = members = [];
                    foreach (int j in members) if (Same(cases[j].fn, fn)) { k = j; break; }
                    if (k < 0) { k = cases.Count; cases.Add(([], fn, valueThis)); members.Add(k); }
                }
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

    /// <summary>LowCompare.Hash of each body asked (the implementations' bodies do not change while the stubs are written).</summary>
    readonly Dictionary<Body, long> _hashes = new(ReferenceEqualityComparer.Instance);
    long HashOf(Body b)
    {
        if (!_hashes.TryGetValue(b, out long h)) _hashes[b] = h = LowCompare.Hash(b);
        return h;
    }

    /// <summary>Two functions any call may take for one another.</summary>
    internal static bool Same(LowFunction a, LowFunction b)
    {
        a.Builder?.Finish(); b.Builder?.Finish();
        if (a.IsImport || b.IsImport || a.Body == null || b.Body == null) return false;
        if (a.FrameName != b.FrameName || a.ProgramCode != b.ProgramCode || !a.Sig.Equals(b.Sig)) return false;
        return LowCompare.Same(a.Body, b.Body);
    }
}
