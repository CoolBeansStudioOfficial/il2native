#nullable enable
using System;
using System.Collections.Generic;
using Il2Native.IL.Ir;
using Il2Native.IL.Memory;
using Il2Native.IL.Reach.Dataflow;
using Internal.TypeSystem;

namespace Il2Native.IL.Lower;

// The variants a lowering job can ask for (ME-S.3), computed before the jobs from frozen facts, so that the fixed job list (PreCreate) holds
// those and not every variant the solve makes (Signatures.VariantsOf of every covered method: two variants in three were dead in f449).
//
// A variant is asked for only at a direct call or a constructor whose plan chose it (FunctionLowering.Plan.cs, Callees). The sites a job's
// plan sees are its specialised body's (the body the job lowers), the direct calls GuardedDevirt makes of its dispatch sites (their targets
// are Solver.GuardTargets', the function the guard itself asks) and the sites of the callees the inliner splices in, which are their own
// specialised bodies' sites (a prototype is made from the callee's held body, its own callees' prototypes spliced in, MakeProtos). Every
// live method is a job, so the union over the live methods' specialised bodies covers all of them. At each site the plan's choice depends
// on what only the plan knows (which operands are owned at their last use, whether Pays holds, whether the result is used borrowed), so the
// walk takes every answer for that site (Signatures.PossibleVariants, beside ChooseVariant). A variant's job lowers the same body, so a
// variant adds no site.
//
// What a job asks for that is not on the list is the closed world's error (ClosedMiss), so an under-approximation fails the compile.
// The sites are read on the pool (one body per item, into its own slot), joined serially in the live list's order.
//
// The rest of the jobs whose function nothing references after lowering (IL2NATIVE_TIMES: ReportJobReach) are methods the plan inlined at
// every site, slot implementations no dispatch reaches once devirtualised, reflected members whose invoke thunk is not made, and variants
// a site could choose but its plan did not: each needs a decision the plan makes in the job (the inliner's growth cap over the caller's
// planned body, the liveness of the site's operands), which is not known before the jobs.
public sealed partial class IlCompiler
{
    /// <summary>The variants lowering can ask for (null: no list, every variant the solve makes).</summary>
    HashSet<(MethodDesc, Variant)>? _reachVariants;
    double _reachMs;

    void ComputeJobReach(List<MethodDesc> live)
    {
        if (_solver == null || Solution is not { SignaturesComputed: true } sol || !Pipeline.Planned) return;
        long t0 = System.Diagnostics.Stopwatch.GetTimestamp();
        var solver = _solver;
        var sites = new List<(MethodDesc, Variant)>?[live.Count];
        // (the guard's targets read the solution's memos as a job does: in a job layer of the item's own, the key table frozen and a set
        // pool per worker, so nothing shared is written)
        var view = Il2Native.IL.Reach.RoundFacts.Current;
        sol.Jobs(true);
        try
        {
            Work.Each(live.Count, i =>
            {
                var m = live[i];
                if (solver.Peek(m)?.Flat is not { } body) return;
                var had = Il2Native.IL.Reach.RoundFacts.Current;
                Il2Native.IL.Reach.RoundFacts.Current = view;
                JobLayer.Enter();
                try { sites[i] = SiteVariants(sol, m, body); }
                finally { JobLayer.Exit(); Il2Native.IL.Reach.RoundFacts.Current = had; }
            }, per: 8);
        }
        finally { sol.Jobs(false); }
        var all = new HashSet<(MethodDesc, Variant)>();
        foreach (var l in sites) if (l != null) foreach (var x in l) all.Add(x);
        _reachVariants = all;
        _reachMs = (System.Diagnostics.Stopwatch.GetTimestamp() - t0) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
    }

