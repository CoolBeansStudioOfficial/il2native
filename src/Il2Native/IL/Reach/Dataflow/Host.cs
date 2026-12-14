#nullable enable
using System.Collections.Generic;
using System.Linq;
using Il2Native.IL.Lower.Preinit;
using Il2Native.IL.Reach;
using Il2Native.IL.Reach.Dataflow;
using Internal.TypeSystem;

// The compiler as the dataflow engine's host: what the method source asks of it beyond
// IReachHost. A part of the partial IlCompiler, in the engine's folder, so that the engine's needs stay out of
// Lower/IlCompiler.cs (piece needs' file).
namespace Il2Native.IL.Lower;

public sealed partial class IlCompiler : IDataflowHost
{
    ProgramFacts IDataflowHost.ProgramFacts => Facts;
    TypeSystemContext IDataflowHost.TypeSystem => _ctx;

    /// <summary>The compile-time run of a static constructor, as the worklist took it (the removed Lower/Worklist.cs TryPreinit): null when
    /// preinit is off, the scan fails, or what it leaves holds a NaN or a Type object that is not a preallocated one.</summary>
    PreinitStatics? IDataflowHost.Preinit(MetadataType mt)
    {
        // (under the manager's lock: the walk reads the statics a scan of another type, on another worker, may be writing; ME-B.4)
        PreinitStatics? now;
        if (PreinitOff) now = null;
        else using (Il2Native.IL.Ir.GcProbe.L(PreMgr.Gate, 2)) now = PreinitNow(mt);
        // (the manager is the compile's: lowering between the engine's runs may refuse a type it ran (Lower/Preinit/Emit.cs).
        // The engine keeps its first answer, marked refused, so that a resumed run declares no less: monotone)
        using (Il2Native.IL.Ir.GcProbe.L(_preinitSeen, 3))
        {
            if (_preinitSeen.TryGetValue(mt, out var seen)) return now ?? (seen is { } s ? s with { Refused = true } : null);
            _preinitSeen[mt] = now;
        }
        return now;
    }

    readonly Dictionary<MetadataType, PreinitStatics?> _preinitSeen = new();

    PreinitStatics? PreinitNow(MetadataType mt)
    {
        if (PreinitOff) return null;
        var res = PreMgr.Scan(mt);
        if (!res.Ok || res.Statics == null) return null;
        var found = new List<PObj>();
        var seen = new HashSet<PObj>(System.Collections.Generic.ReferenceEqualityComparer.Instance);
        bool bad = false;
        void Walk(object? v)
        {
            if (bad) return;
            switch (v)
            {
                case float fl when float.IsNaN(fl): bad = true; return;
                case double db when double.IsNaN(db): bad = true; return;
                case PStruct st: foreach (var x in st.F.Values) Walk(x); return;
                case PObj o:
                    if (!seen.Add(o)) return;
                    found.Add(o);
                    switch (o)
                    {
                        case PTypeObj to: if (!PreinitTypeObject(to.T)) bad = true; break;
                        case PCls c: foreach (var x in c.F.Values) Walk(x); break;
                        case PArr a: foreach (var x in a.E) Walk(x); break;
                        case PBox b: Walk(b.V); break;
                    }
                    return;
            }
        }
        foreach (var v in res.Statics.Values) Walk(v);
        if (bad) return null;
        var statics = new List<(FieldDesc, bool)>(res.Statics.Count);
        foreach (var p in res.Statics) statics.Add((p.Key, p.Value != null && Il2Native.IL.Ir.Kinds.Counted(p.Key.FieldType)));
        var objects = new List<TypeDesc>();
        var stores = new List<(FieldDesc, Val)>();
        foreach (var o in found)
            switch (o)
            {
                case PCls c:
                    objects.Add(c.Type);
                    foreach (var (f, v) in c.F)
                        if (RoundFacts.FieldTracked(f) && PreMgr.ValOf(v, f.FieldType) is { } fv) stores.Add((f, fv));
                    break;
                case PArr a: objects.Add(a.Type); break;
                // (a Type object in the data is a RuntimeType: constructed, so that its virtual calls dispatch)
                case PTypeObj when RuntimeTypeOfPreinit is { } rtt: objects.Add(rtt); break;
            }
        return new PreinitStatics(statics, objects, stores);
    }

