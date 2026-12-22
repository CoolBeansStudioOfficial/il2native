#nullable enable
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using Il2Native.IL.Lower;
using Internal.TypeSystem;
using Internal.TypeSystem.Ecma;

namespace Il2Native.IL.Cache;

/// <summary>The invalidation tier of a cached computation: keyed by the framework's content
/// hash, or by the program's.</summary>
public enum Tier : byte { Framework, Program }

/// <summary>A type-system entity as bytes that mean the same in another compile of the same inputs:
/// module MVID + metadata row for definitions; the definition plus encoded instantiation
/// for instances; a tag plus stable parts for compiler-made methods (ArrayMethod, reflection thunks). An entity with no
/// stable form throws <see cref="CacheUnsupportedException"/> when written; bytes that name nothing in this compile
/// throw <see cref="CacheFormatException"/> when read. Thread-safe (parallel lowering writes from several threads).</summary>
public sealed class SymbolCodec
{
    readonly Il2Native.IL.Types.IlContext _ctx;
    readonly ConcurrentDictionary<EcmaModule, Guid> _mvidOf = new();
    readonly ConcurrentDictionary<Guid, EcmaModule> _moduleOf = new();
    readonly ConcurrentDictionary<TypeDesc, bool> _frameworkType = new();
    Dictionary<Guid, string>? _nameOfMvid;
    string? _frameworkDir;

    readonly ReflectionThunk.Table _reflectionThunks;

    public SymbolCodec(Il2Native.IL.Types.IlContext ctx) : this(ctx, new()) { }

    internal SymbolCodec(Il2Native.IL.Types.IlContext ctx, ReflectionThunk.Table reflectionThunks)
    {
        _ctx = ctx;
        _reflectionThunks = reflectionThunks;
    }

    /// <summary>Which modules are the framework's (default: those in the system module's directory).</summary>
    public Func<EcmaModule, bool>? IsFrameworkModule { get; init; }

    /// <summary>Whether reading a module this compile has not loaded loads it (on by default). Off, such a module reads as
    /// a <see cref="CacheFormatException"/>: loading a module changes the compile (ImportCache: a stored entry another
    /// program wrote must not load that program's modules into this one).</summary>
    public bool LoadsModules { get; init; } = true;

    // tags (part of the format: never renumber; a new kind takes a new number)
    const byte TDef = 1, TInst = 2, TSzArray = 3, TMdArray = 4, TPointer = 5, TByRef = 6, TFnPtr = 7, TCanon = 8,
        TUniversalCanon = 9, TGenericParam = 10, TTypeVar = 11, TMethodVar = 12, TRuntimeDetermined = 13;
    const byte MDef = 1, MForInstType = 2, MInst = 3, MArray = 4, MReflectionThunk = 5;
    const byte FDef = 1, FForInstType = 2;

    // ---- writing

    public void Write(ref CacheWriter w, TypeDesc t)
    {
        switch (t)
        {
            case EcmaType e: w.Byte(TDef); Module(ref w, e.Module); w.Count(MetadataTokens.GetRowNumber(e.Handle)); break;
            case InstantiatedType it:
                w.Byte(TInst); Write(ref w, it.GetTypeDefinition()); Instantiation(ref w, it.Instantiation); break;
            case ArrayType at when at.IsSzArray: w.Byte(TSzArray); Write(ref w, at.ElementType); break;
            case ArrayType at: w.Byte(TMdArray); w.Count(at.Rank); Write(ref w, at.ElementType); break;
            case PointerType pt: w.Byte(TPointer); Write(ref w, pt.ParameterType); break;
            case ByRefType bt: w.Byte(TByRef); Write(ref w, bt.ParameterType); break;
            case FunctionPointerType fp: w.Byte(TFnPtr); Signature(ref w, fp.Signature); break;
            case CanonBaseType c when ReferenceEquals(c, _ctx.CanonType): w.Byte(TCanon); break;
            case CanonBaseType c when ReferenceEquals(c, _ctx.UniversalCanonType): w.Byte(TUniversalCanon); break;
            case EcmaGenericParameter gp: w.Byte(TGenericParam); Module(ref w, gp.Module); w.Count(MetadataTokens.GetRowNumber(gp.Handle)); break;
            case SignatureTypeVariable v: w.Byte(TTypeVar); w.Count(v.Index); break;
            case SignatureMethodVariable v: w.Byte(TMethodVar); w.Count(v.Index); break;
            case RuntimeDeterminedType rd: w.Byte(TRuntimeDetermined); Write(ref w, rd.CanonicalType); Write(ref w, rd.RuntimeDeterminedDetailsType); break;
            default: throw new CacheUnsupportedException($"type {t} ({t.GetType().Name}) has no stable form");
        }
    }