    /// <summary>The variants a plan may choose at the sites of <paramref name="m"/>'s specialised body: its direct calls and constructors,
    /// and the direct calls GuardedDevirt makes of a dispatch site (each target the guard may test).</summary>
    static List<(MethodDesc, Variant)>? SiteVariants(ProgramSolution sol, MethodDesc m, FBody body)
    {
        List<(MethodDesc, Variant)>? vs = null;
        foreach (var b in body.Blocks)
            foreach (var n in b.Code)
            {
                if (n.Op is not (Opc.Call or Opc.NewObj) || n.X is not MethodDesc c) continue;
                if (n.Op == Opc.NewObj || (CallKind)n.Sub == CallKind.Direct)
                    Signatures.PossibleVariants(sol, n, c, v => (vs ??= []).Add((c, v)));
                else if (n.ArgCount > 0 && sol.GuardTargets(m, n, GuardedDevirt.MaxTargets) is { Count: > 0 } targets)
                    foreach (var (_, impl) in targets)
                        Signatures.PossibleVariants(sol, n, impl, v => (vs ??= []).Add((impl, v)));
            }
        return vs;
    }

    /// <summary>IL2NATIVE_TIMES: the jobs whose function nothing reaches after lowering (LowModule.MarkDead), by kind: a method no function
    /// references at all (the plan inlined or devirtualised every site) or only dead ones, by the reason the scan marked it; a variant by
    /// its kind. Up to 12 examples each.</summary>
    void ReportJobReach((LowFunction F, bool Variant, long Ticks, long Bytes)[] jt)
    {
        if (_reachVariants == null || _flow == null) return;
        var referenced = new HashSet<LowFunction>();
        foreach (var f in Module.Functions)
            if (f.Body is { } body)
                foreach (var b in body.Blocks)
                {
                    foreach (var n in b.Phis) if (n.X is LowFunction g) referenced.Add(g);
                    foreach (var n in b.Code) if (n.X is LowFunction g) referenced.Add(g);
                }
        var why = new Dictionary<MethodDesc, string>();
        foreach (var (from, to, reason) in _flow.LiveEdges)
            if (to is MethodNode { Method: var tm } && !why.ContainsKey(tm))
            {
                int on = reason.IndexOf(" on ", StringComparison.Ordinal);
                why[tm] = on > 0 ? reason[..on] : reason.StartsWith("open method definition", StringComparison.Ordinal) ? "open method definition" : reason;
            }
        var methodOf = new Dictionary<LowFunction, MethodDesc>();
        foreach (var (m, f) in _jobs) methodOf[f] = m;
        var cats = new Dictionary<string, (int N, double Ms, long Bytes, List<string> Ex)>(StringComparer.Ordinal);
        foreach (var (f, isVar, ticks, bytes) in jt)
        {
            if (!f.Dead || !methodOf.TryGetValue(f, out var m)) continue;
            string refd = referenced.Contains(f) ? "referenced by dead functions only" : "referenced by no function";
            string cat = isVar
                ? $"variant {(_variantOf.TryGetValue(f, out var v) && v.Kind == VariantKind.BorrowReturn ? "borrowed return" : "owned")}, {refd}"
                : $"method ({(why.TryGetValue(m, out var w) ? w : "?")}), {refd}";
            if (!cats.TryGetValue(cat, out var c)) c = (0, 0, 0, []);
            if (c.Ex.Count < 12) c.Ex.Add(f.Name);
            cats[cat] = (c.N + 1, c.Ms + ticks * 1000.0 / System.Diagnostics.Stopwatch.Frequency, c.Bytes + bytes, c.Ex);
        }
        Console.Error.WriteLine($"      job reach: {_reachVariants.Count} variants a site may choose, {_reachMs:F0} ms; dead jobs by kind:");
        var keys = new List<string>(cats.Keys);
        keys.Sort((a, b) => cats[b].N.CompareTo(cats[a].N));
        foreach (var k in keys)
        {
            Console.Error.WriteLine($"        {cats[k].N} ({cats[k].Ms:F0} ms, {cats[k].Bytes >> 20} MB) {k}");
            foreach (var e in cats[k].Ex) Console.Error.WriteLine($"          {e}");
        }
    }
}
