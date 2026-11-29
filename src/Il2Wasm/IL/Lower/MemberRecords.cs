#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using Il2Wasm.IL.Ir;
using Il2Wasm.IL.Reach;
using Il2Wasm.IL.Types;
using Il2Wasm.Wasm;
using Internal.IL.Stubs;
using Internal.TypeSystem;
using Internal.TypeSystem.Ecma;
using WOp = Il2Wasm.Wasm.Op;

namespace Il2Wasm.IL.Lower;

/// <summary>The member reflection records (SPEC 6.6; the runtime reads them in Boundary/Meta.cs and RuntimeType's
/// GetFields_internal, GetMethodsByName, GetPropertiesByName, GetConstructors_internal). A type's record lists the
/// members the program's reflection can reach: those of the type and of its bases a query asks for (the queries the
/// type flow resolves: Reach/TypeFlow.cs, the Type objects the code names or can pass to a call that asks, with the
/// names and binding flags it gives), in metadata order, each with its attributes (those an attribute query can ask
/// for) and a thunk: (target, args: object[]) -> the result boxed. A query whose Type cannot be followed warns, and
/// keeps the members of the user types the program constructs (the constructors of every type it constructs).
/// IL2WASM_NO_MEMBER_RECORDS=1: none. Entries (Meta.cs): field 8 words, constructor 10, method 13, property 9.</summary>
public sealed partial class IlCompiler
{
    const int MethodEntryWords = 13, FieldEntryWords = 8, CtorEntryWords = 10, PropEntryWords = 9;

    /// <summary>A method a type's record lists: its name, its parameters, and its invoke thunk (0: none).</summary>
    sealed record MethodRecord(MethodDesc Method, string Name, ParamInfo Params, WasmFunction? Thunk, List<(TypeDesc Type, WasmFunction Factory)> Attrs);
    sealed record FieldRecord(FieldDesc Field, WasmFunction? Thunk, int Flags, List<(TypeDesc Type, WasmFunction Factory)> Attrs);
    sealed record CtorRecord(MethodDesc Ctor, ParamInfo Params, WasmFunction? Thunk, List<(TypeDesc Type, WasmFunction Factory)> Attrs);
    sealed record PropRecord(string Name, TypeDesc Type, int Flags, MethodDesc? Get, MethodDesc? Set, TypeDesc Declaring, int Token, List<(TypeDesc Type, WasmFunction Factory)> Attrs);
    sealed class TypeMembers
    {
        public readonly List<FieldRecord> Fields = [];
        public readonly List<PropRecord> Props = [];
        public readonly List<MethodRecord> Methods = [];
        public readonly List<CtorRecord> Ctors = [];
        public bool Any => Fields.Count + Props.Count + Methods.Count + Ctors.Count > 0;
    }

    /// <summary>A method's parameters as a record lists them: the names, the types' words (by-ref, out and in bits: Meta.ByRef,
    /// ParamOut, ParamIn), the default values.</summary>
    sealed record ParamInfo(string[] Names, TypeDesc[] Types, int[] Bits, (int Kind, long Value, string? Text)[] Defaults);

    readonly Dictionary<TypeDesc, TypeMembers> _typeMembers = new();
    readonly Dictionary<TypeDesc, string> _typeMembersKey = new();
    readonly Dictionary<MethodDesc, WasmFunction> _methodThunks = new();
    readonly Dictionary<FieldDesc, WasmFunction?> _fieldThunks = new();
    readonly Dictionary<MethodDesc, WasmFunction?> _ctorThunks = new();
    readonly HashSet<string> _flowWarned = [];
    List<MemberQuery>? _memberQueries;
    static readonly bool s_noMemberRecords = Environment.GetEnvironmentVariable("IL2WASM_NO_MEMBER_RECORDS") == "1";
    static readonly bool s_traceMembers = Environment.GetEnvironmentVariable("IL2WASM_MEMBERS_TRACE") == "1";

    // BindingFlags' bits the queries carry
    const int MetaByRef = 0x40000000, MetaParamOut = 0x20000000, MetaParamIn = 0x10000000;
    const int QIgnoreCase = 1, QInstance = 4, QStatic = 8, QPublic = 16, QNonPublic = 32;

    /// <summary>The queries the program's reflection can make, from the type flow (Facts.Flow), as of now.</summary>
    List<MemberQuery> ResolveMemberQueries()
    {
        return Facts.Flow.Resolve(m => Facts.IsIndirect(m), FlowSolver.Annotation, Derived, w => { if (_flowWarned.Add(w)) Warnings.Add("reflection: " + w); });
    }

    /// <summary>The types an object of a static type can be: the types the program constructs that are it or derive from it.</summary>
    IEnumerable<TypeDesc> Derived(TypeDesc st)
    {
        foreach (var t in _constructedOrder.ToList())
            if (t == st || t is not ParameterizedType && !t.IsCanonicalSubtype(CanonicalFormKind.Any) && st is not ParameterizedType && t.CanCastTo(st)) yield return t;
    }