    public void Write(ref CacheWriter w, MethodDesc m)
    {
        switch (m)
        {
            case EcmaMethod e: w.Byte(MDef); Module(ref w, e.Module); w.Count(MetadataTokens.GetRowNumber(e.Handle)); break;
            case MethodForInstantiatedType mi:
                w.Byte(MForInstType); Write(ref w, mi.OwningType); Write(ref w, mi.GetTypicalMethodDefinition()); break;
            case InstantiatedMethod im:
                w.Byte(MInst); Write(ref w, im.GetMethodDefinition()); Instantiation(ref w, im.Instantiation); break;
            case ArrayMethod am: w.Byte(MArray); Write(ref w, am.OwningType); w.Byte((byte)am.Kind); break;
            case ReflectionThunk rt:
                w.Byte(MReflectionThunk); w.Byte((byte)rt.What);
                if (rt.Field != null) Write(ref w, rt.Field); else Write(ref w, rt.Ctor!);
                break;
            default: throw new CacheUnsupportedException($"method {m} ({m.GetType().Name}) has no stable form");
        }
    }

    public void Write(ref CacheWriter w, FieldDesc f)
    {
        switch (f)
        {
            case EcmaField e: w.Byte(FDef); Module(ref w, e.Module); w.Count(MetadataTokens.GetRowNumber(e.Handle)); break;
            case FieldForInstantiatedType fi: w.Byte(FForInstType); Write(ref w, fi.OwningType); Write(ref w, fi.GetTypicalFieldDefinition()); break;
            default: throw new CacheUnsupportedException($"field {f} ({f.GetType().Name}) has no stable form");
        }
    }

    /// <summary>A type that may be null (0: null; otherwise the type's own tag).</summary>
    public void WriteNullable(ref CacheWriter w, TypeDesc? t) { if (t == null) w.Byte(0); else Write(ref w, t); }
    public void WriteNullable(ref CacheWriter w, MethodDesc? m) { if (m == null) w.Byte(0); else Write(ref w, m); }

    void Instantiation(ref CacheWriter w, Instantiation inst)
    {
        w.Count(inst.Length);
        foreach (var a in inst) Write(ref w, a);
    }

    void Signature(ref CacheWriter w, MethodSignature s)
    {
        w.U32((uint)s.Flags); w.Count(s.GenericParameterCount);
        Write(ref w, s.ReturnType);
        w.Count(s.Length);
        for (int i = 0; i < s.Length; i++) Write(ref w, s[i]);
        var emb = s.HasEmbeddedSignatureData ? s.GetEmbeddedSignatureData() : null;
        w.Count(emb?.Length ?? 0);
        if (emb != null)
            foreach (var d in emb) { w.String(d.index); w.Byte((byte)d.kind); WriteNullable(ref w, d.type); }
    }

    void Module(ref CacheWriter w, ModuleDesc m)
    {
        if (m is not EcmaModule em) throw new CacheUnsupportedException($"module {m} is not a metadata module");
        w.Guid(_mvidOf.GetOrAdd(em, static x => x.MetadataReader.GetGuid(x.MetadataReader.GetModuleDefinition().Mvid)));
    }

    // ---- reading

    public TypeDesc ReadType(ref CacheReader r) => ReadNullableType(ref r) ?? throw new CacheFormatException("null type");

    public TypeDesc? ReadNullableType(ref CacheReader r)
    {
        byte tag = r.Byte();
        try
        {
            switch (tag)
            {
                case 0: return null;
                case TDef: { var m = ReadModule(ref r); return m.GetType(MetadataTokens.TypeDefinitionHandle(Row(ref r))); }
                case TInst:
                    {
                        var def = ReadType(ref r) as MetadataType ?? throw new CacheFormatException("instance of a non-metadata type");
                        var inst = ReadInstantiation(ref r);
                        if (!def.IsGenericDefinition || def.Instantiation.Length != inst.Length) throw new CacheFormatException($"bad instantiation of {def}");
                        return _ctx.GetInstantiatedType(def, inst);
                    }
                case TSzArray: return _ctx.GetArrayType(ReadType(ref r));
                case TMdArray: { int rank = r.Count(); if (rank is < 1 or > 32) throw new CacheFormatException($"rank {rank}"); return _ctx.GetArrayType(ReadType(ref r), rank); }
                case TPointer: return _ctx.GetPointerType(ReadType(ref r));
                case TByRef: return _ctx.GetByRefType(ReadType(ref r));
                case TFnPtr: return _ctx.GetFunctionPointerType(ReadSignature(ref r));
                case TCanon: return _ctx.CanonType;
                case TUniversalCanon: return _ctx.UniversalCanonType;
                case TGenericParam: { var m = ReadModule(ref r); return (TypeDesc)m.GetObject(MetadataTokens.GenericParameterHandle(Row(ref r))); }
                case TTypeVar: return _ctx.GetSignatureVariable(r.Count(), method: false);
                case TMethodVar: return _ctx.GetSignatureVariable(r.Count(), method: true);
                case TRuntimeDetermined:
                    {
                        var canon = ReadType(ref r) as DefType ?? throw new CacheFormatException("runtime-determined type over a non-DefType");
                        var details = ReadType(ref r) as GenericParameterDesc ?? throw new CacheFormatException("runtime-determined type without a generic parameter");
                        return _ctx.GetRuntimeDeterminedType(canon, details);
                    }
                default: throw new CacheFormatException($"bad type tag {tag}");
            }
        }
        catch (Exception e) when (e is not CacheFormatException) { throw new CacheFormatException($"type (tag {tag}) does not resolve: {e.Message}"); }
    }

