#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Il2Native.IL.Ir;
using Il2Native.IL.Memory;
using Internal.TypeSystem;

namespace Il2Native.IL.Lower;

/// <summary>Executed counts per count site: IL2NATIVE_COUNT_RC=1.
/// The sites are counted where they end up, after the back end's passes (Module.AfterOptimize): every call of
/// rt.retain and rt.release in the module, in the program's, the library's, the runtime's and the generated functions
/// (destroy, dispatch, the struct helpers), gets a counter of its own. A call to a struct helper (rt.retain_struct,
/// rt.release_struct) is a site too, of calls: tools/il-rcstats.mjs charges the helper's own count operations to the
/// sites that call it. At each object count operation the object's count before it is sorted into buckets (null,
/// immortal, 1, 2, 3-7, 8-63, 64 and more): "popular" is a count of 8 or more (Shahriyar's 3-bit overflow), and an
/// operation "changes a count" when the object is not null and not immortal.
///
/// The table is a zeroed static block: a header (the buckets, by retain and release), then three i64 per site
/// (executed, changed a count, popular). The export il2native_rcstats gives its address, il2native_rcstats_sites the
/// number of sites; host/run.mjs writes it out at exit (IL2NATIVE_RCSTATS_OUT=file), and IL2NATIVE_COUNT_RC_SITES=file
/// gets the site table: one line per site (id, kind, owner, role, category, function, cause, context), then the types
/// by id. With IL2NATIVE_IL_COUNT_OBJECTS=1 as well, the objects allocated and freed are counted per type too (live
/// objects at exit per type).
///
/// A site's role (what the count is for: a parameter, a local, a field, an element, a static, a return...) is the
/// lowering's tag when FunctionLowering called <see cref="Count"/> right after emitting the count call, else what the
/// compiler method that emitted the call and the instructions around it say (runtime and generated code, and code the
/// lowering does not tag).
/// Off (the default), nothing here runs: the module is byte-identical.</summary>
public sealed class RcStats
{
    public static readonly bool On = Environment.GetEnvironmentVariable("IL2NATIVE_COUNT_RC") == "1";
    static readonly string? s_body = Environment.GetEnvironmentVariable("IL2NATIVE_COUNT_RC_BODY") is { Length: > 0 } bn ? bn : null;
    public static readonly string? SitesFile = Environment.GetEnvironmentVariable("IL2NATIVE_COUNT_RC_SITES") is { Length: > 0 } f ? f : null;

    /// <summary>Bytes before the first site: the buckets of retains (8 i64), of releases (8 i64), then the calls that
    /// entered rt.retain and rt.release (an i64 each; the rest unused).</summary>
    const int Header = 256, SiteBytes = 24, ReleaseBuckets = 64, EnteredRetain = 128, EnteredRelease = 136;

    readonly IlCompiler _c;
    internal RcStats(IlCompiler c)
    {
        _c = c;
        // (the middle end writes the counts' common case out in loops, IL/Opt/RcFastPaths.cs, by default: a count done
        // there is no call, so no site would see it. Measuring, every count stays a call; the pass reads the switch when
        // the low passes run, after this)
        if (Environment.GetEnvironmentVariable("IL2NATIVE_RC_FAST") != "0")
        {
            if (Environment.GetEnvironmentVariable("IL2NATIVE_RC_FAST") is { Length: > 0 } v) Console.Error.WriteLine($"rcstats: IL2NATIVE_RC_FAST={v} ignored: the counts' fast paths are off while counting");
            Environment.SetEnvironmentVariable("IL2NATIVE_RC_FAST", "0");
        }
    }

    // ------------------------------------------------------------------ the lowering's tags

    static bool IsCountCall(Node x) => x.Op == Opc.Call && x.X is LowFunction g && IsCountFn(g.Name);
    static bool IsCountFn(string n) => CountRc.IsCountFn(n);