    /// <summary>The member records the program's reflection can reach, for each type; true when anything new was made. A
    /// type's record is made again when its queries change.</summary>
    bool RequestMemberRecords()
    {
        if (!_typeTables.ContainsKey("meta") || s_noMemberRecords || ProgramFacts.Off) return false;
        var queries = ResolveMemberQueries();
        if (queries.Count == 0) return false;
        _memberQueries = queries;
        bool any = false;
        // (the types a query that names none can reach: those the program constructs or names)
        var candidates = new List<TypeDesc>(_types);
        var anyTarget = new HashSet<TypeDesc>(_constructedOrder.Concat(Facts.TypeObjects));
        foreach (var t in candidates)
        {
            if (t is not MetadataType mt || t.IsGenericDefinition || t.IsCanonicalSubtype(CanonicalFormKind.Any)
                || t.ContainsSignatureVariables(treatGenericParameterLikeSignatureVariable: true)) continue;
            var clauses = new SortedSet<string>(StringComparer.Ordinal);
            var list = new List<MemberQuery>();
            foreach (var q in queries)
            {
                if (q.Target != null ? q.Target != t : !anyTarget.Contains(t) || !UnknownReaches(mt, q)) continue;
                if (clauses.Add($"{(int)q.Kind}:{q.Name}:{q.Scope}")) list.Add(q);
            }
            if (list.Count == 0) continue;
            string key = string.Join("|", clauses);
            if (_typeMembersKey.TryGetValue(t, out var old) && old == key) continue;
            _typeMembersKey[t] = key;
            var members = MembersOf(t, list);
            if (!members.Any) { _typeMembers.Remove(t); continue; }
            _typeMembers[t] = members;
            Reflectable(t);
            any = true;
            if (s_traceMembers) Console.Error.WriteLine($"members of {t}: {members.Fields.Count} fields, {members.Props.Count} properties, {members.Methods.Count} methods, {members.Ctors.Count} constructors");
        }
        return any;
    }

    static bool IsFrameworkModule(MetadataType t)
    {
        if (t.Module == t.Context.SystemModule) return true;
        var n = (t.Module as EcmaModule)?.Assembly.GetName().Name ?? "";
        return n.StartsWith("System.", StringComparison.Ordinal) || n.StartsWith("Microsoft.", StringComparison.Ordinal) || n is "netstandard" or "mscorlib" or "System";
    }

    /// <summary>Whether a query whose Type is not known reaches a type: a named member of any type the program
    /// constructs; the constructors of every one; the members of the program's and its packages' own types, not the
    /// framework's.</summary>
    static bool UnknownReaches(MetadataType t, MemberQuery q) => q.Name != null || q.Kind == QKind.Ctor || !IsFrameworkModule(t);

    // ------------------------------------------------------------------------------------------------ what a type keeps

    static bool Wanted(List<MemberQuery> qs, QKind kind, string name, bool isStatic, bool isPublic)
    {
        foreach (var q in qs)
        {
            if (q.Kind != kind && q.Kind != QKind.Member) continue;
            if (((isStatic ? QStatic : QInstance) & q.Scope) == 0 || ((isPublic ? QPublic : QNonPublic) & q.Scope) == 0) continue;
            if (q.Name != null && !string.Equals(q.Name, name, (q.Scope & QIgnoreCase) != 0 ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal)) continue;
            return true;
        }
        return false;
    }

    static bool IsPublicAccess(System.Reflection.MethodAttributes a) => (a & System.Reflection.MethodAttributes.MemberAccessMask) == System.Reflection.MethodAttributes.Public;
    static bool IsPrivateAccess(System.Reflection.MethodAttributes a) => (a & System.Reflection.MethodAttributes.MemberAccessMask) is System.Reflection.MethodAttributes.Private or 0;

