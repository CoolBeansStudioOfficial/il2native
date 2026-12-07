#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using Internal.TypeSystem;
using Internal.TypeSystem.Ecma;

namespace Il2Wasm.IL.Types;

/// <summary>il2wasm's type system context over NativeAOT's (TypeSystem/): the program's assemblies, loaded by simple
/// name from the files given, for a wasm32 target (pointers of 4 bytes, SPEC 3), with NativeAOT's metadata layout,
/// virtual and interface resolution and canonical forms (__Canon) for shared generic code.</summary>
public sealed class IlContext : MetadataTypeSystemContext
{
    readonly Dictionary<string, string> _paths = new(StringComparer.OrdinalIgnoreCase);
    readonly Dictionary<string, EcmaModule> _modules = new(StringComparer.OrdinalIgnoreCase);
    // (the order AddAssemblies was given the names: Modules' order, whichever thread loaded a module first)
    readonly Dictionary<string, int> _order = new(StringComparer.OrdinalIgnoreCase);
    // (Load runs on the import batches' threads: one module per assembly, so type identity holds)
    readonly object _loadLock = new();
    readonly MetadataFieldLayoutAlgorithm _layout = new Il2WasmFieldLayout();
    readonly MetadataRuntimeInterfacesAlgorithm _interfaces = new();
    readonly MetadataVirtualMethodAlgorithm _virtuals = new();
    RuntimeInterfacesAlgorithm? _arrayInterfaces;

    /// <summary>The object header il2wasm's runtime uses: count, type id, hash code (12 bytes).</summary>
    public const int ObjectHeader = 12;

    /// <summary>The static constructor preinterpreter's results for this compilation (Lower/Preinit/Manager.cs): they do
    /// not depend on a round's facts, so every round reads them.</summary>
    public object? PreinitState;

    public IlContext() : base(new TargetDetails(TargetArchitecture.Wasm32, TargetOS.Browser, TargetAbi.Unknown)) { }

    /// <summary>Makes the assemblies at these paths loadable (by their file's simple name); the first named
    /// <paramref name="coreLib"/> is the system module.</summary>
    public void AddAssemblies(IEnumerable<string> paths)
    {
        lock (_loadLock)
            foreach (var p in paths)
            {
                var name = Path.GetFileNameWithoutExtension(p);
                _paths[name] = p;
                _order.TryAdd(name, _order.Count);
            }
    }

    public EcmaModule Load(string simpleName, bool throwIfNotFound = true)
    {
        lock (_loadLock)
        {
            if (_modules.TryGetValue(simpleName, out var m)) return m;
            if (!_paths.TryGetValue(simpleName, out var path))
            {
                if (throwIfNotFound) throw new FileNotFoundException($"assembly '{simpleName}' is not among the inputs");
                return null!;
            }
            var pe = new PEReader(File.OpenRead(path));
            m = EcmaModule.Create(this, pe, containingAssembly: null);
            _modules[simpleName] = m;
            return m;
        }
    }

    /// <summary>The files of every assembly made loadable (the plugins' generated sources compile against them).</summary>
    public IEnumerable<string> AssemblyPaths { get { lock (_loadLock) return new List<string>(_paths.Values); } }

    /// <summary>The assemblies loaded so far.</summary>
    public IEnumerable<EcmaModule> Modules
    {
        get
        {
            lock (_loadLock)
            {
                // (by load order, then by name: the names are distinct, so the order is total)
                var all = new List<KeyValuePair<string, EcmaModule>>(_modules);
                int Order(string k) => _order.TryGetValue(k, out int i) ? i : int.MaxValue;
                all.Sort((a, b) => Order(a.Key).CompareTo(Order(b.Key)) is var c and not 0 ? c : StringComparer.OrdinalIgnoreCase.Compare(a.Key, b.Key));
                var r = new List<EcmaModule>(all.Count);
                foreach (var kv in all) r.Add(kv.Value);
                return r;
            }
        }
    }
    /// <summary>The file an assembly was loaded from (by its simple name), or null.</summary>
    public string? PathOf(string simpleName) { lock (_loadLock) return _paths.TryGetValue(simpleName, out var p) ? p : null; }

    public void SetCoreLib(string simpleName = "System.Private.CoreLib") => SetSystemModule(Load(simpleName));