    /// <summary>A new site (dense id, in lowering order: stable, since lowering order is) for one count operation.
    /// The sites counted are the module's count calls after optimization, numbered there; this gives -1.</summary>
    internal int Site(MethodDesc method, FNode countOp, RcCategory category) => -1;

    /// <summary>The counter of a site, at the count operation: FunctionLowering calls it right after it built the count
    /// call (rt.retain, rt.release, a struct helper). Nothing is built: the call just built is tagged with the category
    /// and the role of the node, and the counter is put beside it after optimization (a tag rides along when the call
    /// is inlined). A count call of the node not yet built is tagged when it is (the next one).</summary>
    internal void Count(LowBuilder e, MethodDesc method, FNode countOp, RcCategory category)
    {
        ushort tag = CountRc.CauseOf("tag " + category + " " + RoleOf(countOp));
        if (e.LastCall is { } c && IsCountCall(c) && !IsTag(c.Cause)) c.Cause = tag;
        else e.NextCountCause = tag;
    }

    static bool IsTag(ushort cause) => cause > 0 && cause <= CountRc.Causes.Count && CountRc.Causes[cause - 1].StartsWith("tag ", StringComparison.Ordinal);

    /// <summary>What a count operation is for, from its node: the slot a load or store is of, else the source of the
    /// value counted (a Retain or Release of an argument is a parameter's, of a call's result a return's).</summary>
    static string RoleOf(FNode n) => n.Op switch
    {
        Opc.Retain or Opc.Release => n.A.Count > 0 ? SourceOf(n.A[0], 0) : "other",
        Opc.LdFld or Opc.StFld => "field",
        Opc.LdElem or Opc.StElem => "element",
        Opc.LdSFld or Opc.StSFld => "static",
        Opc.VarLd or Opc.VarSt or Opc.InitObj => "local",
        Opc.LdInd or Opc.StInd or Opc.LdObj => "indirect",
        Opc.Ret => "return",
        Opc.Throw or Opc.Rethrow or Opc.CatchVal => "exception",
        Opc.Phi => "phi",
        Opc.Call or Opc.CallI or Opc.NewObj => "argument",
        Opc.CastClass or Opc.IsInst => "cast",
        Opc.Arg => "parameter",
        Opc.Box => "box",
        _ => n.Op.ToString().ToLowerInvariant(),
    };

    static string SourceOf(FNode v, int depth) => v.Op switch
    {
        Opc.Arg => "parameter",
        Opc.LdFld => "field",
        Opc.LdElem => "element",
        Opc.LdSFld => "static",
        Opc.VarLd => "local",
        Opc.LdInd or Opc.LdObj => "indirect",
        Opc.Call or Opc.CallI => "return",
        Opc.NewObj or Opc.NewArr or Opc.Box => "new",
        Opc.Phi => "phi",
        Opc.CatchVal => "exception",
        Opc.CastClass or Opc.IsInst when v.A.Count > 0 && depth < 8 => SourceOf(v.A[0], depth + 1),
        _ => "other",
    };

    // ------------------------------------------------------------------ the table

    IAddress _table = null!;
    int _capacity;
    LowFunction _retainHit = null!, _releaseHit = null!, _callHit = null!, _sitesFn = null!;
    IAddress? _live;
    int _liveSlots;

