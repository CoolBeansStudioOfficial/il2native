#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using Il2Native.IL.Ir;
using Il2Native.IL.Lower.Preinit;
using Il2Native.IL.Reach;
using Il2Native.IL.Types;
using Internal.TypeSystem;

namespace Il2Native.IL.Lower;

// What a preinitialized type becomes in the module: its statics are initial data in place of a zeroed
// block, the objects they hold (and those hold) are data too, immortal (a count of -1: no retain or release changes
// it, nothing frees it, its finalizer, if it had one, would never run: such a class is not preinitialized), and the
// type has no run-time constructor and no check at its accesses.
public sealed partial class IlCompiler
{
    PreinitManager PreMgr
    {
        get
        {
            if (_ctx.PreinitState is PreinitManager m) return m;
            // (one per context, made under a lock: the engine's processings may ask first on several workers at once; ME-B.4)
            lock (s_preMgrLock)
            {
                if (_ctx.PreinitState is PreinitManager m2) return m2;
                var mgr = new PreinitManager(_ctx, Facts.Substitutions);
                _ctx.PreinitState = mgr;
                return mgr;
            }
        }
    }
    static readonly object s_preMgrLock = new();

    static readonly bool s_preinitStats = Environment.GetEnvironmentVariable("IL2NATIVE_PREINIT_STATS") == "1";

    readonly Dictionary<TypeDesc, TypeResult?> _preInfo = new();
    /// <summary>The types with a static constructor the module's code asked about (an access, a call).</summary>
    readonly HashSet<TypeDesc> _cctorTypes = [];
    /// <summary>The objects each preinitialized type brought into the data (those no earlier type had).</summary>
    readonly Dictionary<TypeDesc, List<PObj>> _preOwned = new();
    readonly Dictionary<TypeDesc, LowFunction> _countInit = new();
    readonly HashSet<PObj> _preSeen = new(ReferenceEqualityComparer.Instance);
    readonly List<PObj> _preObjects = [];
    readonly Dictionary<int, (TypeResult Result, int Kind)> _preBlocks = new();
    readonly Dictionary<PObj, Blob> _preBlobs = new(ReferenceEqualityComparer.Instance);
    readonly HashSet<PObj> _preArena = new(ReferenceEqualityComparer.Instance);
    readonly Dictionary<PObj, IAddress> _preArenaAddr = new(ReferenceEqualityComparer.Instance);
    /// <summary>The words before a cycle-capable object's header (Runtime.cs ArenaPrefix: 40 with threads, else 32).</summary>
    static int PreArenaPrefix => Il2Native.IL.Ir.Constants.Threads ? 40 : 32;
    sealed class OffsetAddress(IAddress b, int k) : IAddress { public int Address => b.Address + k; public bool Immortal => true; }
    readonly Dictionary<int, Blob> _preBlockBlobs = new();

    /// <summary>The type's static constructor, interpreted at compile time: its statics as it leaves them, which become
    /// the module's data; or null, and the type keeps its constructor, run before its first use as before.</summary>
    /// <summary>No preinitialization: switched off, or a build with plugins (a plugin reads and instruments the program as
    /// written, its static constructors' writes included, SPEC 12.1: preinitialization is an optimization after it).</summary>
    internal bool PreinitOff => Plugins.Count > 0 || _pluginAnalysis || ThreadBuild;   // (threads: the escape analysis sees statics by their stores, which preinit moves to compile time: t281)

    internal TypeResult? Preinit(TypeDesc t)
    {
        if (PreinitOff || t is not MetadataType { HasStaticConstructor: true } mt) return null;
        if (_preInfo.TryGetValue(t, out var known)) return known;
        // (from PreCreate on, the answers are PreMake's (PreinitAll: every type the engine asked about, every live constructor's owner, in key
        // order); another type is lazy, its constructor run before its first use (a closed miss if it is not live))
        if (_jobsFixed) return null;
        var res = PreMgr.Scan(mt);
        TypeResult? r = res.Ok ? RegisterPreinit(mt, res) : null;
        // (no solution yet: the answer may change, not kept)
        if (res.Ok && r == null && Solution == null) return null;
        _preInfo[t] = r;
        return r;
    }