    TypeMembers MembersOf(TypeDesc t, List<MemberQuery> qs)
    {
        var r = new TypeMembers();
        // (a virtual member a derived one overrides is not listed again: its slot is taken; a hiding non-virtual one is)
        var overriddenMethods = new HashSet<string>(StringComparer.Ordinal);
        var seenProps = new HashSet<string>(StringComparer.Ordinal);
        var propMethods = new List<MethodDesc>();
        for (TypeDesc? b = t; b != null; b = b.BaseType)
        {
            if (b.IsGenericDefinition || b.ContainsSignatureVariables(treatGenericParameterLikeSignatureVariable: true) || b is not MetadataType) continue;
            bool inherited = b != t;
            // fields: the instance ones, then the statics, then the literals, each in metadata order (CoreCLR's FieldDescs)
            var declared = new List<FieldRecord>();
            foreach (var f in b.GetFields())
            {
                if (f.GetTypicalFieldDefinition() is not EcmaField ef) continue;
                var fa = ef.Attributes;
                bool isPublic = (fa & System.Reflection.FieldAttributes.FieldAccessMask) == System.Reflection.FieldAttributes.Public;
                if (inherited && (fa & System.Reflection.FieldAttributes.FieldAccessMask) is System.Reflection.FieldAttributes.Private or 0) continue;
                if (!Wanted(qs, QKind.Field, f.GetName(), f.IsStatic, isPublic)) continue;
                declared.Add(MakeField(f, ef));
            }
            r.Fields.AddRange(declared.Where(x => !x.Field.IsStatic));
            r.Fields.AddRange(declared.Where(x => x.Field.IsStatic && !x.Field.IsLiteral));
            r.Fields.AddRange(declared.Where(x => x.Field.IsLiteral));
            // properties (their accessors are methods of the record: the runtime finds them by name)
            var declaredProps = new List<string>();
            if (b.GetTypeDefinition() is EcmaType et)
            {
                var md = et.MetadataReader;
                foreach (var ph in md.GetTypeDefinition(et.Handle).GetProperties())
                {
                    var pd = md.GetPropertyDefinition(ph);
                    var acc = pd.GetAccessors();
                    MethodDesc? get = acc.Getter.IsNil ? null : AccessorOf(b, acc.Getter), set = acc.Setter.IsNil ? null : AccessorOf(b, acc.Setter);
                    if (get == null && set == null) continue;
                    var any = get ?? set!;
                    bool isStatic = any.Signature.IsStatic;
                    bool isPublic = get != null && IsPublic(get) || set != null && IsPublic(set);
                    if (inherited && !isPublic && (get == null || IsPrivateAccess(((EcmaMethod)get.GetTypicalMethodDefinition()).Attributes)) && (set == null || IsPrivateAccess(((EcmaMethod)set.GetTypicalMethodDefinition()).Attributes))) continue;
                    string name = md.GetString(pd.Name);
                    int indexCount = get != null ? get.Signature.Length : set!.Signature.Length - 1;
                    var indexTypes = get != null ? Enumerable.Range(0, indexCount).Select(i => get.Signature[i].ToString()) : Enumerable.Range(0, indexCount).Select(i => set!.Signature[i].ToString());
                    string pkey = name + "(" + string.Join(",", indexTypes) + ")";
                    bool virt = get != null && get.IsVirtual || set != null && set.IsVirtual;
                    if (inherited && virt && seenProps.Contains(pkey)) continue;
                    if (!Wanted(qs, QKind.Property, name, isStatic, isPublic)) continue;
                    declaredProps.Add(pkey);
                    var ptype = get != null ? get.Signature.ReturnType : set!.Signature[set.Signature.Length - 1];
                    int pflags = (isStatic ? 1 : 0) | AccessBits((EcmaMethod)(get ?? set!).GetTypicalMethodDefinition()) | (get != null && IsPublic(get) ? 256 : 0) | (set != null && IsPublic(set) ? 512 : 0);
                    Reflectable(ptype); Reflectable(b);
                    r.Props.Add(new PropRecord(name, ptype, pflags, get, set, b, MetadataTokens.GetToken(ph), MemberAttributes((EcmaModule)et.Module, pd.GetCustomAttributes())));
                    if (get != null) propMethods.Add(get);
                    if (set != null) propMethods.Add(set);
                }
                // events: their accessors
                foreach (var eh in md.GetTypeDefinition(et.Handle).GetEvents())
                {
                    var ed = md.GetEventDefinition(eh);
                    var acc = ed.GetAccessors();
                    MethodDesc? add = acc.Adder.IsNil ? null : AccessorOf(b, acc.Adder), rem = acc.Remover.IsNil ? null : AccessorOf(b, acc.Remover);
                    var any = add ?? rem;
                    if (any == null) continue;
                    if (!Wanted(qs, QKind.Event, md.GetString(ed.Name), any.Signature.IsStatic, IsPublic(any))) continue;
                    if (add != null) propMethods.Add(add);
                    if (rem != null) propMethods.Add(rem);
                }
            }
            foreach (var k in declaredProps) seenProps.Add(k);
            // methods and constructors
            var declaredVirtual = new List<string>();
            foreach (var m in b.GetMethods())
            {
                if (m.HasInstantiation || m.IsStaticConstructor || m.IsPInvoke || m.OwningType.IsDelegate && !m.IsConstructor) continue;
                if (m.GetTypicalMethodDefinition() is not EcmaMethod em) continue;
                bool isPublic = IsPublic(m);
                if (m.IsConstructor)
                {
                    if (inherited || b.IsGenericDefinition) continue;
                    if (!Wanted(qs, QKind.Ctor, ".ctor", false, isPublic)) continue;
                    r.Ctors.Add(MakeCtor(m, em));
                    continue;
                }
                if (inherited && IsPrivateAccess(em.Attributes)) continue;
                string sigKey = m.GetName() + "(" + string.Join(",", Enumerable.Range(0, m.Signature.Length).Select(i => m.Signature[i].ToString())) + ")";
                // (an override takes its slot from the base's method: declared in the derived type, virtual and not a new slot)
                if (m.IsVirtual && !m.IsNewSlot) declaredVirtual.Add(sigKey);
                if (inherited && m.IsVirtual && overriddenMethods.Contains(sigKey)) continue;
                bool wanted = Wanted(qs, QKind.Method, m.GetName(), m.Signature.IsStatic, isPublic) || propMethods.Contains(m);
                if (!wanted) continue;
                if (!Listable(m)) continue;
                r.Methods.Add(MakeMethod(m, em));
            }
            foreach (var k in declaredVirtual) overriddenMethods.Add(k);
        }
        // (a property whose accessors the method scan did not reach, from an inherited property: the accessors are added)
        foreach (var am in propMethods)
        {
            if (r.Methods.Any(x => x.Method == am) || am.GetTypicalMethodDefinition() is not EcmaMethod aem || !Listable(am)) continue;
            r.Methods.Add(MakeMethod(am, aem));
        }
        return r;
    }

