#nullable enable
using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using Il2Native.IL.Ir;
using Il2Native.IL.Memory;
using Il2Native.IL.Reach;
using Internal.TypeSystem;
using Internal.TypeSystem.Ecma;

namespace Il2Native.IL.Cache;

/// <summary>A method's import as bytes: the facts it read, each
/// with its answer, then what it made: the constant propagation's decisions (<see cref="ImportFacts"/>) and the summary
/// (<see cref="MethodSummary"/>, with its type flow). Type-system entities go through <see cref="SymbolCodec"/>; every
/// collection is written in its enumeration order and read back in that order (a HashSet or a Dictionary with no
/// removal enumerates in insertion order), so equal objects give equal bytes, which verify mode compares.
///
/// Every field of the serialized types is written: <see cref="Covered"/> names them, and ImportCacheChecks fails when
/// one of those types has a field the list does not name (a field added later must be written here, or
/// a cached import would silently lose it). The writer also notes whether the entry names anything outside the
/// framework (<see cref="NamesProgram"/>), which decides its invalidation tier.</summary>
internal sealed class ImportCodec
{
    /// <summary>The format's version (the first byte of every entry): a change of layout takes a new number.</summary>
    public const byte Version = 7;

    readonly SymbolCodec _s;
    readonly Func<ModuleDesc, bool> _isFramework;
    readonly Dictionary<TypeDesc, bool> _fwType = new();

    public ImportCodec(SymbolCodec s, Func<ModuleDesc, bool> isFramework) { _s = s; _isFramework = isFramework; }

    /// <summary>Set by a write when an entity of a non-framework module was written (the entry belongs to the program tier).</summary>
    public bool NamesProgram;
    /// <summary>When not null, each write appends (field, byte offset where it starts): verify mode names the first field
    /// whose bytes differ.</summary>
    public List<(string Field, int Offset)>? Trace;

    /// <summary>The fields written, per serialized type (record properties by their names). ImportCacheChecks compares
    /// these with the types' declared instance fields.</summary>
    public static readonly IReadOnlyDictionary<Type, string[]> Covered = new Dictionary<Type, string[]>
    {
        [typeof(ImportFacts)] = ["BranchTo", "Calls", "Objects", "FormatArgs", "Casts", "Sites", "Receivers", "Devirt"],
        [typeof(MethodSummary)] =
        [
            "Method", "Direct", "ArgMeets", "FieldStores", "Return", "StaticsWritten", "TypeObjects", "FunctionPointers",
            "ArrayElementTypes", "ArrayElementUnknown", "AttributeQueryTargets", "AttributeQueryTypes", "AttributeQueryUnknownTarget",
            "AttributeQueryUnknownType", "MarshalTargets", "MarshalUnknown", "Flow", "Aliased", "AliasedPairs", "RefViews", "Calls", "CallTargets",
            "Slots", "SlotCalls", "Constructs", "Initializes", "Stores", "WildStores", "CallsUnknown", "Intrinsics", "IntrinsicsByAddress",
            "MayThrow", "MayReturn", "ObservesLifetime", "StaticsRead", "Delegates", "DelegateInvokes", "CallsIndirect",
            "_unaddressed", "_throwSite", "_rethrowSite", "_implicitSite", "ReturnsRead", "OutWrites", "ReturnReadPath", "EmitTypes", "ReplacedCalls", "ReplacedSlots",
        ],
        [typeof(Il2Native.IL.Memory.Plan.OutWrite)] = ["Param", "Direct", "Callee", "CalleeParam"],
        [typeof(FlowFacts)] = ["Edges", "Sinks", "NamedTypes", "Makes"],
        [typeof(FlowExpr)] = ["Types", "Locs", "Instances", "BaseOf", "Makes", "Interfaces", "ObjectRefs", "Unknown"],
        [typeof(MethodExpr)] = ["Sources", "Unknown"],
        [typeof(FlowMake)] = ["Def", "Method", "Args", "Site", "Lib"],
        [typeof(FlowSink)] = ["Kind", "Name", "Scope", "Receiver", "Site", "Lib", "Arity", "At"],
        [typeof(FlowLoc)] = ["Owner", "Slot"],
        [typeof(Val)] = ["State", "V", "Hi", "Type", "Obj"],
        [typeof(MemKey)] = ["Kind", "Target", "Index"],
    };

    // ------------------------------------------------------------------ reads

    /// <summary>The reads, in order: kind, key, index, answer.</summary>
    public void WriteReads(ref CacheWriter w, List<(char Kind, object Key, int Index, string Answer)> reads)
    {
        Mark(ref w, "reads");
        w.Count(reads.Count);
        foreach (var (kind, key, index, answer) in reads)
        {
            w.U32(kind); Obj(ref w, key); w.S32(index);
            if (answer.Length <= LongAnswer && !IsHashed(answer)) { w.Byte(AText); w.String(answer); }
            else { w.Byte(AHash); w.Raw(HashBytes(answer)); }
        }
    }