    /// <summary>The objects of the type's statics: each one registered once for the module, its type constructed, its
    /// strings literals. Refused (the type stays lazy, for the rest of the compilation) when the module cannot hold
    /// them as data.</summary>
    TypeResult? RegisterPreinit(MetadataType t, TypeResult res)
    {
        var found = new List<PObj>();
        var local = new HashSet<PObj>(ReferenceEqualityComparer.Instance);
        string? why = null;
        void Walk(object? v)
        {
            if (why != null) return;
            switch (v)
            {
                case float fl when float.IsNaN(fl): why = "a NaN in the data"; return;
                case double db when double.IsNaN(db): why = "a NaN in the data"; return;
                case PStruct s: foreach (var x in s.F.Values) Walk(x); return;
                case PObj o:
                    if (_preSeen.Contains(o) || !local.Add(o)) return;
                    found.Add(o);
                    switch (o)
                    {
                        case PTypeObj to: if (!PreinitTypeObject(to.T)) why = "a Type object in the data"; break;
                        case PCls c: foreach (var x in c.F.Values) Walk(x); break;
                        case PArr a: foreach (var x in a.E) Walk(x); break;
                        case PBox b: Walk(b.V); break;
                    }
                    return;
            }
        }
        foreach (var v in res.Statics!.Values) Walk(v);
        // (an object a static holds, replaced by code that runs later, would stay as data after .NET frees it: a leak by the
        // bar. So only a type none of whose reference statics lowered code writes is preinitialized: the round before's
        // facts know (none in round 0, which is never the last of several; the constructor, not lowered when preinitialized, is no
        // writer)
        if (why == null)
        {
            var prev = Facts.Previous;
            if (prev != null)
            foreach (var (f, v) in res.Statics)
                if (v != null && Kinds.Counted(f.FieldType) && prev.Written(f)) { why = "the reference static " + f + " is written after the constructor"; break; }
            if (why != null) { PreMgr.Refuse(t, why); return null; }
        }
        if (why == null)
        {
            // (an object of a cycle-capable type has the arena's words before its header: not made in data yet)
            if (Solution == null) return null;
            var g = Groups;
            if (g.Any)
                foreach (var o in found)
                {
                    var ot = o switch { PCls c => (TypeDesc)c.Type, PArr a => a.Type, PBox b => b.Type, _ => null };
                    if (ot != null && g.SccOf(ot) != 0)
                    {
                        // (made in data with the arena's words before its header, as a member's block starts: the tag of no side words and
                        // zeros (no arena, no slot bits), its count the immortal one, so it never joins an arena; refusing it made the engine
                        // resume and the whole program lower again (Array.Empty<object>'s array, List<object>'s empty array: 46 of 146
                        // programs in f1-f3)
                        _preArena.Add(o); continue;
                    }
                }
        }
        if (why != null) { PreMgr.Refuse(t, why); return null; }
        _preOwned[t] = found.Where(o => o is not (PStr { Literal: true } or PTypeObj)).ToList();
        foreach (var o in found)
        {
            _preSeen.Add(o);
            // (a Type object is typeof(T)'s preallocated object (RtPrealloc.cs), noted as an entry now, before the layout as
            // RtEntry requires; no blob of its own, and immortal like every typeof value, so the count trigger leaves it out)
            if (o is PTypeObj pto) { NoteTypeOf(pto.T); Reflectable(pto.T); RtEntry(pto.T); continue; }
            // (a string literal is the module's own, one per text)
            if (o is PStr { Literal: true } ls) { IlLiteral(ls.S); continue; } // (string.Intern's pool holds it: InternTable.cs)
            _preObjects.Add(o);
            switch (o)
            {
                case PCls c:
                    Constructed(c.Type);
                    foreach (var (f, v) in c.F)
                        if (RoundFacts.FieldTracked(f) && PreMgr.ValOf(v, f.FieldType) is { } fv) Facts.NotePreinitStore(f, fv);
                    break;
                case PArr a: Constructed(a.Type); break;
                case PBox b: Boxed(b.Type); break;
            }
        }
        return res;
    }

