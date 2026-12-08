#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using Il2Native.Wasm;
using Internal.TypeSystem;

namespace Il2Native.IL.Lower;

/// <summary>The cases of a dispatch stub (docs/design/SHIFT-4.md 3.1, item 3): shift 6's dispatch writer asks for them
/// with the slot and its candidates (each constructed type that implements the slot, and its implementation), and
/// writes one type test and one call per case. box: the implementation is a value type's, so the writer passes the
/// box's value (this + ObjectHeader), as it does today.</summary>
interface IDispatchCases
{
    IReadOnlyList<(int[] typeIds, WasmFunction fn, bool box)> Cases(MethodDesc slot, IReadOnlyList<(TypeDesc type, MethodDesc impl)> candidates);
}

/// <summary>Shift 4's cases (piece D, phase 1): one case per class of identical implementations. Candidates whose
/// implementations are one function are one case, as the writer had them (grouped by implementation); and so are
/// candidates whose implementations have the same body, frame and signature (the exact instances of a generic type over
/// reference types, List&lt;A&gt;.GetEnumerator and List&lt;B&gt;.GetEnumerator when their code names no type of its own):
/// one test over all their type ids, a call of the first. Calling either is the same program; a trace names the same
/// frame. Bodies are compared as lowered (after the queue is drained, before the module's passes); a body still empty
/// (an import, a function not lowered yet) is only ever its own class. IL2NATIVE_NO_SHARE_INSTANCES=1: by implementation
/// only, as before piece D. Piece B adds the universal templates' adapter cases here.</summary>
sealed partial class DispatchCases(Func<TypeDesc, int> idOf, Func<MethodDesc, WasmFunction> fnOf, IlCompiler compiler) : IDispatchCases
{
    /// <summary>The compilation the cases are for (piece B's part reads its universal templates through it; a primary
    /// constructor's parameter is not in scope in another part of the class).</summary>
    internal IlCompiler Compiler { get; } = compiler;

    static readonly bool s_off = Environment.GetEnvironmentVariable("IL2NATIVE_NO_SHARE_INSTANCES") == "1";
    static readonly bool s_stats = Environment.GetEnvironmentVariable("IL2NATIVE_DISPATCH_CASES_STATS") == "1";

    public IReadOnlyList<(int[] typeIds, WasmFunction fn, bool box)> Cases(MethodDesc slot, IReadOnlyList<(TypeDesc type, MethodDesc impl)> candidates)
    {
        var cases = new List<(List<int> ids, WasmFunction fn, bool valueThis)>();
        var byFn = new Dictionary<WasmFunction, int>();
        foreach (var (type, impl) in candidates)
        {
            var fn = fnOf(impl);
            bool valueThis = impl.OwningType.IsValueType; // (box: the writer passes a box's value; cases must agree)
            if (!byFn.TryGetValue(fn, out int k))
            {
                k = -1;
                if (!s_off)
                    for (int j = 0; j < cases.Count && k < 0; j++)
                        if (cases[j].valueThis == valueThis && Same(cases[j].fn, fn)) k = j;
                if (k < 0) { k = cases.Count; cases.Add(([], fn, valueThis)); }
                byFn[fn] = k;
            }
            cases[k].ids.Add(idOf(type));
        }
        // (the universal templates' adapters, after the merged classes: piece B's UniversalAdapters.Cases, each keyed by
        // its template's id)
        var universal = new List<(TypeDesc template, WasmFunction fn)>();
        UniversalCases(slot, universal);
        foreach (var (template, fn) in universal) cases.Add(([idOf(template)], fn, false));
        // (IL2NATIVE_DISPATCH_CASES_STATS=1: per stub with candidates, how many and how many cases)
        if (s_stats && candidates.Count > 0) Console.Error.WriteLine($"dispatch cases: {candidates.Count}\t{byFn.Count}\t{cases.Count}\t{slot}");
        var result = new List<(int[], WasmFunction, bool)>(cases.Count);
        foreach (var c in cases) result.Add((c.ids.ToArray(), c.fn, c.valueThis));
        return result;
    }

    /// <summary>Piece B's hook (it implements it in its own part of this class, as
    /// `into.AddRange(Compiler.UniversalCases(slot));`): the adapter cases of a slot's universal templates. Without
    /// that part, none (C#: a partial method with no implementation is not called).</summary>
    partial void UniversalCases(MethodDesc slot, List<(TypeDesc template, WasmFunction fn)> into);

    /// <summary>Two functions any call may take for one another.</summary>
    internal static bool Same(WasmFunction a, WasmFunction b)
    {
        if (a.IsImport || b.IsImport || a.Body.Count == 0 || a.Body.Count != b.Body.Count) return false;
        if (a.FrameName != b.FrameName || a.ProgramCode != b.ProgramCode || !a.Type.Equals(b.Type) || a.Locals.Count != b.Locals.Count) return false;
        for (int i = 0; i < a.Locals.Count; i++) if (a.Locals[i] != b.Locals[i]) return false;
        return IlCompiler.SameBody(a.Body, b.Body);
    }
}