    public override ModuleDesc ResolveAssembly(AssemblyNameInfo name, bool throwIfNotFound) =>
        Load(name.Name!, throwIfNotFound);

    public override FieldLayoutAlgorithm GetLayoutAlgorithmForType(DefType type) =>
        type == UniversalCanonType ? UniversalLayout.Instance : _layout;

    // (a T[]'s interfaces: NativeAOT's CoreLib declares them on Array<T>; the IL CoreLib (Mono's) has no Array<T>, and
    // its arrays implement Array's interfaces and IEnumerable<T>, ICollection<T>, IList<T>, IReadOnlyList<T> and
    // IReadOnlyCollection<T> of their element type, as the CLR's do)
    protected override RuntimeInterfacesAlgorithm GetRuntimeInterfacesAlgorithmForNonPointerArrayType(ArrayType type) =>
        _arrayInterfaces ??= SystemModule.GetType("System"u8, "Array`1"u8, throwIfNotFound: false) is MetadataType arrayOfT
            ? new ArrayOfTRuntimeInterfacesAlgorithm(arrayOfT) : new SimpleArrayOfTRuntimeInterfacesAlgorithm(SystemModule);

    protected override RuntimeInterfacesAlgorithm GetRuntimeInterfacesAlgorithmForDefType(DefType type) => _interfaces;

    public override VirtualMethodAlgorithm GetVirtualMethodAlgorithmForType(TypeDesc type) => _virtuals;

    protected internal override Instantiation ConvertInstantiationToCanonForm(Instantiation instantiation, CanonicalFormKind kind, out bool changed) =>
        StandardCanonicalizationAlgorithm.ConvertInstantiationToCanonForm(instantiation, kind, out changed);

    protected internal override TypeDesc ConvertToCanon(TypeDesc typeToConvert, CanonicalFormKind kind) =>
        StandardCanonicalizationAlgorithm.ConvertToCanon(typeToConvert, kind);

    protected internal override TypeDesc ConvertToCanon(TypeDesc typeToConvert, ref CanonicalFormKind kind) =>
        StandardCanonicalizationAlgorithm.ConvertToCanon(typeToConvert, kind);

    protected internal override bool ComputeHasGCStaticBase(FieldDesc field)
    {
        if (field.IsThreadStatic) return true;
        var ft = field.FieldType;
        return ft.IsValueType ? ((DefType)ft).ContainsGCPointers : ft.IsGCPointer;
    }

    /// <summary>IL2WASM_NO_CANONICAL=1: none. Shared canonical code for the generic instances made at run time over reference types the compiler cannot name
    /// (NativeAOT's __Canon sharing; docs/SPEC.md 6.6). A canonical template, Repo&lt;__Canon&gt;, has a hidden word after its fields: the type id of
    /// the instance the object is (the header's id is the template's, so dispatch, destroy and the casts need no per-instance table).</summary>
    public static readonly bool CanonEnabled = Environment.GetEnvironmentVariable("IL2WASM_NO_CANONICAL") != "1";

    /// <summary>A generic class instance over __Canon alone (Repo&lt;__Canon&gt;): the type whose code every reference-type instance made at run time shares.</summary>
    public static bool IsCanonTemplate(TypeDesc t)
    {
        if (!CanonEnabled || t is not MetadataType { HasInstantiation: true, IsGenericDefinition: false, IsValueType: false, IsInterface: false } mt) return false;
        return CanonShape(mt, nested: !NoNestedCanon);
    }

    /// <summary>IL2WASM_NO_NESTED_CANON=1: a class instance whose argument is a struct over __Canon (Thr2&lt;KeyValuePair&lt;__Canon,int&gt;&gt;) is no
    /// template, and a made instance of it (Thr2&lt;KeyValuePair&lt;C,int&gt;&gt; for a class C named at run time, made by __Canon code) throws
    /// PlatformNotSupportedException in DynTypes.Allocate (STATUS item 13's gap). On: it is a template like Repo&lt;__Canon&gt;, the canonical
    /// form NativeAOT's shared code has for it, and DynTypes.TemplateFor matches the made instance's struct argument against its own.</summary>
    public static readonly bool NoNestedCanon = Environment.GetEnvironmentVariable("IL2WASM_NO_NESTED_CANON") == "1";