    public MethodDesc ReadMethod(ref CacheReader r) => ReadNullableMethod(ref r) ?? throw new CacheFormatException("null method");

    public MethodDesc? ReadNullableMethod(ref CacheReader r)
    {
        byte tag = r.Byte();
        try
        {
            switch (tag)
            {
                case 0: return null;
                case MDef: { var m = ReadModule(ref r); return m.GetMethod(MetadataTokens.MethodDefinitionHandle(Row(ref r))); }
                case MForInstType:
                    {
                        var owner = ReadType(ref r) as InstantiatedType ?? throw new CacheFormatException("method of a non-instantiated type");
                        var typical = ReadMethod(ref r);
                        if (typical.OwningType != owner.GetTypeDefinition()) throw new CacheFormatException($"{typical} is not a method of {owner}");
                        return _ctx.GetMethodForInstantiatedType(typical, owner);
                    }
                case MInst:
                    {
                        var def = ReadMethod(ref r);
                        var inst = ReadInstantiation(ref r);
                        if (!def.IsGenericMethodDefinition || def.Instantiation.Length != inst.Length) throw new CacheFormatException($"bad instantiation of {def}");
                        return _ctx.GetInstantiatedMethod(def, inst);
                    }
                case MArray:
                    {
                        var at = ReadType(ref r) as ArrayType ?? throw new CacheFormatException("array method of a non-array type");
                        byte kind = r.Byte();
                        if (kind > (byte)ArrayMethodKind.Ctor) throw new CacheFormatException($"array method kind {kind}");
                        return at.GetArrayMethod((ArrayMethodKind)kind);
                    }
                case MReflectionThunk:
                    {
                        var what = (ReflectionThunk.Kind)r.Byte();
                        return what switch
                        {
                            ReflectionThunk.Kind.Field or ReflectionThunk.Kind.Literal => _reflectionThunks.ForField(ReadField(ref r)),
                            ReflectionThunk.Kind.Ctor => _reflectionThunks.ForCtor(ReadMethod(ref r)),
                            ReflectionThunk.Kind.Method => _reflectionThunks.ForMethod(ReadMethod(ref r)),
                            _ => throw new CacheFormatException($"reflection thunk kind {what}"),
                        };
                    }
                default: throw new CacheFormatException($"bad method tag {tag}");
            }
        }
        catch (Exception e) when (e is not CacheFormatException) { throw new CacheFormatException($"method (tag {tag}) does not resolve: {e.Message}"); }
    }

    public FieldDesc ReadField(ref CacheReader r)
    {
        byte tag = r.Byte();
        try
        {
            switch (tag)
            {
                case FDef: { var m = ReadModule(ref r); return m.GetField(MetadataTokens.FieldDefinitionHandle(Row(ref r))); }
                case FForInstType:
                    {
                        var owner = ReadType(ref r) as InstantiatedType ?? throw new CacheFormatException("field of a non-instantiated type");
                        var typical = ReadField(ref r);
                        if (typical.OwningType != owner.GetTypeDefinition()) throw new CacheFormatException($"{typical} is not a field of {owner}");
                        return _ctx.GetFieldForInstantiatedType(typical, owner);
                    }
                default: throw new CacheFormatException($"bad field tag {tag}");
            }
        }
        catch (Exception e) when (e is not CacheFormatException) { throw new CacheFormatException($"field (tag {tag}) does not resolve: {e.Message}"); }
    }

    static int Row(ref CacheReader r) { int row = r.Count(); if (row is 0 or > 0xFFFFFF) throw new CacheFormatException($"bad row {row}"); return row; }

    Instantiation ReadInstantiation(ref CacheReader r)
    {
        int n = r.Count(1);
        if (n == 0) throw new CacheFormatException("empty instantiation");
        var args = new TypeDesc[n];
        for (int i = 0; i < n; i++) args[i] = ReadType(ref r);
        return new Instantiation(args);
    }