    /// <summary>A type's static block is created: with the initial values of the preinitialized type's statics.</summary>
    void NotePreinitBlock(int index, TypeDesc owner, int kind)
    {
        if (kind > 1 || Preinit(owner) is not { } r) return;
        _preBlocks[index] = (r, kind);
    }

    // ------------------------------------------------------------------ layout

    /// <summary>At the layout: the objects as data (header, fields) and the blocks of statics with their values.</summary>
    void BuildPreinitData()
    {
        if (_preObjects.Count == 0 && _preBlocks.Count == 0) return;
        foreach (var o in _preObjects)
        {
            int pre = _preArena.Contains(o) ? PreArenaPrefix : 0;
            var blob = DataBlob(new byte[pre + PreObjectSize(o)], 8);
            _preBlobs[o] = blob;
            if (pre > 0) { Put(blob.Bytes, 0, -2); _preArenaAddr[o] = new OffsetAddress(blob, pre); } // (the tag: PrefixMark, no side words)
        }
        foreach (var o in _preObjects)
        {
            var b = _preBlobs[o];
            var d = b.Bytes;
            int o0 = _preArena.Contains(o) ? PreArenaPrefix : 0;
            Put(d, o0, -1);
            switch (o)
            {
                case PCls c:
                    Put(d, o0 + 4, _finalIds[_typeIds[c.Type]]);
                    foreach (var (f, v) in c.F) WriteValue(b, o0 + IlContext.FieldOffset(f), f.FieldType, v);
                    break;
                case PArr a:
                {
                    Put(d, o0 + 4, _finalIds[_typeIds[a.Type]]);
                    Put(d, o0 + 12, a.E.Length);
                    var et = a.Type.ElementType;
                    int es = SizeOfAny(et);
                    for (int i = 0; i < a.E.Length; i++) WriteValue(b, o0 + ArrayDataOffset(a.Type) + i * es, et, a.E[i]);
                    break;
                }
                case PBox bx:
                    Put(d, o0 + 4, _finalIds[_typeIds[bx.Type]]);
                    WriteValue(b, o0 + IlContext.ObjectHeader, bx.Type, bx.V);
                    break;
                case PStr s:
                    Put(d, 4, 1);
                    Put(d, 12, s.S.Length);
                    for (int i = 0; i < s.S.Length; i++) { d[16 + 2 * i] = (byte)s.S[i]; d[17 + 2 * i] = (byte)(s.S[i] >> 8); }
                    break;
            }
        }
        // (in the blocks' key order, not the order lowering asked for them, ME-C.1)
        foreach (var (index, (res, kind)) in _preBlocks.OrderBy(kv => _staticBlockKeys[kv.Key], StringComparer.Ordinal).ThenBy(kv => kv.Key))
        {
            var (owner, _, size, align) = _staticBlocks[index];
            var blob = DataBlob(new byte[Math.Max(size, 0)], Math.Max(align, 4));
            _preBlockBlobs[index] = blob;
            foreach (var (f, v) in res.Statics!)
            {
                if ((f.HasGCStaticBase ? 1 : 0) != kind) continue;
                WriteValue(blob, f.Offset.AsInt, f.FieldType, v);
            }
        }
    }

    static void Put(byte[] d, int at, int v) { d[at] = (byte)v; d[at + 1] = (byte)(v >> 8); d[at + 2] = (byte)(v >> 16); d[at + 3] = (byte)(v >> 24); }

    static int PreObjectSize(PObj o) => o switch
    {
        PCls c => Math.Max(IlContext.InstanceSize(c.Type), IlContext.ObjectHeader),
        PArr a => ArrayDataOffset(a.Type) + a.E.Length * SizeOfAny(a.Type.ElementType),
        PBox b => IlContext.ObjectHeader + Math.Max(4, SizeOfAny(b.Type)),
        PStr s => 18 + 2 * s.S.Length,
        _ => throw new InvalidOperationException(),
    };