    /// <summary>An instance with at least one __Canon argument whose other arguments are concrete types (Dictionary&lt;__Canon,int&gt;): a canonical form, as NativeAOT's specific canonical forms are.
    /// <paramref name="nested"/>: an argument may also be a struct in that shape (KeyValuePair&lt;__Canon,int&gt;), the canonical form of a struct over a reference type.</summary>
    static bool CanonShape(MetadataType mt, bool nested = false)
    {
        bool any = false;
        foreach (var a in mt.Instantiation)
        {
            // (a universal form is not a __Canon template: IsUniversalTemplate)
            if (a == a.Context.CanonType) any = true;
            else if (nested && NestedCanonStruct(a)) any = true;
            else if (a.IsCanonicalSubtype(CanonicalFormKind.Any)) return false;
        }
        return any;
    }

    /// <summary>A struct instance over __Canon in canonical form: each argument __Canon, a concrete type, or such a struct (never __UniversalCanon, never a
    /// class over __Canon, which the canonical form makes __Canon itself).</summary>
    static bool NestedCanonStruct(TypeDesc a)
    {
        if (a is not MetadataType { IsValueType: true, HasInstantiation: true, IsGenericDefinition: false, IsByRefLike: false } s || !a.IsCanonicalSubtype(CanonicalFormKind.Specific)
            || a.IsCanonicalSubtype(CanonicalFormKind.Universal)) return false;
        foreach (var x in s.Instantiation)
            if (x != x.Context.CanonType && x.IsCanonicalSubtype(CanonicalFormKind.Any) && !NestedCanonStruct(x)) return false;
        return true;
    }

    /// <summary>A generic struct instance over __Canon alone (Span&lt;__Canon&gt;, List&lt;__Canon&gt;.Enumerator): its methods are shared by every reference-type instantiation, told which
    /// one by their caller through the context global (a struct has no header or hidden word to ask).</summary>
    public static bool IsCanonStruct(TypeDesc t)
    {
        if (!CanonEnabled || t is not MetadataType { HasInstantiation: true, IsGenericDefinition: false, IsValueType: true } mt) return false;
        return CanonShape(mt);
    }

    /// <summary>Where a canonical template's objects keep the id of their exact type.</summary>
    /// (A universal template's: the word after the fields of its first base whose layout is fixed; its own fields follow it at run time.)
    public static int HiddenIdOffset(DefType t) => IsUniversalTemplate(t) ? Lower.IlCompiler.UniversalHiddenOffset(t) : t.InstanceByteCountUnaligned.AsInt - 4;

    public override bool SupportsCanon => true;
    public override bool SupportsUniversalCanon => UniversalEnabled;

    /// <summary>IL2WASM_NO_UNIVERSAL=1: none (a made instance over a value type the program compiles no code for is a
    /// PlatformNotSupportedException, as before). Universal canonical code (docs/design/SHIFT-4.md 2.2): a definition reached by an
    /// unfollowed MakeGenericType gets, besides its __Canon template, Cell&lt;__UniversalCanon&gt;, whose code serves every instance the program
    /// does not compile, value-type arguments included; a value of universal type lives at an address, its size and references read
    /// from a descriptor (Boundary/DynLayout.cs).</summary>
    public static readonly bool UniversalEnabled = CanonEnabled && Environment.GetEnvironmentVariable("IL2WASM_NO_UNIVERSAL") != "1";

    /// <summary>Universal templates are made and their code lowered (phase D, D1: on with universal canonical code; IL2WASM_NO_UNIVERSAL=1
    /// turns both off).</summary>
    public static readonly bool UniversalActive = UniversalEnabled;

    /// <summary>A generic class instance with a __UniversalCanon argument (Cell&lt;__UniversalCanon&gt;, Dictionary&lt;__Canon,__UniversalCanon&gt;):
    /// the code of every instance made at run time over arguments the program compiles no instance for.</summary>
    public static bool IsUniversalTemplate(TypeDesc t)
    {
        if (!UniversalEnabled || t is not MetadataType { HasInstantiation: true, IsGenericDefinition: false, IsInterface: false } mt) return false;
        bool any = false;
        foreach (var a in mt.Instantiation)
        {
            if (a == a.Context.UniversalCanonType) any = true;
            else if (a is not CanonBaseType && a.IsCanonicalSubtype(CanonicalFormKind.Any)) return false;
        }
        return any;
    }