    static MethodDesc? AccessorOf(TypeDesc owner, MethodDefinitionHandle h)
    {
        foreach (var m in owner.GetMethods()) if (m.GetTypicalMethodDefinition() is EcmaMethod em && em.Handle == h) return m;
        return null;
    }

    static int AccessBits(EcmaMethod em) => (em.Attributes & System.Reflection.MethodAttributes.MemberAccessMask) switch
    {
        System.Reflection.MethodAttributes.Public => 2,
        System.Reflection.MethodAttributes.Private => 32,
        System.Reflection.MethodAttributes.Family => 64,
        System.Reflection.MethodAttributes.Assembly => 128,
        System.Reflection.MethodAttributes.FamANDAssem => 64 | 128,
        System.Reflection.MethodAttributes.FamORAssem => 64,
        _ => 0,
    };

    /// <summary>A method a record can list: its types have ids (no pointers: a by-ref parameter has its element's id with a bit).</summary>
    static bool Listable(MethodDesc m)
    {
        if (m.OwningType.IsCanonicalSubtype(CanonicalFormKind.Any)) return false;
        bool Ok(TypeDesc p)
        {
            if (p.IsByRef) p = ((ByRefType)p).ParameterType;
            return !(p.IsPointer || p.IsFunctionPointer || p.ContainsSignatureVariables(treatGenericParameterLikeSignatureVariable: true) || p.IsByRef);
        }
        foreach (var p in m.Signature) if (!Ok(p)) return false;
        var rt = m.Signature.ReturnType;
        return rt.IsVoid || Ok(rt) && !rt.IsByRef;
    }

    // ------------------------------------------------------------------------------------------------ the entries

    FieldRecord MakeField(FieldDesc f, EcmaField ef)
    {
        Reflectable(f.FieldType); Reflectable(f.OwningType);
        if (!_fieldThunks.TryGetValue(f, out var thunk))
        {
            thunk = null;
            if (ReflectionThunk.CanAccess(f))
            {
                thunk = FunctionFor(ReflectionThunk.ForField(f));
                thunk.TableRoot = true;
            }
            _fieldThunks[f] = thunk;
        }
        var fa = ef.Attributes;
        int flags = (f.IsStatic ? 1 : 0) | (fa & System.Reflection.FieldAttributes.FieldAccessMask) switch
        {
            System.Reflection.FieldAttributes.Public => 2,
            System.Reflection.FieldAttributes.Private => 32,
            System.Reflection.FieldAttributes.Family => 64,
            System.Reflection.FieldAttributes.Assembly => 128,
            System.Reflection.FieldAttributes.FamANDAssem => 64 | 128,
            System.Reflection.FieldAttributes.FamORAssem => 64,
            _ => 0,
        };
        if ((fa & System.Reflection.FieldAttributes.InitOnly) != 0) flags |= 16;
        // (the field's attributes as the metadata has them, in the high half: Meta.FieldAttrs)
        flags |= ((int)fa & 0xFFFF) << 16;
        return new FieldRecord(f, thunk, flags, MemberAttributes(ef.Module, ef.MetadataReader.GetFieldDefinition(ef.Handle).GetCustomAttributes()));
    }

    MethodRecord MakeMethod(MethodDesc m, EcmaMethod em)
    {
        Reflectable(m.OwningType);
        Reflectable(m.Signature.ReturnType.IsVoid ? m.OwningType : m.Signature.ReturnType.IsByRef ? ((ByRefType)m.Signature.ReturnType).ParameterType : m.Signature.ReturnType);
        var pi = ParamInfoOf(m);
        foreach (var p in pi.Types) Reflectable(p);
        WasmFunction? thunk = null;
        if (RecordableSignature(m) && !(m.IsAbstract && m.Signature.IsStatic))
        {
            if (!_methodThunks.TryGetValue(m, out thunk)) { thunk = MethodInvokeThunk(m); _methodThunks[m] = thunk; }
        }
        return new MethodRecord(m, m.GetName(), pi, thunk, MemberAttributes(em.Module, em.MetadataReader.GetMethodDefinition(em.Handle).GetCustomAttributes()));
    }