    /// <summary>The table, its counting functions and exports, and the hook that puts the counters at the sites after
    /// optimization (from GenerateLate, once every method is lowered).</summary>
    internal void EmitLate()
    {
        // (the capacity: the count calls so far, which inlining copies, and the generated functions' to come;
        // IL2NATIVE_COUNT_RC_MAX sets it, and sites past it share the last counter, which the host reports)
        int calls = 0;
        foreach (var f in _c.Module.Functions)
            if (f.Body != null) foreach (var blk in f.Body.Blocks) foreach (var x in blk.Code) if (x.Op == Opc.Call && x.X is LowFunction g && (IsCountFn(g.Name) || g.Name is "rt.retain_contents")) calls++;
        _capacity = int.TryParse(Environment.GetEnvironmentVariable("IL2NATIVE_COUNT_RC_MAX"), out int cap) && cap > 0 ? cap : Math.Max(1 << 14, 3 * calls + (1 << 14));
        _table = _c.NamedStatic("rcstats.table", Header + SiteBytes * (_capacity + 1), 8);
        // (rt.retain and rt.release count the calls that reach them, against the sites' sum. The counter is an atomic
        // add, and the back end's inliner keeps a function with atomics a call: a copy of rt.retain written into a loop,
        // as the back end does with small leaf functions, would be a count no site sees. Only inlining differs from
        // the module as built without counting)
        foreach (var (fn, at) in new[] { (_c.Rt.Retain, EnteredRetain), (_c.Rt.Release, EnteredRelease) })
        {
            LowBuilder.Prepend(fn, pre => { pre.I32Addr(_table); pre.I64(1); pre.Emit(LOp.I64AtomicRmwAdd, at, 3); pre.Drop(); });
        }

        // (IL2NATIVE_IL_COUNT_OBJECTS: objects per type, made and freed)
        if (_c.CountObjects)
        {
            _liveSlots = _c.RcTypeCount() + 4096;
            _live = _c.NamedStatic("rcstats.live", 8 * _liveSlots, 8);
        }

        _retainHit = ObjectHit("rcstats.retain", 0);
        _releaseHit = ObjectHit("rcstats.release", ReleaseBuckets);
        _callHit = _c.Module.AddFunction("rcstats.call", new LowSig([VK.I32], []));
        {
            var e = new LowBuilder(_callHit);
            SiteAddr(e, 0); e.I64(1); e.Emit(LOp.I64AtomicRmwAdd, Header, 3); e.Drop();
        }
        _callHit.Exports.Add("il2native_rcstats_call");
        var tf = _c.Module.AddFunction("il2native_rcstats", new LowSig([], [VK.I32]));
        tf.Exports.Add("il2native_rcstats");
        new LowBuilder(tf).I32Addr(_table);
        // (the number of sites: its body is written once they are known)
        _sitesFn = _c.Module.AddFunction("il2native_rcstats_sites", new LowSig([], [VK.I32]));
        _sitesFn.Exports.Add("il2native_rcstats_sites");
        new LowBuilder(_sitesFn).I32(0);
        if (_live != null)
        {
            var lf = _c.Module.AddFunction("il2native_rcstats_live", new LowSig([], [VK.I32]));
            lf.Exports.Add("il2native_rcstats_live");
            new LowBuilder(lf).I32Addr(_live);
            var ln = _c.Module.AddFunction("il2native_rcstats_live_slots", new LowSig([], [VK.I32]));
            ln.Exports.Add("il2native_rcstats_live_slots");
            new LowBuilder(ln).I32(_liveSlots);
        }
    }

    /// <summary>The address of site (local s) in the table, on the stack.</summary>
    void SiteAddr(LowBuilder e, int s)
    {
        e.Get(s); e.I32(_capacity); e.Get(s); e.I32(_capacity); e.Op(LOp.I32LtU); e.Select();
        e.I32(SiteBytes); e.Op(LOp.I32Mul); e.I32Addr(_table); e.Op(LOp.I32Add);
    }