    /// <summary>IReachHost.PreinitHolds: the exact types the compile-time runs of static constructors so far left in each key (a
    /// static's value, an instance field's or an array's elements in the objects they made), worked out again when more types
    /// have been run. A value the type sets cannot name (a Type object without a preallocated RuntimeType) makes its key unknown.</summary>
    IReadOnlyCollection<TypeDesc>? Il2Native.IL.Memory.IReachHost.PreinitHolds(Il2Native.IL.Memory.MemKey k)
    {
        Dictionary<Il2Native.IL.Memory.MemKey, HashSet<TypeDesc>?> map;
        using (Il2Native.IL.Ir.GcProbe.L(_preinitSeen, 3))
        {
            if (PreinitOff) return System.Array.Empty<TypeDesc>();
            int at = PreMgr.ResultCount;
            if (_preinitHolds == null || _preinitHoldsAt != at) { _preinitHolds = PreinitHoldsMap(); _preinitHoldsAt = at; }
            map = _preinitHolds;
        }
        return map.TryGetValue(k, out var set) ? set : System.Array.Empty<TypeDesc>();
    }

    Dictionary<Il2Native.IL.Memory.MemKey, HashSet<TypeDesc>?>? _preinitHolds;
    int _preinitHoldsAt = -1;

    Dictionary<Il2Native.IL.Memory.MemKey, HashSet<TypeDesc>?> PreinitHoldsMap()
    {
        var map = new Dictionary<Il2Native.IL.Memory.MemKey, HashSet<TypeDesc>?>();
        var seen = new HashSet<object>(System.Collections.Generic.ReferenceEqualityComparer.Instance);
        var strType = _ctx.GetWellKnownType(WellKnownType.String);
        void Add(Il2Native.IL.Memory.MemKey key, object? v)
        {
            if (v is PStruct ps) { foreach (var (f, x) in ps.F) Add(new(KeyKind(f), f), x); return; }
            if (v is not PObj) return;
            TypeDesc? t = v switch { PCls c => c.Type, PArr a => a.Type, PStr => strType, PBox b => b.Type, PTypeObj => RuntimeTypeOfPreinit, _ => null };
            if (!map.TryGetValue(key, out var set)) map[key] = set = new HashSet<TypeDesc>();
            if (t == null) map[key] = null;
            else set?.Add(t);
            Walk(v);
        }
        void Walk(object o)
        {
            if (!seen.Add(o)) return;
            switch (o)
            {
                case PCls c: foreach (var (f, x) in c.F) Add(new(KeyKind(f), f), x); break;
                case PArr a: foreach (var x in a.E) Add(Il2Native.IL.Memory.MemKey.Elem(a.Type.ElementType), x); break;
                case PBox b: if (b.V is PStruct bs) foreach (var (f, x) in bs.F) Add(new(KeyKind(f), f), x); break;
            }
        }
        foreach (var (_, statics) in PreMgr.OkResults())
            foreach (var (f, v) in statics) Add(new(Il2Native.IL.Memory.KeyKind.Static, f), v);
        return map;
    }

    static Il2Native.IL.Memory.KeyKind KeyKind(FieldDesc f) => f.IsStatic ? Il2Native.IL.Memory.KeyKind.Static : Il2Native.IL.Memory.KeyKind.Field;

    /// <summary>The compile's roots (the engine's, and the solve's external roots, ClosedPath.cs LoadPhase): the entry, the exports of
    /// the program's export modules, the plugins' exports and clones, the state export's helper.</summary>
    IEnumerable<MethodDesc> IDataflowHost.Roots(MethodDesc? entry)
    {
        if (entry != null) yield return entry;
        foreach (var em in ExportModulesOf(entry)) foreach (var (_, m) in ExportMethods(em)) yield return m;
        if (_pluginState is { } s)
        {
            foreach (var m in s.Modules) foreach (var (_, x) in ExportMethods(m)) yield return x;
            foreach (var (_, x) in s.Exports) yield return x;
            foreach (var (x, _, _) in s.Clones) yield return x;
        }
        if (WantsState && TryCoreMethod("Il2Native.Runtime", "Rt", "HeapUsed") is { } used) yield return used;
    }

    /// <summary>The engine run from the entry (and this compile's other roots) alone, without compiling: the dataflow checks'.</summary>
    public Result DataflowRun(MethodDesc? entry, EngineOptions options, IEnumerable<IDependencySource>? sources = null) => MethodSource.Probe(this, entry == null ? [] : [entry], sources, options: options);

    /// <summary>EngineOptions.ImportConfig for this compile (MethodSource.ImportConfig).</summary>
    internal string DataflowImportConfig()
    {
        var paths = new List<string>(Plugins.Count);
        // (a plugin's file: there is none in the compiler compiled ahead of time, which loads no plugin, ME-D.1)
        if (Il2Native.IL.Plugins.PluginLoader.IsSupported) foreach (var p in Plugins) paths.Add(p.GetType().Assembly.Location);
        return MethodSource.ImportConfig(ThreadBuild, Checked, paths);
    }
}