    CtorRecord MakeCtor(MethodDesc c, EcmaMethod em)
    {
        Reflectable(c.OwningType);
        var pi = ParamInfoOf(c);
        foreach (var p in pi.Types) Reflectable(p);
        WasmFunction? thunk = null;
        if (!c.OwningType.IsCanonicalSubtype(CanonicalFormKind.Any) && Enumerable.Range(0, c.Signature.Length).All(i => Plain(c.Signature[i]) && !c.Signature[i].ContainsSignatureVariables(treatGenericParameterLikeSignatureVariable: true))
            && c.OwningType is MetadataType { IsAbstract: false, IsByRefLike: false } && !c.OwningType.IsDelegate && !c.OwningType.IsString)
        {
            if (!_ctorThunks.TryGetValue(c, out thunk))
            {
                thunk = FunctionFor(ReflectionThunk.ForCtor(c));
                thunk.TableRoot = true;
                _ctorThunks[c] = thunk;
            }
        }
        return new CtorRecord(c, pi, thunk, MemberAttributes(em.Module, em.MetadataReader.GetMethodDefinition(em.Handle).GetCustomAttributes()));
    }

    /// <summary>The parameters of a method from its metadata: names, types (with the by-ref bits) and default values.</summary>
    static ParamInfo ParamInfoOf(MethodDesc m)
    {
        int n = m.Signature.Length;
        var names = new string[n];
        var bits = new int[n];
        var defaults = new (int, long, string?)[n];
        var types = new TypeDesc[n];
        Array.Fill(names, "");
        for (int i = 0; i < n; i++)
        {
            var p = m.Signature[i];
            if (p.IsByRef) { bits[i] |= MetaByRef; p = ((ByRefType)p).ParameterType; }
            types[i] = p;
        }
        if (m.GetTypicalMethodDefinition() is EcmaMethod em)
        {
            var md = em.MetadataReader;
            foreach (var ph in md.GetMethodDefinition(em.Handle).GetParameters())
            {
                var p = md.GetParameter(ph);
                if (p.SequenceNumber < 1 || p.SequenceNumber > n) continue;
                int i = p.SequenceNumber - 1;
                if (!p.Name.IsNil) names[i] = md.GetString(p.Name);
                if ((p.Attributes & System.Reflection.ParameterAttributes.Out) != 0 && (bits[i] & MetaByRef) != 0) bits[i] |= MetaParamOut;
                if ((p.Attributes & System.Reflection.ParameterAttributes.In) != 0 && (bits[i] & MetaByRef) != 0) bits[i] |= MetaParamIn;
                if ((p.Attributes & System.Reflection.ParameterAttributes.HasDefault) != 0 && !p.GetDefaultValue().IsNil)
                {
                    var k = md.GetConstant(p.GetDefaultValue());
                    var r = md.GetBlobReader(k.Value);
                    int kind; long v = 0; string? text = null;
                    switch (k.TypeCode)
                    {
                        case ConstantTypeCode.NullReference: kind = 1; break;
                        case ConstantTypeCode.Boolean: kind = 2; v = r.ReadBoolean() ? 1 : 0; break;
                        case ConstantTypeCode.Char: kind = 3; v = r.ReadChar(); break;
                        case ConstantTypeCode.SByte: kind = 4; v = r.ReadSByte(); break;
                        case ConstantTypeCode.Byte: kind = 5; v = r.ReadByte(); break;
                        case ConstantTypeCode.Int16: kind = 6; v = r.ReadInt16(); break;
                        case ConstantTypeCode.UInt16: kind = 7; v = r.ReadUInt16(); break;
                        case ConstantTypeCode.Int32: kind = 8; v = r.ReadInt32(); break;
                        case ConstantTypeCode.UInt32: kind = 9; v = r.ReadUInt32(); break;
                        case ConstantTypeCode.Int64: kind = 10; v = r.ReadInt64(); break;
                        case ConstantTypeCode.UInt64: kind = 11; v = unchecked((long)r.ReadUInt64()); break;
                        case ConstantTypeCode.Single: kind = 12; v = BitConverter.SingleToInt32Bits(r.ReadSingle()); break;
                        case ConstantTypeCode.Double: kind = 13; v = BitConverter.DoubleToInt64Bits(r.ReadDouble()); break;
                        case ConstantTypeCode.String: kind = 14; text = r.ReadUTF16(r.Length); break;
                        default: kind = 0; break;
                    }
                    if (kind != 0 && types[i].IsEnum) kind |= 0x100;
                    defaults[i] = (kind, v, text);
                }
            }
        }
        return new ParamInfo(names, types, bits, defaults);
    }

    /// <summary>The attributes of a member an attribute query can ask for, with their factories (the rule of a type's:
    /// the type of the attribute, or a base of it, is asked for).</summary>
    List<(TypeDesc Type, WasmFunction Factory)> MemberAttributes(EcmaModule m, CustomAttributeHandleCollection handles)
    {
        var list = new List<(TypeDesc, WasmFunction)>();
        if (handles.Count == 0) return list;
        var md = m.MetadataReader;
        bool anyType = NoFactsGathered() || Facts.AttributeQueryUnknownType;
        foreach (var h in handles)
        {
            var ca = md.GetCustomAttribute(h);
            if (m.GetObject(ca.Constructor, NotFoundBehavior.ReturnNull) is not MethodDesc ctor) continue;
            var at = ctor.OwningType;
            bool wanted = anyType;
            for (var b = at; b != null && !wanted && !b.IsObject; b = b.BaseType) if (Facts.AttributeQueryTypes.Contains(b)) wanted = true;
            if (!wanted) continue;
            var f = AttributeFactory(m, ca, ctor);
            if (f == null) continue;
            list.Add((at, f));
        }
        return list;
    }