    /// <summary>(object, site) -> object: the site's counters and the object's count's bucket.</summary>
    LowFunction ObjectHit(string name, int buckets)
    {
        var f = _c.Module.AddFunction(name, new LowSig([VK.I32, VK.I32], [VK.I32]));
        f.Exports.Add("il2native_" + name.Replace('.', '_'));
        var e = new LowBuilder(f);
        int c = e.AddLocal(VK.I32), b = e.AddLocal(VK.I32), a = e.AddLocal(VK.I32);
        // (address 0 is readable; its word is not used when the object is null)
        e.Get(0); e.Load(LOp.I32Load); e.Set(c);
        e.I32(6); e.Set(b);
        void Step(int bucket, Action cond) { e.I32(bucket); e.Get(b); cond(); e.Select(); e.Set(b); }
        Step(5, () => { e.Get(c); e.I32(64); e.Op(LOp.I32LtS); });
        Step(4, () => { e.Get(c); e.I32(8); e.Op(LOp.I32LtS); });
        Step(3, () => { e.Get(c); e.I32(2); e.Op(LOp.I32Eq); });
        Step(2, () => { e.Get(c); e.I32(1); e.Op(LOp.I32Eq); });
        Step(1, () => { e.Get(c); e.I32(1); e.Op(LOp.I32LtS); });
        Step(0, () => { e.Get(0); e.Op(LOp.I32Eqz); });
        e.I32Addr(_table); e.Get(b); e.I32(3); e.Op(LOp.I32Shl); e.Op(LOp.I32Add); e.I64(1); e.Emit(LOp.I64AtomicRmwAdd, buckets, 3); e.Drop();
        SiteAddr(e, 1); e.Set(a);
        e.Get(a); e.I64(1); e.Emit(LOp.I64AtomicRmwAdd, Header, 3); e.Drop();
        e.Get(a); e.Get(b); e.I32(2); e.Op(LOp.I32GeU); e.Op(LOp.I64ExtendI32U); e.Emit(LOp.I64AtomicRmwAdd, Header + 8, 3); e.Drop();
        e.Get(a); e.Get(b); e.I32(5); e.Op(LOp.I32GeU); e.Op(LOp.I64ExtendI32U); e.Emit(LOp.I64AtomicRmwAdd, Header + 16, 3); e.Drop();
        e.Get(0);
        return f;
    }

    // ------------------------------------------------------------------ after optimization: the sites

    sealed record SiteInfo(string Kind, string Owner, string Role, string Category, string Function, string Cause, string Context);