    /// <summary>An answer longer than this is stored as its hash (a slot's implementations or a class's constructed types as
    /// text run to thousands of names, and an import reads several: as text they made a large program's entries 25 KB each).</summary>
    public const int LongAnswer = 48;
    const byte AText = 0, AHash = 1;
    const char HashMark = '\u0001';

    /// <summary>A long answer read back: a mark and the hash's 32 hex digits; <see cref="AnswerMatches"/> compares a fresh answer
    /// with it by hashing the fresh one.</summary>
    static bool IsHashed(string a) => a.Length == 33 && a[0] == HashMark;

    static readonly ConditionalWeakTable<string, string> s_hashed = new();

    /// <summary>The 128-bit hash of an answer as its stored form (remembered per string: the facts' long answers are made once
    /// per round and shared by every import that reads them).</summary>
    static string Hashed(string answer)
    {
        if (IsHashed(answer)) return answer;
        if (s_hashed.TryGetValue(answer, out var h)) return h;
        var bytes = System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(answer));
        h = HashMark + Convert.ToHexString(bytes, 0, 16);
        return s_hashed.GetValue(answer, _ => h);
    }

    static byte[] HashBytes(string answer) => Convert.FromHexString(Hashed(answer).AsSpan(1));

    /// <summary>Whether a fresh answer is the recorded one: equal text, or for a long answer stored as its hash, the same hash.</summary>
    public static bool AnswerMatches(string recorded, string fresh) =>
        IsHashed(recorded) ? fresh.Length > LongAnswer && Hashed(fresh) == recorded : recorded == fresh;

    public List<(char Kind, object Key, int Index, string Answer)> ReadReads(ref CacheReader r)
    {
        int n = r.Count(4);
        var l = new List<(char, object, int, string)>(n);
        for (int i = 0; i < n; i++)
        {
            uint k = r.U32();
            if (k > char.MaxValue) throw new CacheFormatException($"read kind {k}");
            var key = ReadObj(ref r) ?? throw new CacheFormatException("null read key");
            int index = r.S32();
            string answer = r.Byte() switch
            {
                AText => r.StringNotNull(),
                AHash => HashMark + Convert.ToHexString(r.Raw(16)),
                var b => throw new CacheFormatException($"answer tag {b}"),
            };
            l.Add(((char)k, key, index, answer));
        }
        return l;
    }

    // ------------------------------------------------------------------ the import's result

    public void WriteResult(ref CacheWriter w, ImportFacts? facts, MethodSummary s)
    {
        Mark(ref w, "ImportFacts");
        w.Bool(facts != null);
        if (facts != null)
        {
            Mark(ref w, "ImportFacts.BranchTo");
            w.Count(facts.BranchTo.Count);
            foreach (var (k, v) in facts.BranchTo) { w.S32(k); w.S32(v); }
            Mark(ref w, "ImportFacts.Calls");
            w.Count(facts.Calls.Count);
            foreach (var (k, (kind, v)) in facts.Calls) { w.S32(k); w.Byte((byte)kind); w.S64(v); }
            Mark(ref w, "ImportFacts.Objects");
            w.Count(facts.Objects.Count);
            foreach (var (k, o) in facts.Objects) { w.S32(k); Obj(ref w, o); }
            Mark(ref w, "ImportFacts.FormatArgs");
            w.Count(facts.FormatArgs.Count);
            foreach (var (k, vs) in facts.FormatArgs) { w.S32(k); w.Count(vs.Length); foreach (var v in vs) V(ref w, v); }
            Mark(ref w, "ImportFacts.Casts");
            w.Count(facts.Casts.Count);
            foreach (var k in facts.Casts) w.S32(k);
            Mark(ref w, "ImportFacts.Sites");
            w.Count(facts.Sites.Count);
            foreach (var (slot, args) in facts.Sites) { M(ref w, slot); w.Count(args.Length); foreach (var v in args) V(ref w, v); }
            Mark(ref w, "ImportFacts.Receivers");
            w.Count(facts.Receivers.Count);
            foreach (var (m, v) in facts.Receivers) { M(ref w, m); V(ref w, v); }
            Mark(ref w, "ImportFacts.Devirt");
            w.Count(facts.Devirt.Count);
            foreach (var (k, m) in facts.Devirt) { w.S32(k); M(ref w, m); }
        }
        Summary(ref w, s);
    }

    public (ImportFacts? Facts, MethodSummary Summary) ReadResult(ref CacheReader r)
    {
        ImportFacts? facts = null;
        if (r.Bool())
        {
            facts = new ImportFacts();
            for (int i = 0, n = r.Count(2); i < n; i++) facts.BranchTo.Add(r.S32(), r.S32());
            for (int i = 0, n = r.Count(3); i < n; i++) { int k = r.S32(); var kind = (VK)r.Byte(); facts.Calls.Add(k, (kind, r.S64())); }
            for (int i = 0, n = r.Count(2); i < n; i++) { int k = r.S32(); facts.Objects.Add(k, ReadObj(ref r) ?? throw new CacheFormatException("null object")); }
            for (int i = 0, n = r.Count(2); i < n; i++) { int k = r.S32(); facts.FormatArgs.Add(k, ReadVals(ref r)); }
            for (int i = 0, n = r.Count(1); i < n; i++) facts.Casts.Add(r.S32());
            for (int i = 0, n = r.Count(2); i < n; i++) { var slot = _s.ReadMethod(ref r); facts.Sites.Add((slot, ReadVals(ref r))); }
            for (int i = 0, n = r.Count(2); i < n; i++) { var m = _s.ReadMethod(ref r); facts.Receivers.Add((m, ReadV(ref r))); }
            for (int i = 0, n = r.Count(2); i < n; i++) { int k = r.S32(); facts.Devirt.Add(k, _s.ReadMethod(ref r)); }
        }
        return (facts, ReadSummary(ref r));
    }

    void Summary(ref CacheWriter w, MethodSummary s)
    {
        Mark(ref w, "MethodSummary.Method"); M(ref w, s.Method);
        Mark(ref w, "MethodSummary.Direct"); Methods(ref w, s.Direct);
        Mark(ref w, "MethodSummary.ArgMeets");
        w.Count(s.ArgMeets.Count);
        foreach (var (callee, args) in s.ArgMeets) { M(ref w, callee); w.Count(args.Length); foreach (var a in args) V(ref w, a); }
        Mark(ref w, "MethodSummary.FieldStores");
        w.Count(s.FieldStores.Count);
        foreach (var (f, v, address) in s.FieldStores) { F(ref w, f); V(ref w, v); w.Bool(address); }
        Mark(ref w, "MethodSummary.Return");
        w.Bool(s.Return.HasValue); if (s.Return is { } ret) V(ref w, ret);
        Mark(ref w, "MethodSummary.StaticsWritten"); Fields(ref w, s.StaticsWritten);
        Mark(ref w, "MethodSummary.TypeObjects"); Types(ref w, s.TypeObjects);
        Mark(ref w, "MethodSummary.FunctionPointers"); Methods(ref w, s.FunctionPointers);
        Mark(ref w, "MethodSummary.ArrayElementTypes"); Types(ref w, s.ArrayElementTypes);
        Mark(ref w, "MethodSummary.ArrayElementUnknown"); w.Bool(s.ArrayElementUnknown);
        Mark(ref w, "MethodSummary.AttributeQueryTargets"); Types(ref w, s.AttributeQueryTargets);
        Mark(ref w, "MethodSummary.AttributeQueryTypes"); Types(ref w, s.AttributeQueryTypes);
        Mark(ref w, "MethodSummary.AttributeQueryUnknownTarget"); w.Bool(s.AttributeQueryUnknownTarget);
        Mark(ref w, "MethodSummary.AttributeQueryUnknownType"); w.Bool(s.AttributeQueryUnknownType);
        Mark(ref w, "MethodSummary.MarshalTargets"); Types(ref w, s.MarshalTargets);
        Mark(ref w, "MethodSummary.MarshalUnknown"); w.Bool(s.MarshalUnknown);
        Mark(ref w, "MethodSummary.Flow");
        w.Bool(s.Flow != null);
        if (s.Flow != null) new FlowWriter(this).Facts(ref w, s.Flow);
        Mark(ref w, "MethodSummary.Aliased"); Types(ref w, s.Aliased);
        Mark(ref w, "MethodSummary.AliasedPairs");
        w.Count(s.AliasedPairs.Count);
        foreach (var (from, to) in s.AliasedPairs) { T(ref w, from); T(ref w, to); }
        Mark(ref w, "MethodSummary.RefViews"); Types(ref w, s.RefViews);
        Mark(ref w, "MethodSummary.Calls"); Methods(ref w, s.Calls);
        Mark(ref w, "MethodSummary.CallTargets"); Methods(ref w, s.CallTargets);
        Mark(ref w, "MethodSummary.Slots"); Methods(ref w, s.Slots);
        Mark(ref w, "MethodSummary.SlotCalls");
        w.Count(s.SlotCalls.Count);
        foreach (var (slot, recv, node) in s.SlotCalls) { M(ref w, slot); TN(ref w, recv); w.S32(node); }
        Mark(ref w, "MethodSummary.Constructs"); Types(ref w, s.Constructs);
        Mark(ref w, "MethodSummary.Initializes"); Types(ref w, s.Initializes);
        Mark(ref w, "MethodSummary.Stores");
        w.Count(s.Stores.Count);
        foreach (var k in s.Stores) Key(ref w, k);
        Mark(ref w, "MethodSummary.WildStores"); w.Bool(s.WildStores);
        Mark(ref w, "MethodSummary.CallsUnknown"); w.Bool(s.CallsUnknown);
        Mark(ref w, "MethodSummary.Intrinsics"); Methods(ref w, s.Intrinsics);
        Mark(ref w, "MethodSummary.IntrinsicsByAddress"); Methods(ref w, s.IntrinsicsByAddress);
        Mark(ref w, "MethodSummary.MayThrow"); w.Bool(s.MayThrow);
        Mark(ref w, "MethodSummary.MayReturn"); w.Bool(s.MayReturn);
        Mark(ref w, "MethodSummary.ObservesLifetime"); w.Bool(s.ObservesLifetime);
        Mark(ref w, "MethodSummary.StaticsRead"); Fields(ref w, s.StaticsRead);
        Mark(ref w, "MethodSummary.Delegates");
        w.Count(s.Delegates.Count);
        foreach (var (del, target, node, targetNode, targetType) in s.Delegates) { T(ref w, del); M(ref w, target); w.S32(node); w.S32(targetNode); TN(ref w, targetType); }
        Mark(ref w, "MethodSummary.DelegateInvokes"); Types(ref w, s.DelegateInvokes);
        Mark(ref w, "MethodSummary.CallsIndirect"); w.Bool(s.CallsIndirect);
        Mark(ref w, "MethodSummary._unaddressed"); Methods(ref w, Unaddressed(s));
        Mark(ref w, "MethodSummary._throwSite"); w.Bool(ThrowSite(s)); w.Bool(RethrowSite(s)); w.Bool(ImplicitSite(s));
        Mark(ref w, "MethodSummary.ReturnsRead"); w.Bool(s.ReturnsRead);
        Mark(ref w, "MethodSummary.OutWrites");
        w.Bool(s.OutWrites != null);
        if (s.OutWrites != null)
        {
            w.Count(s.OutWrites.Count);
            foreach (var o in s.OutWrites) { w.S32(o.Param); w.Bool(o.Direct); MN(ref w, o.Callee); w.S32(o.CalleeParam); }
        }
        Mark(ref w, "MethodSummary.ReturnReadPath");
        w.Bool(s.ReturnReadPath != null);
        if (s.ReturnReadPath is { } rp)
        {
            w.S32(rp.Arg);
            w.Count(rp.Steps.Length); foreach (var f in rp.Steps) F(ref w, f);
            w.Count(rp.Via.Length); foreach (var v in rp.Via) M(ref w, v);
        }
        Mark(ref w, "MethodSummary.EmitTypes"); Types(ref w, s.EmitTypes);
        Mark(ref w, "MethodSummary.ReplacedCalls"); Methods(ref w, s.ReplacedCalls);
        Mark(ref w, "MethodSummary.ReplacedSlots"); Methods(ref w, s.ReplacedSlots);
        Mark(ref w, "end");
    }

    MethodSummary ReadSummary(ref CacheReader r)
    {
        var s = new MethodSummary(_s.ReadMethod(ref r));
        ReadMethods(ref r, s.Direct);
        for (int i = 0, n = r.Count(2); i < n; i++)
        {
            var callee = _s.ReadMethod(ref r);
            var args = new Val[r.Count(4)];
            for (int j = 0; j < args.Length; j++) args[j] = ReadV(ref r);
            s.ArgMeets.Add((callee, args));
        }
        for (int i = 0, n = r.Count(6); i < n; i++) s.FieldStores.Add((_s.ReadField(ref r), ReadV(ref r), r.Bool()));
        s.Return = r.Bool() ? ReadV(ref r) : null;
        ReadFields(ref r, s.StaticsWritten);
        ReadTypes(ref r, s.TypeObjects);
        ReadMethods(ref r, s.FunctionPointers);
        ReadTypes(ref r, s.ArrayElementTypes);
        s.ArrayElementUnknown = r.Bool();
        ReadTypes(ref r, s.AttributeQueryTargets);
        ReadTypes(ref r, s.AttributeQueryTypes);
        s.AttributeQueryUnknownTarget = r.Bool();
        s.AttributeQueryUnknownType = r.Bool();
        ReadTypes(ref r, s.MarshalTargets);
        s.MarshalUnknown = r.Bool();
        s.Flow = r.Bool() ? new FlowReader(this).Facts(ref r) : null;
        ReadTypes(ref r, s.Aliased);
        for (int i = 0, n = r.Count(2); i < n; i++) s.AliasedPairs.Add((_s.ReadType(ref r), _s.ReadType(ref r)));
        ReadTypes(ref r, s.RefViews);
        ReadMethods(ref r, s.Calls);
        ReadMethods(ref r, s.CallTargets);
        ReadMethods(ref r, s.Slots);
        for (int i = 0, n = r.Count(3); i < n; i++) s.SlotCalls.Add((_s.ReadMethod(ref r), _s.ReadNullableType(ref r), r.S32()));
        ReadTypes(ref r, s.Constructs);
        ReadTypes(ref r, s.Initializes);
        for (int i = 0, n = r.Count(2); i < n; i++) s.Stores.Add(ReadKey(ref r));
        s.WildStores = r.Bool();
        s.CallsUnknown = r.Bool();
        ReadMethods(ref r, s.Intrinsics);
        ReadMethods(ref r, s.IntrinsicsByAddress);
        s.MayThrow = r.Bool();
        s.MayReturn = r.Bool();
        s.ObservesLifetime = r.Bool();
        ReadFields(ref r, s.StaticsRead);
        for (int i = 0, n = r.Count(5); i < n; i++) s.Delegates.Add((_s.ReadType(ref r), _s.ReadMethod(ref r), r.S32(), r.S32(), _s.ReadNullableType(ref r)));
        ReadTypes(ref r, s.DelegateInvokes);
        s.CallsIndirect = r.Bool();
        ReadMethods(ref r, Unaddressed(s));
        ThrowSite(s) = r.Bool(); RethrowSite(s) = r.Bool(); ImplicitSite(s) = r.Bool();
        s.ReturnsRead = r.Bool();
        if (r.Bool())
        {
            var outs = new List<Il2Native.IL.Memory.Plan.OutWrite>();
            for (int i = 0, n = r.Count(4); i < n; i++) outs.Add(new(r.S32(), r.Bool(), _s.ReadNullableMethod(ref r), r.S32()));
            s.OutWrites = outs;
        }
        if (r.Bool())
        {
            int arg = r.S32();
            var steps = new FieldDesc[r.Count(1)];
            for (int i = 0; i < steps.Length; i++) steps[i] = _s.ReadField(ref r);
            var via = new MethodDesc[r.Count(1)];
            for (int i = 0; i < via.Length; i++) via[i] = _s.ReadMethod(ref r);
            s.ReturnReadPath = (arg, steps, via);
        }
        ReadTypes(ref r, s.EmitTypes);
        ReadMethods(ref r, s.ReplacedCalls);
        ReadMethods(ref r, s.ReplacedSlots);
        return s;
    }

    /// <summary>The intrinsics some call of which passes an address the summary cannot name (private; read again if the
    /// summary's edges were ever extended).</summary>
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_unaddressed")]
    static extern ref HashSet<MethodDesc> Unaddressed(MethodSummary s);
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_throwSite")]
    static extern ref bool ThrowSite(MethodSummary s);
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_rethrowSite")]
    static extern ref bool RethrowSite(MethodSummary s);
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_implicitSite")]
    static extern ref bool ImplicitSite(MethodSummary s);

    // ------------------------------------------------------------------ values

    [UnsafeAccessor(UnsafeAccessorKind.Constructor)]
    static extern Val NewVal(Val.S s, long v, TypeDesc? t, long hi, object? obj);

    void V(ref CacheWriter w, Val v) { w.Byte((byte)v.State); w.S64(v.V); w.S64(v.Hi); TN(ref w, v.Type); Obj(ref w, v.Obj); }

    Val[] ReadVals(ref CacheReader r)
    {
        var vs = new Val[r.Count(4)];
        for (int j = 0; j < vs.Length; j++) vs[j] = ReadV(ref r);
        return vs;
    }

    Val ReadV(ref CacheReader r)
    {
        byte st = r.Byte();
        if (st > (byte)Val.S.Range) throw new CacheFormatException($"value state {st}");
        long v = r.S64(), hi = r.S64();
        var t = _s.ReadNullableType(ref r);
        // (the private constructor: a value read back is the value written, whatever the switches' factories would make)
        return NewVal((Val.S)st, v, t, hi, ReadObj(ref r));
    }

    void Key(ref CacheWriter w, MemKey k) { w.Byte((byte)k.Kind); Obj(ref w, k.Target); w.S32(k.Index); }

    MemKey ReadKey(ref CacheReader r)
    {
        byte kind = r.Byte();
        if (kind > (byte)KeyKind.Private) throw new CacheFormatException($"key kind {kind}");
        return new MemKey((KeyKind)kind, ReadObj(ref r), r.S32());
    }

    const byte ONull = 0, OType = 1, OMethod = 2, OField = 3, OString = 4;

    /// <summary>An object that is a type, a method, a field, a string or null (read keys, ImportFacts.Objects, Val.Obj,
    /// MemKey.Target, FlowLoc.Owner).</summary>
    void Obj(ref CacheWriter w, object? o)
    {
        switch (o)
        {
            case null: w.Byte(ONull); break;
            case TypeDesc t: w.Byte(OType); T(ref w, t); break;
            case MethodDesc m: w.Byte(OMethod); M(ref w, m); break;
            case FieldDesc f: w.Byte(OField); F(ref w, f); break;
            case string s: w.Byte(OString); w.String(s); break;
            default: throw new CacheUnsupportedException($"object {o} ({o.GetType().Name}) has no stable form");
        }
    }

    object? ReadObj(ref CacheReader r) => r.Byte() switch
    {
        ONull => null,
        OType => _s.ReadType(ref r),
        OMethod => _s.ReadMethod(ref r),
        OField => _s.ReadField(ref r),
        OString => r.StringNotNull(),
        var b => throw new CacheFormatException($"object tag {b}"),
    };

    // ------------------------------------------------------------------ entities (noting the program's)

    void T(ref CacheWriter w, TypeDesc t) { if (!NamesProgram && !FwType(t)) NamesProgram = true; _s.Write(ref w, t); }
    void TN(ref CacheWriter w, TypeDesc? t) { if (t == null) w.Byte(0); else T(ref w, t); }
    void M(ref CacheWriter w, MethodDesc m) { if (!NamesProgram && !FwMethod(m)) NamesProgram = true; _s.Write(ref w, m); }
    void MN(ref CacheWriter w, MethodDesc? m) { if (m == null) w.Byte(0); else M(ref w, m); }
    void F(ref CacheWriter w, FieldDesc f) { if (!NamesProgram && !FwType(f.OwningType)) NamesProgram = true; _s.Write(ref w, f); }

    void Types(ref CacheWriter w, ICollection<TypeDesc> l) { w.Count(l.Count); foreach (var t in l) T(ref w, t); }
    void Methods(ref CacheWriter w, ICollection<MethodDesc> l) { w.Count(l.Count); foreach (var m in l) M(ref w, m); }
    void Fields(ref CacheWriter w, ICollection<FieldDesc> l) { w.Count(l.Count); foreach (var f in l) F(ref w, f); }
    void ReadTypes(ref CacheReader r, ICollection<TypeDesc> into) { for (int i = 0, n = r.Count(1); i < n; i++) into.Add(_s.ReadType(ref r)); }
    void ReadMethods(ref CacheReader r, ICollection<MethodDesc> into) { for (int i = 0, n = r.Count(1); i < n; i++) into.Add(_s.ReadMethod(ref r)); }
    void ReadFields(ref CacheReader r, ICollection<FieldDesc> into) { for (int i = 0, n = r.Count(1); i < n; i++) into.Add(_s.ReadField(ref r)); }

    bool FwMethod(MethodDesc m)
    {
        if (m is Il2Native.IL.Lower.ReflectionThunk rt) return rt.Field != null ? FwType(rt.Field.OwningType) && FwType(rt.Field.FieldType) : FwMethod(rt.Ctor!);
        if (!FwType(m.OwningType)) return false;
        foreach (var a in m.Instantiation) if (!FwType(a)) return false;
        return m.GetTypicalMethodDefinition() is not EcmaMethod em || _isFramework(em.Module);
    }

    bool FwType(TypeDesc t)
    {
        if (_fwType.TryGetValue(t, out var b)) return b;
        b = t switch
        {
            EcmaType e => _isFramework(e.Module),
            InstantiatedType it => FwType(it.GetTypeDefinition()) && FwAll(it.Instantiation),
            ParameterizedType p => FwType(p.ParameterType),
            FunctionPointerType fp => FwSig(fp.Signature),
            EcmaGenericParameter gp => _isFramework(gp.Module),
            RuntimeDeterminedType rd => FwType(rd.CanonicalType) && FwType(rd.RuntimeDeterminedDetailsType),
            _ => true,
        };
        return _fwType[t] = b;
    }

    bool FwAll(Instantiation inst) { foreach (var a in inst) if (!FwType(a)) return false; return true; }

    bool FwSig(MethodSignature s)
    {
        if (!FwType(s.ReturnType)) return false;
        for (int i = 0; i < s.Length; i++) if (!FwType(s[i])) return false;
        return true;
    }

    void Mark(ref CacheWriter w, string field) => Trace?.Add((field, w.Length));

    /// <summary>The field the first differing byte of two encodings falls in (by the trace of the first), or null when
    /// the encodings are the same.</summary>
    public static string? FirstDifference(ReadOnlySpan<byte> a, ReadOnlySpan<byte> b, List<(string Field, int Offset)> trace)
    {
        int n = Math.Min(a.Length, b.Length), i = 0;
        while (i < n && a[i] == b[i]) i++;
        if (i == n && a.Length == b.Length) return null;
        string field = "header";
        foreach (var (f, off) in trace) { if (off > i) break; field = f; }
        return $"{field} (byte {i} of {a.Length} / {b.Length})";
    }

    // ------------------------------------------------------------------ type flow (a graph: shared nodes by back reference)

    const byte XUnknown = 0, XBack = 1, XNew = 2;

    sealed class FlowWriter(ImportCodec c)
    {
        readonly Dictionary<object, int> _seen = new(ReferenceEqualityComparer.Instance);
        readonly HashSet<object> _open = new(ReferenceEqualityComparer.Instance);

        public void Facts(ref CacheWriter w, FlowFacts f)
        {
            w.Count(f.Edges.Count);
            foreach (var (dst, src, caller) in f.Edges) { Loc(ref w, dst); Expr(ref w, src); c.M(ref w, caller); }
            w.Count(f.Sinks.Count);
            foreach (var s in f.Sinks)
            {
                w.Byte((byte)s.Kind); w.String(s.Name); w.S32(s.Scope); Expr(ref w, s.Receiver); w.String(s.Site); w.Bool(s.Lib); w.S32(s.Arity); c.MN(ref w, s.At);
            }
            c.Types(ref w, f.NamedTypes);
            w.Count(f.Makes.Count);
            foreach (var m in f.Makes) Make(ref w, m);
        }

        void Loc(ref CacheWriter w, FlowLoc l) { c.Obj(ref w, l.Owner); w.S32(l.Slot); }

        bool Back(ref CacheWriter w, object o)
        {
            if (!_seen.TryGetValue(o, out int id)) return false;
            w.Byte(XBack); w.Count(id);
            return true;
        }

        void ExprN(ref CacheWriter w, FlowExpr? e) { w.Bool(e != null); if (e != null) Expr(ref w, e); }

        void Expr(ref CacheWriter w, FlowExpr e)
        {
            if (ReferenceEquals(e, FlowExpr.UnknownExpr)) { w.Byte(XUnknown); return; }
            if (Back(ref w, e)) return;
            w.Byte(XNew); _seen[e] = _seen.Count;
            c.Types(ref w, e.Types);
            w.Count(e.Locs.Count); foreach (var l in e.Locs) Loc(ref w, l);
            c.Types(ref w, e.Instances);
            w.Count(e.BaseOf.Count); foreach (var b in e.BaseOf) Expr(ref w, b);
            w.Count(e.Makes.Count); foreach (var m in e.Makes) Make(ref w, m);
            w.Count(e.Interfaces.Count); foreach (var (recv, name) in e.Interfaces) { Expr(ref w, recv); w.String(name); }
            w.Count(e.ObjectRefs.Count);
            foreach (var (caller, node) in e.ObjectRefs) { c.M(ref w, caller); w.S32(node.Id); c.TN(ref w, node.Type); }
            w.Bool(e.Unknown);
        }

        void Method(ref CacheWriter w, MethodExpr? m)
        {
            if (m == null) { w.Byte(XUnknown); return; }
            if (Back(ref w, m)) return;
            w.Byte(XNew); _seen[m] = _seen.Count;
            w.Count(m.Sources.Count);
            foreach (var (recv, name, scope) in m.Sources) { Expr(ref w, recv); w.String(name); w.S32(scope); }
            w.Bool(m.Unknown);
        }

        void Make(ref CacheWriter w, FlowMake m)
        {
            if (_open.Contains(m)) throw new CacheUnsupportedException("a MakeGenericType flow that contains itself");
            if (Back(ref w, m)) return;
            w.Byte(XNew);
            _open.Add(m);
            ExprN(ref w, m.Def);
            Method(ref w, m.Method);
            w.Bool(m.Args != null);
            if (m.Args != null) { w.Count(m.Args.Length); foreach (var a in m.Args) Expr(ref w, a); }
            w.String(m.Site); w.Bool(m.Lib);
            _open.Remove(m);
            // (numbered once complete: a FlowMake is made from its parts, so a reader assigns its number after them too)
            _seen[m] = _seen.Count;
        }
    }

    sealed class FlowReader(ImportCodec c)
    {
        readonly List<object> _objs = [];
        readonly Dictionary<int, Node> _nodes = new();

        public FlowFacts Facts(ref CacheReader r)
        {
            var f = new FlowFacts();
            for (int i = 0, n = r.Count(3); i < n; i++) { var dst = Loc(ref r); var src = Expr(ref r); f.Edges.Add((dst, src, c._s.ReadMethod(ref r))); }
            for (int i = 0, n = r.Count(6); i < n; i++)
            {
                byte k = r.Byte();
                if (k > (byte)QKind.Array) throw new CacheFormatException($"query kind {k}");
                var name = r.String(); int scope = r.S32(); var recv = Expr(ref r); var site = r.StringNotNull(); bool lib = r.Bool(); int arity = r.S32();
                f.Sinks.Add(new FlowSink((QKind)k, name, scope, recv, site, lib, arity, c._s.ReadNullableMethod(ref r)));
            }
            c.ReadTypes(ref r, f.NamedTypes);
            for (int i = 0, n = r.Count(1); i < n; i++) f.Makes.Add(Make(ref r));
            return f;
        }

        FlowLoc Loc(ref CacheReader r) => new(c.ReadObj(ref r) ?? throw new CacheFormatException("null flow owner"), r.S32());

        T Back<T>(ref CacheReader r) where T : class
        {
            int id = r.Count();
            if (id >= _objs.Count || _objs[id] is not T t) throw new CacheFormatException($"flow back reference {id}");
            return t;
        }

        FlowExpr Expr(ref CacheReader r)
        {
            switch (r.Byte())
            {
                case XUnknown: return FlowExpr.UnknownExpr;
                case XBack: return Back<FlowExpr>(ref r);
                case XNew: break;
                case var b: throw new CacheFormatException($"flow tag {b}");
            }
            var e = new FlowExpr();
            _objs.Add(e);
            c.ReadTypes(ref r, e.Types);
            for (int i = 0, n = r.Count(2); i < n; i++) e.Locs.Add(Loc(ref r));
            c.ReadTypes(ref r, e.Instances);
            for (int i = 0, n = r.Count(1); i < n; i++) e.BaseOf.Add(Expr(ref r));
            for (int i = 0, n = r.Count(1); i < n; i++) e.Makes.Add(Make(ref r));
            for (int i = 0, n = r.Count(2); i < n; i++) { var recv = Expr(ref r); e.Interfaces.Add((recv, r.String())); }
            for (int i = 0, n = r.Count(3); i < n; i++) { var caller = c._s.ReadMethod(ref r); int id = r.S32(); e.ObjectRefs.Add((caller, NodeOf(id, c._s.ReadNullableType(ref r)))); }
            e.Unknown = r.Bool();
            return e;
        }

        /// <summary>A node of the import's body as the type flow names it: only its id and its type are read after the import
        /// (TypeFlow's ObjectRefs, ProgramSolution.ExactTypes by id). Made without its constructor: a node's constructor takes
        /// a number of the hash sequence (HashSeq), and a cached import must not move the numbers of the nodes made after it.</summary>
        Node NodeOf(int id, TypeDesc? type)
        {
            if (_nodes.TryGetValue(id, out var n) && n.Type == type) return n;
            n = (Node)RuntimeHelpers.GetUninitializedObject(typeof(Node));
            n.Id = id; n.Type = type; n.A = [];
            return _nodes[id] = n;
        }

        MethodExpr? Method(ref CacheReader r)
        {
            switch (r.Byte())
            {
                case XUnknown: return null;
                case XBack: return Back<MethodExpr>(ref r);
                case XNew: break;
                case var b: throw new CacheFormatException($"flow tag {b}");
            }
            var m = new MethodExpr();
            _objs.Add(m);
            for (int i = 0, n = r.Count(3); i < n; i++) { var recv = Expr(ref r); var name = r.String(); m.Sources.Add((recv, name, r.S32())); }
            m.Unknown = r.Bool();
            return m;
        }

        FlowMake Make(ref CacheReader r)
        {
            switch (r.Byte())
            {
                case XBack: return Back<FlowMake>(ref r);
                case XNew: break;
                case var b: throw new CacheFormatException($"flow tag {b}");
            }
            var def = r.Bool() ? Expr(ref r) : null;
            var method = Method(ref r);
            FlowExpr[]? args = null;
            if (r.Bool()) { args = new FlowExpr[r.Count(1)]; for (int i = 0; i < args.Length; i++) args[i] = Expr(ref r); }
            var site = r.StringNotNull(); bool lib = r.Bool();
            var m = new FlowMake(def, method, args, site, lib);
            _objs.Add(m);
            return m;
        }
    }
}