    // ------------------------------------------------------------------------------------------------ method thunks

    /// <summary>A method whose signature the thunk can call: no by-ref, pointer or ref-like parameter or result, no
    /// signature variables (the same as a delegate's Invoke: DelegateThunks.cs).</summary>
    static bool RecordableSignature(MethodDesc m)
    {
        if (m.OwningType.IsCanonicalSubtype(CanonicalFormKind.Any) || m.Signature.ReturnType.ContainsSignatureVariables(treatGenericParameterLikeSignatureVariable: true)) return false;
        if (m.OwningType is DefType { IsByRefLike: true } && !m.Signature.IsStatic) return false;
        foreach (var p in m.Signature) if (!Plain(p) || p.ContainsSignatureVariables(treatGenericParameterLikeSignatureVariable: true)) return false;
        return Plain(m.Signature.ReturnType) || m.Signature.ReturnType.IsVoid;
    }

    /// <summary>The flags a record entry carries (Meta.cs: FStatic 1, FPublic 2, FVirtual 4, FAbstract 8, FPrivate 32,
    /// FFamily 64, FAssembly 128, special name 1 &lt;&lt; 13, final 1 &lt;&lt; 14, new slot 1 &lt;&lt; 15).</summary>
    static int MethodFlagsOf(MethodDesc m)
    {
        int f = 0;
        if (m.Signature.IsStatic) f |= 1;
        if (m.IsVirtual) f |= 4;
        if (m.IsAbstract) f |= 8;
        if (m.GetTypicalMethodDefinition() is EcmaMethod em)
        {
            f |= AccessBits(em);
            if ((em.Attributes & System.Reflection.MethodAttributes.SpecialName) != 0) f |= 1 << 13;
            if ((em.Attributes & System.Reflection.MethodAttributes.Final) != 0) f |= 1 << 14;
            if ((em.Attributes & System.Reflection.MethodAttributes.NewSlot) != 0) f |= 1 << 15;
            // (an event's accessors: GetEvents pairs them)
            if ((em.Attributes & System.Reflection.MethodAttributes.SpecialName) != 0 && m.GetName() is { } n && (n.StartsWith("add_", StringComparison.Ordinal) || n.StartsWith("remove_", StringComparison.Ordinal))
                && IsEventAccessor(em)) f |= 1 << 12;
        }
        if (m.IsFinal) f |= 1 << 14;
        if (m.IsNewSlot) f |= 1 << 15;
        return f;
    }

    static bool IsEventAccessor(EcmaMethod em)
    {
        var md = em.MetadataReader;
        var type = md.GetTypeDefinition(md.GetMethodDefinition(em.Handle).GetDeclaringType());
        foreach (var eh in type.GetEvents())
        {
            var acc = md.GetEventDefinition(eh).GetAccessors();
            if (acc.Adder == em.Handle || acc.Remover == em.Handle) return true;
        }
        return false;
    }