    /// <summary>The sites, on the program as the middle end's passes left it (IlCompiler.Emit, before the back end): each
    /// count call gets its counter, the object it counts passing through the counting function.</summary>
    internal void Instrument(IEnumerable<LowFunction> functions)
    {
        var fns = functions.ToList();
        var methods = new Dictionary<LowFunction, MethodDesc>();
        var byName = new Dictionary<string, MethodDesc>();
        foreach (var (m, f) in _c.RcFunctionMap()) { methods.TryAdd(f, m); byName.TryAdd(f.Name, m); }
        var sites = new List<SiteInfo>();
        var own = new HashSet<LowFunction> { _retainHit, _releaseHit, _callHit };
        foreach (var f in fns)
        {
            if (own.Contains(f) || f.Body == null) continue;
            if (f.Name is "rt.retain" or "rt.release") continue;
            // (a body shared among identical ones, "shared <name>": its first method's)
            if (!methods.TryGetValue(f, out var md) && f.Name.StartsWith("shared ", StringComparison.Ordinal)) byName.TryGetValue(f.Name[7..], out md);
            string owner = OwnerOf(f, md);
            // (IL2NATIVE_COUNT_RC_BODY=name: the bodies of the functions whose name contains it, on stderr)
            if (s_body != null && f.Name.Contains(s_body, StringComparison.Ordinal)) Console.Error.WriteLine(LowText.Print(f));
            foreach (var blk in f.Body.Blocks)
                for (int i = 0; i < blk.Code.Count; i++)
                {
                    var n = blk.Code[i];
                    if (n.Op != Opc.Call || n.X is not LowFunction g) continue;
                    bool obj = g.Name is "rt.retain" or "rt.release";
                    bool helper = !obj && (IsCountFn(g.Name) || g.Name == "rt.retain_contents");
                    if (!obj && !helper) continue;
                    int id = sites.Count;
                    string cause = n.Cause > 0 && n.Cause <= CountRc.Causes.Count ? CountRc.Causes[n.Cause - 1] : "";
                    var (role, cat) = Classify(f, n, cause, owner);
                    string kind = g.Name == "rt.retain" ? "retain" : g.Name == "rt.release" ? "release" : "call " + g.Name;
                    sites.Add(new SiteInfo(kind, owner, role, cat, f.Name, cause.StartsWith("tag ", StringComparison.Ordinal) ? "" : cause, Context(f, n)));
                    var c = new Node { Op = Opc.Const, Kind = VK.I32, I = id, Id = f.Body.NextId(), Block = blk, Pos = n.Pos, Scope = n.Scope };
                    blk.Code.Insert(i++, c);
                    if (obj)
                    {
                        var hit = new Node { Op = Opc.Call, Kind = VK.I32, X = g.Name == "rt.retain" ? _retainHit : _releaseHit, A = [n.A[0], c], Id = f.Body.NextId(), Block = blk, Pos = n.Pos, Scope = n.Scope };
                        blk.Code.Insert(i++, hit);
                        n.A[0] = hit;
                    }
                    else blk.Code.Insert(i++, new Node { Op = Opc.Call, Kind = VK.Void, X = _callHit, A = [c], Id = f.Body.NextId(), Block = blk, Pos = n.Pos, Scope = n.Scope });
                }
        }
        _sitesFn.Body = null; _sitesFn.Builder = null;
        { var sb = new LowBuilder(_sitesFn); sb.I32(sites.Count); sb.Finish(); }
        if (_live != null) CountObjectsPerType(fns, methods);
        if (sites.Count > _capacity) Console.Error.WriteLine($"rcstats: {sites.Count} sites, the table has {_capacity}: those past it share its last counter (IL2NATIVE_COUNT_RC_MAX)");
        if (SitesFile != null)
        {
            using var w = new StreamWriter(SitesFile);
            w.WriteLine($"#rcstats\t1\tsites={sites.Count}\tcapacity={_capacity}");
            for (int i = 0; i < sites.Count; i++)
            {
                var s = sites[i];
                w.WriteLine($"{i}\t{s.Kind}\t{s.Owner}\t{s.Role}\t{s.Category}\t{Clean(s.Function)}\t{Clean(s.Cause)}\t{Clean(s.Context)}");
            }
            foreach (var (id, name) in _c.RcTypeNames()) w.WriteLine($"#type\t{id}\t{Clean(name)}");
        }
    }

    static string Clean(string s) => s.Replace('\t', ' ').Replace('\n', ' ').Replace('\r', ' ');

    /// <summary>Whose code a function is: the program's, the library's (CoreLib's collections apart: "containers"),
    /// the runtime's (Il2Native.Runtime's C#), or generated (the rt.* functions, destroy, dispatch, stubs).</summary>
    static string OwnerOf(LowFunction f, MethodDesc? m)
    {
        if (m == null) return f.Name.StartsWith("rt.retain_struct ", StringComparison.Ordinal) || f.Name.StartsWith("rt.release_struct ", StringComparison.Ordinal) ? "helper" : "generated";
        var t = m.OwningType;
        while (t is MetadataType { ContainingType: { } outer }) t = outer;
        if (t is not MetadataType mt) return "library";
        string ns = mt.GetNamespace() ?? "";
        if (ns.StartsWith("Il2Native.Runtime", StringComparison.Ordinal)) return "runtime";
        string asm = mt.Module is IAssemblyDesc ad ? ad.GetName().Name ?? "" : "";
        bool lib = asm is "System.Private.CoreLib" or "netstandard" or "mscorlib" || asm.StartsWith("System.", StringComparison.Ordinal) || asm.StartsWith("Microsoft.", StringComparison.Ordinal);
        if (!lib) return "program";
        if (ns.StartsWith("System.Collections", StringComparison.Ordinal)) return "containers";
        return "library";
    }