    MethodSignature ReadSignature(ref CacheReader r)
    {
        var flags = (MethodSignatureFlags)r.U32();
        int gpc = r.Count();
        var ret = ReadType(ref r);
        int n = r.Count(1);
        var ps = new TypeDesc[n];
        for (int i = 0; i < n; i++) ps[i] = ReadType(ref r);
        int ne = r.Count(2);
        EmbeddedSignatureData[]? emb = null;
        if (ne > 0)
        {
            emb = new EmbeddedSignatureData[ne];
            for (int i = 0; i < ne; i++) emb[i] = new EmbeddedSignatureData { index = r.StringNotNull(), kind = (EmbeddedSignatureDataKind)r.Byte(), type = ReadNullableType(ref r)! };
        }
        return new MethodSignature(flags, gpc, ret, ps, emb);
    }

    EcmaModule ReadModule(ref CacheReader r)
    {
        var mvid = r.Guid();
        if (_moduleOf.TryGetValue(mvid, out var m)) return m;
        foreach (var lm in _ctx.Modules)
            if (_mvidOf.GetOrAdd(lm, static x => x.MetadataReader.GetGuid(x.MetadataReader.GetModuleDefinition().Mvid)) == mvid) return _moduleOf[mvid] = lm;
        if (!LoadsModules) throw new CacheFormatException($"module {mvid} is not loaded in this compile");
        // (not loaded yet in this compile: find its file among the inputs by MVID, without loading the others)
        string? name;
        lock (this)
        {
            if (_nameOfMvid == null)
            {
                _nameOfMvid = [];
                foreach (var p in _ctx.AssemblyPaths)
                {
                    try
                    {
                        using var pe = new PEReader(File.OpenRead(p));
                        if (!pe.HasMetadata) continue;
                        var md = pe.GetMetadataReader();
                        _nameOfMvid[md.GetGuid(md.GetModuleDefinition().Mvid)] = Path.GetFileNameWithoutExtension(p);
                    }
                    catch (BadImageFormatException) { }
                }
            }
            _nameOfMvid.TryGetValue(mvid, out name);
        }
        if (name == null || _ctx.Load(name, throwIfNotFound: false) is not { } loaded) throw new CacheFormatException($"no input has module {mvid}");
        return _moduleOf[mvid] = loaded;
    }

    // ---- tiers

    /// <summary>Framework when its module and every instantiation argument are the framework's (a compiler-made
    /// method: when everything it is made from is).</summary>
    public Tier TierOf(MethodDesc m) => FrameworkMethod(m) ? Tier.Framework : Tier.Program;

    bool FrameworkMethod(MethodDesc m)
    {
        switch (m)
        {
            case ReflectionThunk rt: return rt.Field != null ? FrameworkType(rt.Field.OwningType) && FrameworkType(rt.Field.FieldType) : FrameworkMethod(rt.Ctor!);
            case ArrayMethod am: return FrameworkType(am.OwningType);
        }
        if (!FrameworkType(m.OwningType)) return false;
        foreach (var a in m.Instantiation) if (!FrameworkType(a)) return false;
        return m.GetTypicalMethodDefinition() is not EcmaMethod em || FrameworkModule(em.Module);
    }

    bool FrameworkType(TypeDesc t) => _frameworkType.GetOrAdd(t, x => x switch
    {
        EcmaType e => FrameworkModule(e.Module),
        InstantiatedType it => FrameworkType(it.GetTypeDefinition()) && AllFramework(it.Instantiation),
        ParameterizedType p => FrameworkType(p.ParameterType),
        FunctionPointerType fp => FrameworkSignature(fp.Signature),
        EcmaGenericParameter gp => FrameworkModule(gp.Module),
        RuntimeDeterminedType rd => FrameworkType(rd.CanonicalType) && FrameworkType(rd.RuntimeDeterminedDetailsType),
        _ => true,   // (__Canon, signature variables: nobody's)
    });

    bool AllFramework(Instantiation inst) { foreach (var a in inst) if (!FrameworkType(a)) return false; return true; }

    bool FrameworkSignature(MethodSignature s)
    {
        if (!FrameworkType(s.ReturnType)) return false;
        for (int i = 0; i < s.Length; i++) if (!FrameworkType(s[i])) return false;
        return true;
    }

    bool FrameworkModule(ModuleDesc m)
    {
        if (m is not EcmaModule em) return false;
        if (IsFrameworkModule != null) return IsFrameworkModule(em);
        _frameworkDir ??= _ctx.SystemModule is EcmaModule sys && _ctx.PathOf(sys.Assembly.GetName().Name!) is { } sp ? Path.GetDirectoryName(Path.GetFullPath(sp)) ?? "" : "";
        return _frameworkDir.Length > 0 && _ctx.PathOf(em.Assembly.GetName().Name!) is { } p && string.Equals(Path.GetDirectoryName(Path.GetFullPath(p)), _frameworkDir, StringComparison.Ordinal);
    }
}