    /// <summary>The invoke thunk of a method: (target, args: object[]) -> the result boxed (null for void). Like the
    /// delegate's dynamic thunk (DelegateThunks.cs DynamicThunk): the target first (a value type's box data for an
    /// instance method), then the arguments unboxed from the array, the struct result's buffer last. A static method
    /// runs its class constructor first; a virtual one is called through its dispatch.</summary>
    WasmFunction MethodInvokeThunk(MethodDesc m)
    {
        var sig = m.Signature;
        var f = Module.AddFunction("method invoke thunk " + m, ThunkType);
        f.TableRoot = true; // (called through the table: the record names its slot)
        var e = new Emitter(f);
        int n = sig.Length;
        var rt = sig.ReturnType;
        bool isStatic = sig.IsStatic;
        Constructed(m.OwningType);
        if (isStatic) CctorCheckForCall(e, m);
        if (!isStatic)
        {
            e.Get(0);
            if (m.OwningType.IsValueType) { e.I32(IlContext.ObjectHeader); e.Op(WOp.I32Add); }
        }
        var copies = new List<int>();
        for (int i = 0; i < n; i++)
        {
            var pt = sig[i];
            e.Get(1); e.Load(WOp.I32Load, ElemDataOffset + 4 * i);
            if (Kinds.Of(pt) == VK.Ref) continue;
            e.Call(UnboxFn(pt));
            e.I32(IlContext.ObjectHeader); e.Op(WOp.I32Add);
            if (Kinds.Of(pt) != VK.Struct) { LoadTyped(e, pt, 0); continue; }
            // (a struct argument: a copy, so the callee's own writes stay off the boxed value)
            Constructed(pt);
            int src = e.AddLocal(ValType.I32), copy = e.AddLocal(ValType.I32);
            e.Set(src);
            e.I32(IlContext.ObjectHeader + Math.Max(4, Kinds.SizeOf(pt))); e.Tid(TypeId(pt)); e.Call(Rt.AllocObject); e.Set(copy);
            e.Get(copy); e.I32(IlContext.ObjectHeader); e.Op(WOp.I32Add); e.Get(src); e.I32(SizeOfStructOf(pt)); e.Emit(WOp.MemoryCopy);
            if (Kinds.Counted(pt)) { e.Get(copy); e.I32(IlContext.ObjectHeader); e.Op(WOp.I32Add); e.Call(Rt.RetainStruct(pt)); }
            copies.Add(copy);
            e.Get(copy); e.I32(IlContext.ObjectHeader); e.Op(WOp.I32Add);
        }
        int resBox = -1;
        if (Kinds.Of(rt) == VK.Struct && !rt.IsVoid)
        {
            Constructed(rt);
            resBox = e.AddLocal(ValType.I32);
            e.I32(IlContext.ObjectHeader + Math.Max(4, Kinds.SizeOf(rt))); e.Tid(TypeId(rt)); e.Call(Rt.AllocObject); e.Set(resBox);
            e.Get(resBox); e.I32(IlContext.ObjectHeader); e.Op(WOp.I32Add);
        }
        e.Call(!isStatic && m.IsVirtual && !m.IsFinal ? DispatchFor(m) : FunctionFor(m));
        int res = -1;
        if (rt.IsVoid || resBox >= 0) { }
        else if (Kinds.Of(rt) == VK.Ref) { res = e.AddLocal(ValType.I32); e.Set(res); }
        else
        {
            int v = e.AddLocal(FunctionLowering.ValOf(Kinds.Of(rt)));
            e.Set(v);
            Constructed(rt);
            res = e.AddLocal(ValType.I32);
            e.I32(IlContext.ObjectHeader + Math.Max(4, Kinds.SizeOf(rt))); e.Tid(TypeId(rt)); e.Call(Rt.AllocObject); e.Set(res);
            e.Get(res); e.I32(IlContext.ObjectHeader); e.Op(WOp.I32Add); e.Get(v); StoreTyped(e, rt, 0);
        }
        foreach (int c in copies) { e.Get(c); e.Call(Rt.Release); }
        if (rt.IsVoid) e.I32(0);
        else if (resBox >= 0) e.Get(resBox);
        else e.Get(res);
        e.Op(WOp.Return);
        return f;
    }

    // ------------------------------------------------------------------------------------------------ the tables

    /// <summary>The ints of a list, as a blob (null for an empty one).</summary>
    IAddress? IntList(IEnumerable<int> values)
    {
        var l = values.ToList();
        return l.Count == 0 ? null : DataBlob([.. l.SelectMany(BitConverter.GetBytes)], 4);
    }

    IAddress? AttrList(List<(TypeDesc Type, WasmFunction Factory)> attrs, Func<TypeDesc, int> final)
        => attrs.Count == 0 ? null : DataBlob([.. attrs.SelectMany(a => new[] { final(a.Type), Module.TableSlot(a.Factory) + 1 }).SelectMany(BitConverter.GetBytes)], 4);

    /// <summary>The parameters' type words, names and defaults of an entry (relocations at the words given).</summary>
    void ParamWords(ParamInfo pi, Func<TypeDesc, int> final, int at, int typesWord, int namesWord, List<(int, IAddress)> relocs)
    {
        int n = pi.Types.Length;
        if (n == 0) return;
        relocs.Add((at + typesWord * 4, DataBlob([.. Enumerable.Range(0, n).Select(i => final(pi.Types[i]) | pi.Bits[i]).SelectMany(BitConverter.GetBytes)], 4)));
        relocs.Add((at + namesWord * 4, DataBlob([.. Enumerable.Range(0, n).SelectMany(_ => BitConverter.GetBytes(0))], 4,
            Enumerable.Range(0, n).Select(i => (i * 4, (IAddress)StringLiteral(pi.Names[i]))).ToList())));
    }

    IAddress? DefaultsBlob(ParamInfo pi)
    {
        if (pi.Defaults.All(d => d.Kind == 0)) return null;
        var bytes = new List<byte>();
        var relocs = new List<(int, IAddress)>();
        foreach (var (kind, v, text) in pi.Defaults)
        {
            bytes.AddRange(BitConverter.GetBytes(kind));
            if (text != null) { relocs.Add((bytes.Count, StringLiteral(text))); bytes.AddRange(BitConverter.GetBytes(0)); }
            else bytes.AddRange(BitConverter.GetBytes((int)v));
            bytes.AddRange(BitConverter.GetBytes((int)(v >> 32)));
        }
        return DataBlob([.. bytes], 4, relocs);
    }

    static int TokenOf(MethodDesc m) => m.GetTypicalMethodDefinition() is EcmaMethod em ? MetadataTokens.GetToken(em.Handle) : 0;