    /// <summary>A site's role and category: the lowering's tag, else the compiler method that emitted the call and the
    /// instructions before it.</summary>
    static (string Role, string Category) Classify(LowFunction f, Node n, string cause, string owner)
    {
        if (cause.StartsWith("tag ", StringComparison.Ordinal))
        {
            var parts = cause.Split(' ');
            return (parts.Length > 2 ? parts[2] : "other", parts[1]);
        }
        string first = cause.Split(" <- ")[0];
        if (owner is "generated" or "helper")
        {
            if (f.Name == "rt.destroy" || f.Name.StartsWith("destroy", StringComparison.Ordinal)) return ("destroy", "Destroy");
            // (the generated range helpers: an array range's elements counted one by one, for Array.Copy, Clear and the
            // collections' bulk moves; the arena's generated links)
            if (f.Name.StartsWith("rt.retain_range", StringComparison.Ordinal) || f.Name.StartsWith("rt.release_range", StringComparison.Ordinal)) return ("range", "Range");
            if (IsArenaFn(f.Name)) return ("arena", "Arena");
            return (owner == "helper" ? "struct" : "runtime", "untagged");
        }
        // (the runtime's C#: the arena's and the part pairs' bookkeeping, else the runtime's own)
        if (owner == "runtime") return (IsArenaFn(f.Name) ? "arena" : FromContext(f, n), IsArenaFn(f.Name) ? "Arena" : "Runtime");
        string role = first switch
        {
            "ReleaseVars" => "local",
            "Run" or "EmitTry" => "unwind",
            "PhiCopies" => "phi",
            "EmitTerminator" => "return",
            "StoreAt" or "StoreStruct" => IsStoreOld(n) ? "store-old" : "store-retain",
            "Call" or "AfterCall" or "PushCallArgs" or "PushCallArgs" or "NewObj" => "argument",
            _ => FromContext(f, n),
        };
        return (role, "untagged");
    }

    /// <summary>The arena's code (cycle-capable groups): the generated arena.* functions and
    /// rt.copy_assign_linked, and the runtime's Rt.Arena*, Rt.Part*, Rt.UpStore.</summary>
    static bool IsArenaFn(string name)
    {
        if (name.StartsWith("arena.", StringComparison.Ordinal) || name.StartsWith("rt.copy_assign_linked", StringComparison.Ordinal)) return true;
        int at = name.IndexOf("Il2Native.Runtime.Rt.", StringComparison.Ordinal);
        if (at < 0) return false;
        var m = name.AsSpan(at + "Il2Native.Runtime.Rt.".Length);
        return m.StartsWith("Arena") || m.StartsWith("Part") || m.StartsWith("UpStore");
    }

    /// <summary>A store's release of the old value comes after the store; its retain of the new one before it.</summary>
    static bool IsStoreOld(Node n) => n.X is LowFunction { Name: "rt.release" };

    /// <summary>Where the value counted came from: the node that made the call's operand.</summary>
    static string FromContext(LowFunction f, Node n, int depth = 0)
    {
        if (n.A.Length == 0) return "other";
        var p = n.A[0];
        while (p.Op == Opc.Call && p.X is LowFunction { Name: "rt.nonnull" } && p.A.Length > 0) p = p.A[0];
        if (p.Op == Opc.Lo && p.L == LOp.I32Load)
        {
            var addr = p.A[0];
            while (addr.Op == Opc.Call && addr.X is LowFunction { Name: "rt.nonnull" } && addr.A.Length > 0) addr = addr.A[0];
            if (addr.Op == Opc.Const && addr.X is IAddress) return "static";
            if (addr.Op == Opc.Call && addr.X is LowFunction ea && ea.Name.StartsWith("rt.elem_addr", StringComparison.Ordinal)) return "element";
            if (addr.Op == Opc.Lo && addr.L is LOp.I32Add or LOp.I32Shl or LOp.I32Mul) return "element";
            return "field";
        }
        if (p.Op == Opc.VarLd) return p.I < f.Sig.Params.Length ? "parameter" : "local";
        if (p.Op == Opc.Arg) return "parameter";
        if (p.Op == Opc.Call && p.X is LowFunction g)
        {
            if (g.Name is "rt.retain" && depth < 4) return FromContext(f, p, depth + 1);
            if (g.Name.StartsWith("rt.cast", StringComparison.Ordinal) || g.Name.StartsWith("rt.isinst", StringComparison.Ordinal)) return depth < 4 ? FromContext(f, p, depth + 1) : "cast";
            return g.Name.Contains("Rt.Alloc", StringComparison.Ordinal) ? "new" : "return";
        }
        return "other";
    }

