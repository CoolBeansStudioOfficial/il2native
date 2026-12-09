using System;
using System.Collections.Generic;
using Il2Native.IL.Reach;
using Il2Native.IL.Reach.Dataflow;
using Internal.TypeSystem;
using Internal.TypeSystem.Ecma;

namespace Il2Native.IL.Lower;

// The generator scan (2.4, lowering once): ILC's scanner runs the same dependency code as its compiler. Here lowering's own round steps
// (the Request* generators, ResolveDispatch's steps) run once after the solve on a scratch compiler that holds the solved program as
// lowered without bodies: every live method is a function, every live slot a stub, every live construction constructed, the summaries'
// facts merged, the flags the summaries' intrinsics set. What the generators ask for that the fixed point has not marked are its misses:
// roots of the same resume as the plan's keys, before anything is lowered. The bodies the generators make are not lowered (the engine
// reaches them from their roots). IL2NATIVE_NO_GENERATOR_SCAN=1: not.
public sealed partial class IlCompiler
{
    static readonly bool s_noGeneratorScan = Environment.GetEnvironmentVariable("IL2NATIVE_NO_GENERATOR_SCAN") == "1";
    /// <summary>A generator scan's compiler: the queue is dropped, nothing is lowered.</summary>
    bool _dry;

    /// <summary>The nodes lowering's round steps would ask for over the solved program that the fixed point has not marked.</summary>
    internal List<DepNode> GeneratorScan(Result r, MethodDesc? entry)
    {
        var found = new List<DepNode>();
        if (s_noGeneratorScan || _solver == null) return found;
        var d = new IlCompiler(_ctx) { BackEnd = BackEnd, StackSize = StackSize, MaxPages = MaxPages, LiveCounter = LiveCounter, CountObjects = CountObjects, Lenient = Lenient, Checked = Checked, _round = _round, FinalRound = false };
        CarryOver(d);
        d._dry = true;
        d._flow = r;
        d.Facts.Cache = Facts.Cache;
        d.Facts.Pure.ShareWith(Facts.Pure);
        d.Facts.NoIdioms = Facts.NoIdioms;
        d.Facts.Previous = Facts.Previous;
        d._solver = _solver;
        d.Solution = Solution;
        d._seedMethods = _seedMethods;
        d._seedTypes = _seedTypes;
        d._externalSeeds = _externalSeeds;
        d._resumeLeft = true;
        d._programModule = entry?.OwningType is MetadataType emt ? emt.Module as EcmaModule : ProgramModule;
        var trace = Environment.GetEnvironmentVariable("IL2NATIVE_SCAN_TRACE") == "1";
        var sw = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            d._lateClosed = false;
            d.PremergeFlags();
            var sums = new List<Il2Native.IL.Memory.MethodSummary>(_solver.ReachedSummaries());
            foreach (var s in sums) d.Facts.Merge(s);
            // (the flags lowering's intrinsics set as it lowers them: from the intrinsics the summaries call)
            var called = new HashSet<string>(StringComparer.Ordinal);
            foreach (var s in sums)
            {
                foreach (var im in s.Intrinsics) if (im.OwningType is MetadataType it) called.Add(it.GetName() + "." + im.GetName());
                foreach (var dm in s.Direct) if (dm.OwningType is MetadataType { } dt && dt.GetName() == "RuntimeType" && dm.GetName() is "CreateInstanceOfT" or "CreateInstanceMono" or "CallDefaultStructConstructor") { _ = d.CreateInstanceFn; _ = d.StructCtorFn; }
            }
            foreach (var k in called)
            {
                switch (k)
                {
                    case "InternPool.Literals": d._internWanted = true; break;
                    case "TypeInfo.AssemblyNames": d._assembliesWanted = true; break;
                    case "TypeInfo.ManifestResources": d._assembliesWanted = true; d._resourcesWanted = true; break;
                    case "Rt.DelegateMethodEntry": d._delegateMethodUsed = true; break;
                    case "Rt.ObjectArrayDelegate": d._objectArrayUsed = true; break;
                    case "Rt.DelegateArity" or "Rt.DynamicInvokeRaw" or "Rt.DynamicArguments": d._dynamicUsed = true; break;
                }
                if (k.StartsWith("TypeInfo.", StringComparison.Ordinal))
                {
                    var b = new Ir.LowBuilder(d.Module.AddFunction("dry", new Ir.LowSig([], [])));
                    b.I32(0); b.I32(0); b.I32(0);
                    d.TryTypeInfo(b, k["TypeInfo.".Length..]);
                }
            }
            // (the solved program as lowered: its constructions, its type objects, its functions, its stubs)
            foreach (var n in r.LiveNodes) if (n is ConstructedNode cn) d.Constructed(cn.Type);
            foreach (var t in r.Set(ReflectionSource.TypeObjects)) if (t is TypeDesc tt) { d.NoteTypeOf(tt); d.Reflectable(tt); }
            foreach (var t in d.Facts.TypeObjects) { d.NoteTypeOf(t); d.Reflectable(t); }
            foreach (var n in r.LiveNodes)
                if (n is MethodNode mn) d.FunctionFor(mn.Method);
                else if (n is SlotUseNode su) d.DispatchFor(su.Slot);
            d._compiling = null;
            int steps = 0;
            for (; steps < 20; steps++)
            {
                d._queue.Clear();
                d._compiling = null;
                if (!d.ResolveDispatch()) break;
            }
            d._queue.Clear();
            d._compiling = null;
            for (int i = 0; i < 20 && (d.RequestBoxedElements() | d.RequestArrayTypes() | d.RequestAttributeData() | d.RequestAssemblyRecords() | d.RequestDelegateThunks() | d.RequestProgramTypes() | d.RequestMemberTokens() | d.RequestTypeAttributes() | d.RequestMarshalRecords() | d.RequestMemberRecords()); i++)
                for (int j = 0; j < 20; j++)
                {
                    d._queue.Clear();
                    d._compiling = null;
                    if (!d.ResolveDispatch()) break;
                }
            // (the box-from-id round step, as CompileDataflow runs it after LowerPhase)
            d.BoxFromIdRound();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            if (trace) Console.Error.WriteLine("generator scan stopped: " + ex.GetType().Name + ": " + ex.Message + "\n" + ex.StackTrace);
        }
        var seen = new HashSet<DepNode>();
        foreach (var (n, by, what, primary) in d.FlowMisses)
        {
            if (!primary || !seen.Add(n)) continue;
            found.Add(n);
            if (trace) Console.Error.WriteLine($"generator scan: {n} <- {by} {what}");
        }
        if (trace) Console.Error.WriteLine($"generator scan: {found.Count} roots ({d.FlowMisses.Count} misses) in {sw.ElapsedMilliseconds} ms");
        return found;
    }
}