    /// <summary>The universal form of a static type an object of a universal template may be an instance of (IGet&lt;Point&gt;, Holder&lt;int&gt;:
    /// a made Holder&lt;Point&gt;'s object is the template's), or null: the type sets' cones add the universal templates that cast to it
    /// (Memory/Solver.cs's ConeOf), since the type system does not see a made instance in its template.</summary>
    public static TypeDesc? UniversalStandInFor(TypeDesc t)
    {
        if (!UniversalActive || t is not InstantiatedType it || it.IsCanonicalSubtype(CanonicalFormKind.Any)
            || it.ContainsSignatureVariables(treatGenericParameterLikeSignatureVariable: true)) return null;
        try
        {
            var u = it.ConvertToCanonForm(CanonicalFormKind.Universal);
            return u == it ? null : u;
        }
        catch (TypeSystemException) { return null; }
    }

    /// <summary>The callee shared code reaches when its owner or instantiation holds __UniversalCanon (KeyValuePair&lt;__UniversalCanon,int&gt;..ctor):
    /// each argument canonicalized on its own, so __UniversalCanon and what holds it stay, and the others take their __Canon forms
    /// (KeyValuePair&lt;__UniversalCanon,int&gt;, Dictionary&lt;__Canon,__UniversalCanon&gt;). GetCanonMethodTarget(Specific) would make every
    /// argument __UniversalCanon, as CoreRT's universal canonical form does, and that would pass an int where the callee takes a universal value.
    /// Null when the callee holds no __UniversalCanon.</summary>
    /// <summary>n copies of t (an instantiation over one type).</summary>
    public static TypeDesc[] Repeated(TypeDesc t, int n)
    {
        var a = new TypeDesc[n];
        for (int i = 0; i < n; i++) a[i] = t;
        return a;
    }

    public static MethodDesc? UniversalCallee(MethodDesc m)
    {
        if (!UniversalEnabled || !m.IsCanonicalMethod(CanonicalFormKind.Universal) && !m.OwningType.IsCanonicalSubtype(CanonicalFormKind.Universal)) return null;
        var ctx = m.Context;
        TypeDesc Map(TypeDesc a) =>
            a == ctx.UniversalCanonType ? a
            : a is InstantiatedType it && it.IsCanonicalSubtype(CanonicalFormKind.Universal) ? ctx.GetInstantiatedType((MetadataType)it.GetTypeDefinition(), new Instantiation(MapAll(it.Instantiation)))
            : a.ConvertToCanonForm(CanonicalFormKind.Specific);
        TypeDesc[] MapAll(Instantiation inst)
        {
            var r = new TypeDesc[inst.Length];
            for (int i = 0; i < r.Length; i++) r[i] = Map(inst[i]);
            return r;
        }
        try
        {
            var owner = Map(m.OwningType);
            var typical = m.GetTypicalMethodDefinition();
            var onOwner = owner is InstantiatedType io ? ctx.GetMethodForInstantiatedType(typical, io) : typical;
            return m.HasInstantiation ? ctx.GetInstantiatedMethod(onOwner, new Instantiation(MapAll(m.Instantiation))) : onOwner;
        }
        catch (TypeSystemException) { return null; }
    }

    /// <summary>A __Canon template or a universal one (the code made instances run on).</summary>
    public static bool IsAnyTemplate(TypeDesc t) => IsCanonTemplate(t) || IsUniversalTemplate(t);

    /// <summary>The type holds __UniversalCanon anywhere in it (its layout, or a value of it, is known at run time only).</summary>
    public static bool HasUniversal(TypeDesc t) => UniversalEnabled && t.IsCanonicalSubtype(CanonicalFormKind.Universal);

    /// <summary>The offset of an instance field in il2wasm's layout: from the object's address for a class (System.Object
    /// is laid out as the 12-byte header, so a class's fields follow it), from the start of the value for a struct.</summary>
    public static int FieldOffset(FieldDesc f) => f.Offset.AsInt;