    static string Context(LowFunction f, Node n)
    {
        var parts = new List<string>();
        var code = n.Block.Code;
        int i = code.IndexOf(n);
        for (int k = Math.Max(0, i - 3); k <= Math.Min(code.Count - 1, i + 1); k++)
        {
            var x = code[k];
            string s = x.Op == Opc.Lo ? x.L.ToString() : x.Op.ToString();
            if (x.X is LowFunction g) s += " " + (g.Name.Length > 40 ? g.Name[..40] : g.Name);
            else if (x.Op is Opc.VarLd or Opc.VarSt) s += " " + (x.I < f.Sig.Params.Length ? "p" : "l") + x.I;
            else if (x.Op == Opc.Lo && x.L is LOp.I32Load or LOp.I32Store) s += "+" + x.I;
            else if (x.X is IAddress) s += " addr";
            parts.Add(k == i ? "[" + s + "]" : s);
        }
        return string.Join(" ; ", parts);
    }

    /// <summary>IL2NATIVE_IL_COUNT_OBJECTS too: each allocation's type counted up at Rt.AllocObject's entry (its type id
    /// argument), each free's counted down at Rt.FreeObject's (the type id in the header, which a free leaves until
    /// it reuses the block); live per type at exit is the difference.</summary>
    void CountObjectsPerType(List<LowFunction> fns, Dictionary<LowFunction, MethodDesc> methods)
    {
        foreach (var f in fns)
        {
            if (!methods.TryGetValue(f, out var m) || m.OwningType is not MetadataType rt || rt.GetName() != "Rt" || rt.GetNamespace() != "Il2Native.Runtime") continue;
            bool alloc = m.GetName() == "AllocObject", free = m.GetName() is "FreeObject" or "FreeFixed" or "FreeObjectArena";
            if (!alloc && !free) continue;
            LowBuilder.Prepend(f, tmp =>
            {
            int t = tmp.AddLocal(VK.I32);
            if (alloc) tmp.Get(1); else { tmp.Get(0); tmp.Load(LOp.I32Load, 4); }
            tmp.Set(t);
            // (an id past the table counts in its last slot)
            tmp.Get(t); tmp.I32(_liveSlots - 1); tmp.Get(t); tmp.I32(_liveSlots); tmp.Op(LOp.I32LtU); tmp.Select();
            tmp.I32(3); tmp.Op(LOp.I32Shl); tmp.I32Addr(_live!); tmp.Op(LOp.I32Add);
            tmp.I64(alloc ? 1 : -1); tmp.Emit(LOp.I64AtomicRmwAdd, 0, 3); tmp.Drop();
            });
        }
    }
}

public sealed partial class IlCompiler
{
    /// <summary>RcStats: the methods' functions (to tell program, library and runtime code apart), their
    /// specialization variants' functions included (an owned or borrowed-return entry is its method's code).</summary>
    internal IEnumerable<(MethodDesc, LowFunction)> RcFunctionMap() => _functions.Select(p => (p.Key, p.Value)).Concat(_variantFns.Select(p => (p.Key.Item1, p.Value)));

    /// <summary>RcStats: how many types have ids (the per-type table's size, before the ids are final).</summary>
    internal int RcTypeCount() => _types.Count + 2;

    /// <summary>RcStats: each type's final id (the one in object headers) and name.</summary>
    internal IEnumerable<(int, string)> RcTypeNames()
    {
        if (_finalIds.Length != _types.Count) yield break;
        for (int i = 0; i < _types.Count; i++) yield return (_finalIds[i], _types[i].ToString() ?? "?");
    }
}