    IAddress PreAddress(PObj o) => o switch
    {
        PStr { Literal: true } s => StringLiteral(s.S),
        PTypeObj to => RtEntry(to.T),
        _ => _preArenaAddr.TryGetValue(o, out var ao) ? ao : _preBlobs[o],
    };

    /// <summary>A value of the type at an offset of a blob (a field, an element, a static): its bytes, and a relocation
    /// for each reference.</summary>
    void WriteValue(Blob b, int at, TypeDesc t, object? v)
    {
        var d = b.Bytes;
        if (v is PStruct && t.Category is not (TypeFlags.ValueType or TypeFlags.Nullable)) throw new InvalidOperationException($"preinit: a struct value for the {t.Category} {t} at {at}");
        switch (t.Category)
        {
            case TypeFlags.Boolean: case TypeFlags.Byte: case TypeFlags.SByte: d[at] = (byte)(int)v!; return;
            case TypeFlags.Char: case TypeFlags.Int16: case TypeFlags.UInt16: { int x = (int)v!; d[at] = (byte)x; d[at + 1] = (byte)(x >> 8); return; }
            case TypeFlags.Int32: case TypeFlags.UInt32: case TypeFlags.IntPtr: case TypeFlags.UIntPtr: case TypeFlags.Pointer: case TypeFlags.FunctionPointer:
                Put(d, at, (int)v!); return;
            case TypeFlags.Int64: case TypeFlags.UInt64: BitConverter.GetBytes((long)v!).CopyTo(d, at); return;
            case TypeFlags.Single: BitConverter.GetBytes((float)v!).CopyTo(d, at); return;
            case TypeFlags.Double: BitConverter.GetBytes((double)v!).CopyTo(d, at); return;
            case TypeFlags.Enum: WriteValue(b, at, t.UnderlyingType, v); return;
            case TypeFlags.ValueType: case TypeFlags.Nullable:
                foreach (var (f, fv) in ((PStruct)v!).F) WriteValue(b, at + f.Offset.AsInt, f.FieldType, fv);
                return;
            default:
                if (v == null) return;
                b.Relocs.Add((at, PreAddress((PObj)v)));
                return;
        }
    }

    /// <summary>Every static constructor of a module's non-generic types interpreted (no module made): the count that go and the
    /// reason for each that does not, one per line (tests' `preinit-scan`: a way to find the interpreter's own failures).</summary>
    public static IEnumerable<string> PreinitScan(IlContext ctx, Internal.TypeSystem.Ecma.EcmaModule module)
    {
        var mgr = new PreinitManager(ctx, new Il2Native.IL.Reach.ProgramFacts().Substitutions);
        int ok = 0, lazy = 0;
        var lines = new List<string>();
        foreach (var t in module.GetAllTypes())
        {
            if (t is not MetadataType { HasStaticConstructor: true } mt || mt.HasInstantiation) continue;
            var r = mgr.Scan(mt);
            if (r.Ok) ok++; else lazy++;
            lines.Add($"{(r.Ok ? "preinit" : "lazy   ")}\t{mt}\t{r.Why}");
        }
        lines.Insert(0, $"{ok} preinitialized, {lazy} lazy");
        return lines;
    }

    /// <summary>IL2NATIVE_PREINIT_STATS=1: how many static constructors the module needed, and how they went.</summary>
    internal void ReportPreinit()
    {
        if (!s_preinitStats) return;
        int pre = _cctorTypes.Count(t => _preInfo.GetValueOrDefault(t) != null), lazy = _cctorTypes.Count - pre;
        // (the shape the owner may weigh: objects in the data that code can change afterwards, which stay as frozen data if
        // the program drops what they hold: arrays, and classes with a field that is not initonly)
        int arrays = _preObjects.Count(o => o is PArr { E.Length: > 0 }), mutableClasses = _preObjects.Count(o => o is PCls c && c.F.Keys.Any(f => !f.IsInitOnly && Kinds.Counted(f.FieldType)));
        Console.Error.WriteLine($"preinit mutable shapes: {arrays} non-empty arrays, {mutableClasses} objects with a reference field that is not initonly, of {_preObjects.Count}");
        Console.Error.WriteLine($"preinit: {pre} static constructors run at compile time, {lazy} left lazy; {_preObjects.Count} objects and {_preBlocks.Count} blocks of statics in the data");
    }