    /// <summary>The bytes an object of this class takes, header included; a value type's size.</summary>
    /// (A universal template's objects: the fixed part, up to and with the hidden word; a made instance's size is its run-time layout's, DynLayout.InstanceSize.)
    public static int InstanceSize(DefType t) =>
        IsUniversalTemplate(t) && !t.IsValueType ? Lower.IlCompiler.UniversalHiddenOffset(t) + 4
        : HasUniversal(t) && t.IsValueType ? 0
        : t.IsValueType ? t.InstanceFieldSize.AsInt : t.InstanceByteCount.AsInt;
}

/// <summary>NativeAOT's metadata field layout, with statics in plain blocks (no MethodTable pointer before the GC
/// statics: il2wasm's runtime finds references in statics from the compiler's tables).</summary>
sealed class Il2WasmFieldLayout : MetadataFieldLayoutAlgorithm
{
    protected override void PrepareRuntimeSpecificStaticFieldLayout(TypeSystemContext context, ref ComputedStaticFieldLayout layout) { }
    protected override void FinalizeRuntimeSpecificStaticFieldLayout(TypeSystemContext context, ref ComputedStaticFieldLayout layout) { }

    /// <summary>System.Object is il2wasm's object header (count, type id, hash: 12 bytes), and every class's fields
    /// follow it, as NativeAOT's follow the MethodTable pointer. A field Object declares (NativeAOT's CoreLib has the
    /// MethodTable pointer) is the type id's word.</summary>
    public override ComputedInstanceFieldLayout ComputeInstanceLayout(DefType defType, InstanceLayoutKind layoutKind)
    {
        if (!defType.IsObject) return base.ComputeInstanceLayout(defType, layoutKind);
        var four = new LayoutInt(4);
        var fields = new List<FieldAndOffset>();
        foreach (var f in defType.GetFields()) if (!f.IsStatic) fields.Add(new FieldAndOffset(f, four));
        return new ComputedInstanceFieldLayout
        {
            ByteCountUnaligned = new LayoutInt(IlContext.ObjectHeader), ByteCountAlignment = four,
            FieldSize = new LayoutInt(IlContext.ObjectHeader), FieldAlignment = four,
            LayoutAbiStable = true, IsAutoLayoutOrHasAutoLayoutFields = true, Offsets = fields.ToArray(),
        };
    }

    static readonly bool s_noExactTemplateLayout = Environment.GetEnvironmentVariable("IL2WASM_NO_EXACT_TEMPLATE_LAYOUT") == "1";

    /// <summary>The type with each __Canon of its instantiation (and of a struct argument's) taken as object: an exact instance's twin.</summary>
    static TypeDesc ExactTwin(TypeDesc t)
    {
        if (t == t.Context.CanonType) return t.Context.GetWellKnownType(WellKnownType.Object);
        if (t is not InstantiatedType it) return t;
        var args = new TypeDesc[it.Instantiation.Length];
        for (int i = 0; i < args.Length; i++) args[i] = ExactTwin(it.Instantiation[i]);
        return it.Context.GetInstantiatedType((MetadataType)it.GetTypeDefinition(), new Instantiation(args));
    }

    static bool BaseIsTemplate(MetadataType type)
    {
        for (var b = type.BaseType; b != null; b = b.BaseType) if (IlContext.IsCanonTemplate(b)) return true;
        return false;
    }