    /// <summary>The type's members as the record's words: (nfields, fields, nprops, props, nmethods, methods, nctors, ctors).</summary>
    void MemberTables(TypeMembers ms, Func<TypeDesc, int> final, int[] words, List<(int, IAddress)> relocs)
    {
        if (ms.Fields.Count > 0)
        {
            var bytes = new List<byte>();
            var rl = new List<(int, IAddress)>();
            foreach (var fr in ms.Fields)
            {
                int at = bytes.Count;
                var w = new int[FieldEntryWords];
                w[1] = final(fr.Field.FieldType); w[2] = fr.Flags; w[3] = fr.Thunk != null ? Module.TableSlot(fr.Thunk) + 1 : 0;
                w[4] = final(fr.Field.OwningType); w[5] = fr.Attrs.Count;
                w[7] = fr.Field.GetTypicalFieldDefinition() is EcmaField ef ? MetadataTokens.GetToken(ef.Handle) : 0;
                rl.Add((at, StringLiteral(fr.Field.GetName())));
                if (AttrList(fr.Attrs, final) is { } al) rl.Add((at + 6 * 4, al));
                foreach (var x in w) bytes.AddRange(BitConverter.GetBytes(x));
            }
            words[0] = ms.Fields.Count;
            relocs.Add((1 * 4, DataBlob([.. bytes], 4, rl)));
        }
        Blob? methodsBlob = null;
        if (ms.Methods.Count > 0)
        {
            var bytes = new List<byte>();
            var rl = new List<(int, IAddress)>();
            foreach (var r in ms.Methods)
            {
                int at = bytes.Count;
                var m = r.Method;
                var rt = m.Signature.ReturnType;
                var w = new int[MethodEntryWords];
                w[1] = rt.IsVoid ? -1 : final(rt.IsByRef ? ((ByRefType)rt).ParameterType : rt);
                w[2] = MethodFlagsOf(m);
                w[3] = r.Thunk != null ? Module.TableSlot(r.Thunk) + 1 : 0;
                w[4] = r.Params.Types.Length;
                w[7] = r.Attrs.Count;
                w[9] = final(m.OwningType);
                w[12] = TokenOf(m);
                rl.Add((at, StringLiteral(r.Name)));
                ParamWords(r.Params, final, at, 5, 6, rl);
                if (AttrList(r.Attrs, final) is { } al) rl.Add((at + 8 * 4, al));
                if (DefaultsBlob(r.Params) is { } db) rl.Add((at + 11 * 4, db));
                foreach (var x in w) bytes.AddRange(BitConverter.GetBytes(x));
            }
            words[4] = ms.Methods.Count;
            methodsBlob = DataBlob([.. bytes], 4, rl);
            relocs.Add((5 * 4, methodsBlob));
        }
        if (ms.Props.Count > 0)
        {
            var bytes = new List<byte>();
            var rl = new List<(int, IAddress)>();
            foreach (var pr in ms.Props)
            {
                int at = bytes.Count;
                var w = new int[PropEntryWords];
                w[1] = final(pr.Type); w[2] = pr.Flags;
                // (the accessors: their entries in the methods)
                if (pr.Get != null && ms.Methods.FindIndex(x => x.Method == pr.Get) is var gi and >= 0) rl.Add((at + 3 * 4, new LateAddr(() => methodsBlob!.Address + 4 * MethodEntryWords * gi)));
                if (pr.Set != null && ms.Methods.FindIndex(x => x.Method == pr.Set) is var si and >= 0) rl.Add((at + 4 * 4, new LateAddr(() => methodsBlob!.Address + 4 * MethodEntryWords * si)));
                w[5] = final(pr.Declaring); w[6] = pr.Attrs.Count; w[8] = pr.Token;
                rl.Add((at, StringLiteral(pr.Name)));
                if (AttrList(pr.Attrs, final) is { } al) rl.Add((at + 7 * 4, al));
                foreach (var x in w) bytes.AddRange(BitConverter.GetBytes(x));
            }
            words[2] = ms.Props.Count;
            relocs.Add((3 * 4, DataBlob([.. bytes], 4, rl)));
        }
        if (ms.Ctors.Count > 0)
        {
            var bytes = new List<byte>();
            var rl = new List<(int, IAddress)>();
            foreach (var cr in ms.Ctors)
            {
                int at = bytes.Count;
                var w = new int[CtorEntryWords];
                w[0] = MethodFlagsOf(cr.Ctor); w[1] = cr.Thunk != null ? Module.TableSlot(cr.Thunk) + 1 : 0;
                w[2] = cr.Params.Types.Length; w[5] = cr.Attrs.Count; w[7] = final(cr.Ctor.OwningType); w[9] = TokenOf(cr.Ctor);
                ParamWords(cr.Params, final, at, 3, 4, rl);
                if (AttrList(cr.Attrs, final) is { } al) rl.Add((at + 6 * 4, al));
                if (DefaultsBlob(cr.Params) is { } db) rl.Add((at + 8 * 4, db));
                foreach (var x in w) bytes.AddRange(BitConverter.GetBytes(x));
            }
            words[6] = ms.Ctors.Count;
            relocs.Add((7 * 4, DataBlob([.. bytes], 4, rl)));
        }
    }
}