    /// <summary>In a build that counts its objects (the tests' leak check), where .NET would run the type's constructor: a body
    /// that adds the type's data objects to the live counters, once. The objects of a type the program never reaches never count,
    /// as the ones its constructor would have made. Shipped builds have no such check.</summary>
    internal void PreinitCountTrigger(LowBuilder e, TypeDesc t)
    {
        if (!CountObjects || !_preOwned.TryGetValue(t, out var objs) || objs.Count == 0) return;
        var f = JobFn(_countInit, "count init", t, "count init " + t, new LowSig([], []), () => CountInitFn(t, objs)); // (in a job: at the join)
        e.I32Addr(InitFlag(t)); e.Load(LOp.I32Load); e.I32(-1); e.Op(LOp.I32Ne); e.If(); e.Call(f); e.End();
    }

    /// <summary>The body that counts a preinitialized type's data objects, once (PreinitCountTrigger; not in a job).</summary>
    LowFunction CountInitFn(TypeDesc t, List<PObj> objs)
    {
        if (!_countInit.TryGetValue(t, out var f))
        {
            f = Module.AddFunction("count init " + t, new LowSig([], []));
            _countInit[t] = f;
            var c = new LowBuilder(f);
            var flag = InitFlag(t);
            c.I32Addr(flag); c.Load(LOp.I32Load); c.I32(-1); c.Op(LOp.I32Eq); c.If(); c.Return(); c.End();
            c.I32Addr(flag); c.I32(-1); c.Store(LOp.I32Store);
            _counted ??= NamedStatic("il2native.live", 4, 4);
            _liveTypes ??= NamedStatic("il2native.live_types", 4 * LiveTypeSlots, 4);
            c.I32Addr(_counted); c.I32Addr(_counted); c.Load(LOp.I32Load); c.I32(objs.Count); c.Op(LOp.I32Add); c.Store(LOp.I32Store);
            int addr = c.AddLocal(VK.I32), tid = c.AddLocal(VK.I32);
            var strT = _ctx.GetWellKnownType(WellKnownType.String);
            foreach (var g in objs.GroupBy(o => o switch { PCls pc => (TypeDesc)pc.Type, PArr pa => pa.Type, PBox pb => pb.Type, _ => strT }))
            {
                Constructed(g.Key);
                c.Tid(TypeId(g.Key)); c.Set(tid);
                c.Get(tid); c.I32(LiveTypeSlots - 1); c.Get(tid); c.I32(LiveTypeSlots); c.Op(LOp.I32LtU); c.Select();
                c.I32(2); c.Op(LOp.I32Shl); c.I32Addr(_liveTypes); c.Op(LOp.I32Add); c.Set(addr);
                c.Get(addr); c.Get(addr); c.Load(LOp.I32Load); c.I32(g.Count()); c.Op(LOp.I32Add); c.Store(LOp.I32Store);
            }
        }
        return f;
    }

    /// <summary>The static constructors run at compile time before the jobs (PreMake): each type the engine asked about and each live
    /// constructor's owner, in key order (the objects a type brings into the data are those no earlier type had: the key's order, not the
    /// order lowering asked in).</summary>
    /// <summary>The engine's host (ClosedPath.cs): the compiler the scan's preinit answers were asked of.</summary>
    internal IlCompiler? ScanHost;

    void PreinitAll(IEnumerable<TypeDesc> liveCctorOwners)
    {
        if (PreinitOff) return;
        var types = new List<TypeDesc>();
        // (the types the engine asked about are its host's: a compiler of its own, Dependencies.cs FlowEngine)
        var host = ScanHost ?? this;
        lock (host._preinitSeen) types.AddRange(host._preinitSeen.Keys);
        types.AddRange(liveCctorOwners);
        foreach (var t in types.Distinct().Select(t => (T: t, K: t.ToString()!)).OrderBy(x => x.K, StringComparer.Ordinal).Select(x => x.T).ToList()) Preinit(t);
    }
}