    protected override ComputedInstanceFieldLayout ComputeInstanceFieldLayout(MetadataType type, int numInstanceFields)
    {
        // (a canonical template over a base that is a template too (IEnumerableSelectIterator<__Canon,__Canon> : Iterator<__Canon>): its
        // fields where an exact instance has them (the base's hidden word left out, as the exact base Iterator<string> has none), then its
        // own hidden word. Shared code runs on the program's exact instances too (Iterator<__Canon>.Select<__Canon> made the program's
        // IEnumerableSelectIterator<Person,string>): with the base's word counted, the shared constructor wrote every field 4 bytes past
        // where the exact type's code reads it (f200). IL2WASM_NO_EXACT_TEMPLATE_LAYOUT=1: the base's word counted, as before)
        if (!s_noExactTemplateLayout && IlContext.IsCanonTemplate(type) && BaseIsTemplate(type) && ExactTwin(type) is MetadataType twin && twin != type)
        {
            var mine = new List<FieldDesc>();
            foreach (var f in type.GetFields()) if (!f.IsStatic) mine.Add(f);
            var theirs = new List<FieldDesc>();
            foreach (var f in twin.GetFields()) if (!f.IsStatic) theirs.Add(f);
            if (mine.Count == theirs.Count)
            {
                var offsets = new FieldAndOffset[mine.Count];
                for (int i = 0; i < mine.Count; i++) offsets[i] = new FieldAndOffset(mine[i], theirs[i].Offset);
                var size = LayoutInt.AlignUp(twin.InstanceByteCountUnaligned, new LayoutInt(4), type.Context.Target) + new LayoutInt(4);
                return new ComputedInstanceFieldLayout
                {
                    ByteCountUnaligned = size, ByteCountAlignment = twin.InstanceByteAlignment,
                    FieldSize = size, FieldAlignment = twin.InstanceFieldAlignment,
                    LayoutAbiStable = true, IsAutoLayoutOrHasAutoLayoutFields = true, Offsets = offsets,
                };
            }
        }
        var lm = type.GetClassLayout();
        // (a class with layout over a base without it: auto, as CoreCLR lays it out)
        // (and a canonical template over a base class has its hidden word as any other: the word after its fields)
        if (!type.IsValueType && type.BaseType is MetadataType { IsObject: false, IsAutoLayout: true })
        {
            var derived = ComputeAutoFieldLayout(type, numInstanceFields, lm);
            if (IlContext.IsCanonTemplate(type))
            {
                derived.ByteCountUnaligned = LayoutInt.AlignUp(derived.ByteCountUnaligned, new LayoutInt(4), type.Context.Target) + new LayoutInt(4);
                derived.FieldSize = derived.ByteCountUnaligned;
            }
            return derived;
        }
        var layout = lm.Kind switch
        {
            MetadataLayoutKind.Explicit => ComputeExplicitFieldLayout(type, numInstanceFields, lm),
            MetadataLayoutKind.Sequential => ComputeSequentialFieldLayout(type, numInstanceFields, lm),
            MetadataLayoutKind.CStruct => ComputeCStructFieldLayout(type, numInstanceFields),
            MetadataLayoutKind.CUnion => ComputeCUnionFieldLayout(type, numInstanceFields),
            _ when type.IsEnum => ComputeSequentialFieldLayout(type, numInstanceFields, lm),
            _ => ComputeAutoFieldLayout(type, numInstanceFields, lm),
        };
        // (a canonical template: the word after its fields that holds its objects' exact type id)
        if (IlContext.IsCanonTemplate(type))
        {
            layout.ByteCountUnaligned = LayoutInt.AlignUp(layout.ByteCountUnaligned, new LayoutInt(4), type.Context.Target) + new LayoutInt(4);
            layout.FieldSize = layout.ByteCountUnaligned;
        }
        return layout;
    }
}

/// <summary>__UniversalCanon's layout: indeterminate, as NativeAOT's UniversalCanonLayoutAlgorithm has it, with the shape questions answered
/// conservatively instead of refused: a universal value may hold references (counted: its descriptor says which at run time), holds no
/// byref (a byref-like argument is never made universal) and is no unsafe value type.</summary>
sealed class UniversalLayout : FieldLayoutAlgorithm
{
    public static readonly UniversalLayout Instance = new();
    public override bool ComputeContainsGCPointers(DefType type) => true;
    public override bool ComputeContainsByRefs(DefType type) => false;
    public override bool ComputeIsUnsafeValueType(DefType type) => false;
    public override ComputedInstanceFieldLayout ComputeInstanceLayout(DefType type, InstanceLayoutKind layoutKind) =>
        UniversalCanonLayoutAlgorithm.Instance.ComputeInstanceLayout(type, layoutKind);
    public override ComputedStaticFieldLayout ComputeStaticFieldLayout(DefType type, StaticLayoutKind layoutKind) =>
        UniversalCanonLayoutAlgorithm.Instance.ComputeStaticFieldLayout(type, layoutKind);
    public override ValueTypeShapeCharacteristics ComputeValueTypeShapeCharacteristics(DefType type) => ValueTypeShapeCharacteristics.None;
}
