#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using Il2Native.IL.Ir;
using Il2Native.IL.Types;
using Internal.IL;
using Internal.TypeSystem;

namespace Il2Native.IL.Reach;

/// <summary>What the whole program knows when a method is imported: the substitutions and the feature switches, the
/// calls that evaluate at compile time, and the round before's facts (RoundFacts). A method is imported, its constant
/// propagation run with these, and, when it decides a branch or a call, imported again with the facts (Importer's
/// ImportFacts), so what can never run is never imported and what it calls is never reached (IL2NATIVE_NO_SCCP=1: one
/// import, as before, and one round). Each import also records this round's facts for the next.</summary>
public sealed class ProgramFacts : ISccpOracle
{
    public static readonly bool Off = Environment.GetEnvironmentVariable("IL2NATIVE_NO_SCCP") == "1";
    static readonly bool s_noModeRead = Environment.GetEnvironmentVariable("IL2NATIVE_NO_MODE_READ") == "1";
    public readonly Substitutions Substitutions;
    internal ResourceStrings Resources { get; }
    readonly DefinitionSources? _sources;
    public readonly PureCalls Pure;
    /// <summary>The round before's facts (null in the first round).</summary>
    public RoundFacts? Previous;
    /// <summary>Imports kept (IL2NATIVE_NO_IMPORT_CACHE=1: none) across rounds (shared by the rounds of one compilation).</summary>
    public ImportCache? Cache;

    // this round's
    readonly HashSet<FieldDesc> _written = [];
    readonly Dictionary<MethodDesc, Val[]> _args = new();
    readonly HashSet<MethodDesc> _indirect = [];
    readonly Dictionary<MethodDesc, HashSet<MethodDesc>> _directCallees = new();

    public ProgramFacts() : this(new Substitutions(), null) { }
    internal ProgramFacts(Substitutions substitutions, ResourceStrings? resources, DefinitionSources? sources = null)
    {
        Substitutions = substitutions;
        _sources = sources;
        Resources = resources ?? new ResourceStrings(substitutions);
        Pure = new PureCalls(substitutions, Resources);
    }

    /// <summary>The idioms (Lower/ConsoleIdiom.cs) are not applied (IdiomDataflowChecks: the same program with and without them).</summary>
    public bool NoIdioms;
    static readonly string? s_argTrace = Environment.GetEnvironmentVariable("IL2NATIVE_IL_ARG_TRACE") is { Length: > 0 } at ? at : null;
    internal static bool TraceArgumentOf(MethodDesc method) => s_argTrace != null && method.ToString()!.Contains(s_argTrace, StringComparison.Ordinal);
    MethodDesc? _curSummary;
    internal static string? FieldTrace => s_fieldTrace;
    static readonly string? s_fieldTrace = Environment.GetEnvironmentVariable("IL2NATIVE_IL_FIELD_TRACE") is { Length: > 0 } ft ? ft : null;

    /// <summary>A method imported: the importer, the constant propagation with these facts, and when it decided a
    /// branch or a call, the import again with them. Nothing of this round's facts is written here: the summary
    /// (Memory/Summary.cs) carries what the constant propagation saw, and <see cref="Merge"/> records it when lowering
    /// reaches the method (the reach phase imports before lowering, in an order of its own).</summary>
    /// <summary>The plugins' hooks (Plugins/Rewrite.cs), applied to every body imported here, before it is summarized;
    /// null without plugins.</summary>
    public Func<MethodDesc, Body, Body>? Rewrite;

    Body Imported(MethodDesc m, MethodIL il, ref MethodSourceShape? source, ImportObservations? observations, ImportFacts? facts = null)
    {
        var body = Importer.Import(m, il, source ??= _sources?.Read(il) ?? MethodSourceShape.Read(il), facts, Resources, observations, Substitutions.IntrinsicInputs);
        return Rewrite is { } rewrite ? rewrite(m, body) : body;
    }

    public Body Import(MethodDesc m, MethodIL il, Il2Native.IL.Memory.IReachHost host,
        out Il2Native.IL.Memory.MethodSummary? summary, out ImportFacts? facts) => Import(m, il, host, out summary, out facts, null);

    internal Body Import(MethodDesc m, MethodIL il, Il2Native.IL.Memory.IReachHost host,
        out Il2Native.IL.Memory.MethodSummary? summary, out ImportFacts? facts, ImportObservations? observations)
    {
        summary = null;
        facts = null;
        MethodSourceShape? source = null;
        // (the round before imported it with facts that answer every read it made as these do: the same import)
        if (!Off && Cache != null && Previous != null && Cache.Hit(m, Previous) is { } hit)
        {
            summary = hit.Summary; facts = hit.Facts;
            // (the same answers as when it was kept: the same idiom decisions)
            var kept = Imported(m, il, ref source, observations, facts);
            if (!NoIdioms) Il2Native.IL.Lower.ConsoleIdiom.Apply(kept, Previous, observations);
            return kept;
        }
        // (the view's mode is the first read: with the same answers an optimistic view (the engine's live one) and a final one
        // (lowering's) can decide differently (no implementation yet: Top, or unknown), so a stored entry answers only a view
        // of its mode; lowering's reuse of the engine's imports in memory (ImportCache.KeptInMemory) passes over it, as it
        // always did. The cache job's verify: G.Pick<__Canon>'s branches. IL2NATIVE_NO_MODE_READ=1: not recorded)
        var log = !Off && Cache != null && Previous != null ? new List<(char, object, int, string)>() : null;
        if (log != null && !s_noModeRead) log.Add(('o', m, 0, Previous!.Optimistic ? "1" : "0"));
        var body = Imported(m, il, ref source, observations);
        // (a shape the program's facts let the compiler lower: the console idiom (Lower/ConsoleIdiom.cs); its reads of the
        // facts are recorded with the constant propagation's)
        if (log != null) Previous!.SetLog(log);
        try { if (!Off && !NoIdioms) Il2Native.IL.Lower.ConsoleIdiom.Apply(body, Previous, observations); }
        finally { if (log != null) Previous!.SetLog(null); }
        if (Off) { summary = Il2Native.IL.Memory.MethodSummary.Build(m, null, null, body, host); return body; }
        if (log != null) Previous!.SetLog(log);
        Sccp s;
        try { s = Sccp.Solve(body, this); }
        finally { if (log != null) Previous!.SetLog(null); }
        if (observations != null && Previous != null) observations.FirstAnalysis = (body, s);
        // (set before the second import: when it throws, the caller still records what the first one saw)
        summary = Il2Native.IL.Memory.MethodSummary.FromConstants(m, body, s);
        facts = Sccp.Facts(body, s, Resources);
        var final = body;
        // (a decision to import with; the dispatch sites alone (ImportFacts.Sites) are no decision)
        if (facts is { IsEmpty: false })
        {
            final = Imported(m, il, ref source, observations, facts);
            if (log != null) Previous!.SetLog(log);
            try { if (!NoIdioms) Il2Native.IL.Lower.ConsoleIdiom.Apply(final, Previous, observations); }
            finally { if (log != null) Previous!.SetLog(null); }
        }
        summary.AddEdges(final, host);
        if (log != null) Cache!.Put(m, log, facts, summary);
        return final;
    }

    /// <summary>This round's facts from one method's summary: what each import recorded before the phase split, in the
    /// same order (each kind of fact in node order).</summary>
    public void Merge(Il2Native.IL.Memory.MethodSummary sum)
    {
        if (Off) return;
        var m = sum.Method; _curSummary = m;
        _directCallees[m] = sum.Direct;
        // (a P/Invoke the runtime serves is a direct call of the runtime's method with the same arguments: its
        // arguments meet there, and the caller's lowering calls it directly, NativeFunction)
        if (Native != null && !s_noNativeFacts)
            foreach (var (c, args) in sum.ArgMeets)
                if (Opaque(c) && Native(c) is { } nt && nt.Signature.Length == c.Signature.Length && nt.Signature.IsStatic == c.Signature.IsStatic)
                {
                    if (sum.Direct.Contains(c) && !_directCallees[m].Contains(nt)) _directCallees[m] = new HashSet<MethodDesc>(_directCallees[m]) { nt };
                    Meet(nt, args);
                }
        foreach (var (f, v, address) in sum.FieldStores)
        {
            var had = _fields.TryGetValue(f, out var fv);
            var nv = address ? Val.Bottom : had ? Val.Meet(fv, v) : v;
            if (s_fieldTrace != null && f.ToString()!.Contains(s_fieldTrace)) Console.Error.WriteLine($"store {f} in {m}: {v}{(address ? " (address)" : "")} -> {nv}");
            _fields[f] = nv;
        }
        foreach (var f in sum.StaticsWritten)
        {
            bool a1 = _written.Add(f), a2 = _written.Add(f.GetTypicalFieldDefinition());
        }
        foreach (var t in sum.TypeObjects) TypeObjects.Add(t);
        foreach (var fm in sum.FunctionPointers) MarkIndirect(fm);
        foreach (var t in sum.ArrayElementTypes) ArrayElementTypes.Add(t);
        foreach (var t in sum.EmitTypes) EmitTypes.Add(t);
        ArrayElementUnknown |= sum.ArrayElementUnknown;
        foreach (var t in sum.AttributeQueryTargets) AttributeQueryTargets.Add(t);
        foreach (var t in sum.AttributeQueryTypes) AttributeQueryTypes.Add(t);
        foreach (var t in sum.MarshalTargets) MarshalTargets.Add(t);
        MarshalUnknown |= sum.MarshalUnknown;
        AttributeQueryUnknownTarget |= sum.AttributeQueryUnknownTarget;
        AttributeQueryUnknownType |= sum.AttributeQueryUnknownType;
        if (sum.Flow != null) { Flow.Add(sum.Flow); foreach (var nt in sum.Flow.NamedTypes) { TypeObjects.Add(nt); NamedTypes.Add(nt); } }
        foreach (var (c, args) in sum.ArgMeets) Meet(c, args);
        foreach (var t in sum.Aliased) _aliased.Add(t);
        var rv = sum.Return;
        if (rv is { } ret) _returns[m] = ret;
    }

    readonly Dictionary<MethodDesc, Val> _returns = new();
    /// <summary>The types typeof and ldtoken name in the code that can run (each a Type object the program can see).</summary>
    public readonly HashSet<TypeDesc> TypeObjects = [];
    /// <summary>The types code that can run makes arrays of at run time, by name (typeof straight into
    /// Array.CreateInstance or MakeArrayType).</summary>
    public readonly HashSet<TypeDesc> ArrayElementTypes = [];
    /// <summary>The types code that can run names into a DynamicMethod's IL (Summary.EmitTypes): arrays and boxes of them are made at run time.</summary>
    public readonly HashSet<TypeDesc> EmitTypes = [];
    /// <summary>Code that can run makes an array of a Type that is not a typeof (Array.CreateInstance, MakeArrayType): the element type may be any.</summary>
    public bool ArrayElementUnknown;
    /// <summary>The Type objects the code that can run asks attributes of (the first argument of a query), and the
    /// attribute types it asks for (a Type or generic argument naming an attribute type). The Unknown flags: a query
    /// whose Type is not one the code names (any type, or any attribute type).</summary>
    public readonly HashSet<TypeDesc> AttributeQueryTargets = [];
    public readonly HashSet<TypeDesc> AttributeQueryTypes = [];
    public bool AttributeQueryUnknownTarget, AttributeQueryUnknownType;

    /// <summary>Whether `set` holds the attribute type `at` or one of its bases, or the generic definition of one of them (a query
    /// whose filter is an open generic, typeof(TagAttribute&lt;&gt;), matches every constructed instance and what derives from one).</summary>
    public static bool ContainsInChain(HashSet<TypeDesc> set, TypeDesc at, TypeDesc? except = null)
    {
        for (var b = at; b != null && !b.IsObject; b = b.BaseType)
        {
            if (b != except && set.Contains(b)) return true;
            if (b is MetadataType { HasInstantiation: true, IsGenericDefinition: false } && set.Contains(b.GetTypeDefinition())) return true;
        }
        return false;
    }
    /// <summary>The types the program's marshalling calls (Marshal.SizeOf, OffsetOf, StructureToPtr, PtrToStructure,
    /// DestroyStructure) name; MarshalUnknown when a call's type is not one the code names (any type then).</summary>
    public readonly HashSet<TypeDesc> MarshalTargets = [];
    public bool MarshalUnknown;
    /// <summary>Type flow (SPEC 4.3): where the Type values of the code that can run go, and its reflection calls.</summary>
    public readonly FlowSolver Flow = new();
    /// <summary>The types Type.GetType("name") with a constant name finds: Type objects the program can get (like typeof's).</summary>
    public readonly HashSet<TypeDesc> NamedTypes = [];
    /// <summary>A method reached other than by the calls the propagation saw (its parameters' values are not known).</summary>
    public bool IsIndirect(MethodDesc m) => _indirect.Contains(m);
    readonly Dictionary<FieldDesc, Val> _fields = new();

    public Val InstanceField(Node load) => Previous != null && load.X is FieldDesc f ? Previous.Field(f) : Val.Bottom;

    /// <summary>A method whose IL is not what runs: an intrinsic (il2native's or upstream's), an import, a P/Invoke or an
    /// internal call. Its IL says nothing about its value.</summary>
    internal static bool Opaque(MethodDesc m) => m.GetTypicalMethodDefinition() is not Internal.TypeSystem.Ecma.EcmaMethod em || em.IsPInvoke || em.IsInternalCall
        || em.HasCustomAttribute("Il2Native.Runtime", "IntrinsicAttribute") || em.HasCustomAttribute("Il2Native.Runtime", "ImportAttribute")
        || em.HasCustomAttribute("System.Runtime.CompilerServices", "IntrinsicAttribute") || Il2Native.IL.Lower.IlCompiler.IsUpstreamIntrinsic(m);

    /// <summary>The implementation a virtual slot has on an object of this exact type (the compiler's dispatch).</summary>
    public Func<TypeDesc, MethodDesc, MethodDesc?>? Resolve;

    /// <summary>IL2NATIVE_NO_EXACT_DEVIRT=1: a virtual call on a receiver of a known exact type stays a dispatch (its value is still
    /// the one implementation's, once the slot's dispatch finds it).</summary>
    public static bool NoExactDevirt = Environment.GetEnvironmentVariable("IL2NATIVE_NO_EXACT_DEVIRT") == "1";
    /// <summary>IL2NATIVE_NO_GETTYPE_EXACT=1: GetType() of an object of no known type is any reference, not a RuntimeType.</summary>
    public static readonly bool NoGetTypeExact = Environment.GetEnvironmentVariable("IL2NATIVE_NO_GETTYPE_EXACT") == "1";
    /// <summary>IL2NATIVE_EXACT_DEVIRT_BREAK=1 (SPEC 7 twin, the rule broken): a call whose receiver's exact class is known
    /// goes to the method as declared, not to that class's implementation (f767 fails). IL2NATIVE_GETTYPE_EXACT_BREAK=1:
    /// GetType()'s value is taken as a string, not a RuntimeType (f767 fails).</summary>
    static readonly bool s_exactDevirtBreak = Environment.GetEnvironmentVariable("IL2NATIVE_EXACT_DEVIRT_BREAK") == "1";
    static readonly bool s_getTypeExactBreak = Environment.GetEnvironmentVariable("IL2NATIVE_GETTYPE_EXACT_BREAK") == "1";

    /// <summary>Devirtualization by exact type (NativeAOT's devirtualization of a call whose receiver's exact type is known, inside
    /// the engine): a virtual or interface call whose receiver the values know to be an object of one exact class (a new
    /// object, a literal, a Type object: always a RuntimeType) calls that class's implementation directly (ImportFacts.Devirt):
    /// the call keeps its null check (a no-op on a receiver known not null), and the slot is not dispatched by it, so the implementations of the other constructed types
    /// are not reached through it (an exception's default message, GetType().ToString(), no longer compiles every type's
    /// ToString). Only in the engine and lowering's final view (RoundFacts.Current), whose import facts both read it.
    /// Not a generic virtual method, a value type's, an abstract one, nor anything shared or open.</summary>
    public MethodDesc? Devirtualize(Node call, Val[] args)
    {
        if (NoExactDevirt || RoundFacts.Current == null || (CallKind)call.Sub == CallKind.Direct || call.X is not MethodDesc m || args.Length == 0
            || m.Signature.IsStatic || m.HasInstantiation || Resolve == null) return null;
        if (ExactClass(args[0], m.Context) is not { } t) return null;
        if (t.ContainsSignatureVariables(treatGenericParameterLikeSignatureVariable: true) || t.IsCanonicalSubtype(CanonicalFormKind.Any)
            || m.OwningType.ContainsSignatureVariables(treatGenericParameterLikeSignatureVariable: true) || m.OwningType.IsCanonicalSubtype(CanonicalFormKind.Any)) return null;
        if ((s_exactDevirtBreak ? m : Resolve(t, m)) is not { } one || one.IsAbstract || one.OwningType.IsValueType || one.HasInstantiation
            || one.OwningType.IsCanonicalSubtype(CanonicalFormKind.Any) || one.Signature.Length != m.Signature.Length) return null;
        return one;
    }

    /// <summary>The exact class of a reference the values know not null: an object of exactly that type; a Type object is a
    /// RuntimeType. Not null-or-that-type (Typed): a receiver's cell goes from null to Typed as it descends, and its dispatch
    /// would go from a slot use to a direct call, losing an edge (a source must be monotone); from Top it goes to an exact
    /// object, then to anything, so its edges go from none (MethodSource.ExecutableCalls) to the direct call to the slot.</summary>
    internal static TypeDesc? ExactClass(Val v, TypeSystemContext ctx)
    {
        if (v.State != Val.S.NonNull) return null;
        if (v.Type is { IsValueType: false } t && !t.IsInterface) return t;
        if (v.Type == null && v.Obj is TypeDesc) return RuntimeTypeOf(ctx);
        if (v.Type == null && v.Obj is string) return ctx.GetWellKnownType(WellKnownType.String);
        return null;
    }

    static TypeDesc? RuntimeTypeOf(TypeSystemContext ctx) => ctx.SystemModule.GetType("System"u8, "RuntimeType"u8, throwIfNotFound: false);
    /// <summary>The runtime's method that serves a P/Invoke or an internal call (il2native.natives.txt), or null: its
    /// arguments and value are the call's. Off by default (IL2NATIVE_NATIVE_FACTS=1 to use them: they pay only with more
    /// rounds than the default six).</summary>
    public Func<MethodDesc, MethodDesc?>? Native;
    /// <summary>Native facts are on in the dataflow engine unless IL2NATIVE_NO_NATIVE_FACTS=1.</summary>
    /// <summary>IL2NATIVE_DEVIRT_VALUES_BREAK=1 (test switch, the rule broken): a virtual call's value is its first
    /// implementation's, not every implementation's met.</summary>
    static readonly bool s_typeObjectsBreak = Environment.GetEnvironmentVariable("IL2NATIVE_TYPE_OBJECTS_BREAK") == "1";
    static readonly bool s_devirtValuesBreak = Environment.GetEnvironmentVariable("IL2NATIVE_DEVIRT_VALUES_BREAK") == "1";
    internal static readonly bool NoNativeFactsAtAll = Environment.GetEnvironmentVariable("IL2NATIVE_NO_NATIVE_FACTS") == "1";
    static readonly bool s_noNativeFacts = Environment.GetEnvironmentVariable("IL2NATIVE_NO_NATIVE_FACTS") == "1" || Environment.GetEnvironmentVariable("IL2NATIVE_NATIVE_FACTS") != "1";

    /// <summary>A method's value: evaluated (pure, its own body under these arguments), or the round before's value at
    /// all its returns.</summary>
    /// <summary>A virtual call's implementation's value: ValueOf with the receiver an object (a struct's method on its box: its this
    /// is the box's data, not known); a is the arguments' copy, made at the first implementation PureCalls may evaluate.</summary>
    Val ImplValue(MethodDesc impl, Val[] args, ref Val[]? a)
    {
        if (a == null)
        {
            if (Pure.AlwaysImpure(impl)) return Previous != null && !Opaque(impl) ? Previous.Return(impl) : Val.Bottom;
            a = (Val[])args.Clone();
        }
        if (a.Length > 0) a[0] = impl.OwningType.IsValueType ? Val.Bottom : Val.NonNull;
        return ValueOf(impl, a);
    }

    Val ValueOf(MethodDesc impl, Val[] args)
    {
        var (pure, iv) = Pure.Evaluate(impl, args, valueOnly: true);
        if (pure && iv.IsConst) return iv;
        return Previous != null && !Opaque(impl) ? Previous.Return(impl) : Val.Bottom;
    }

    void Meet(MethodDesc m, Val[] args)
    {
        if (s_argTrace != null && m.ToString()!.Contains(s_argTrace)) Console.Error.WriteLine($"meet args of {m}: {string.Join(", ", args)} (in {_curSummary})");
        // (a copy: the summary's own array stays as the import made it, so a summary can be used again: ImportCache)
        if (!_args.TryGetValue(m, out var a)) { _args[m] = (Val[])args.Clone(); return; }
        bool changed = false;
        for (int i = 0; i < a.Length && i < args.Length; i++) { var nv = Val.Meet(a[i], args[i]); if (!nv.Equals(a[i])) { a[i] = nv; changed = true; } }
    }

    public bool IsDirectCallee(MethodDesc caller, MethodDesc m) => _directCallees.TryGetValue(caller, out var d) && d.Contains(m);

    public void MarkIndirect(MethodDesc m) { if (_indirect.Add(m)) { if (s_argTrace != null && m.ToString()!.Contains(s_argTrace)) Console.Error.WriteLine($"indirect {m}: {Environment.StackTrace}"); } }

    /// <summary>The IR inliner put a callee's body into the caller: the callee's own direct calls are the caller's now
    /// (their argument meets are in the callee's summary, merged too), so lowering them in the caller does not make
    /// their targets indirect.</summary>
    public void AddDirectCallees(MethodDesc caller, IEnumerable<MethodDesc> callees)
    {
        if (Off) return;
        var d = _directCallees.TryGetValue(caller, out var old) ? new HashSet<MethodDesc>(old) : [];
        d.UnionWith(callees);
        _directCallees[caller] = d;
    }

    /// <summary>This round's facts, for the next.</summary>
    readonly HashSet<TypeDesc> _aliased = [];

    public Val Arg(Body body, int index) => Previous?.Arg(body.Method, index) ?? Val.Bottom;

    static readonly bool s_noLazyArgs = Environment.GetEnvironmentVariable("IL2NATIVE_NO_LAZY_ARGS") == "1";
    static readonly bool s_noBottomImpl = Environment.GetEnvironmentVariable("IL2NATIVE_NO_BOTTOM_IMPL") == "1";
    public Val Call(Node call, Val[] args, out bool removable)
    {
        var v = Pure.CallValue(call, args, out removable);
        // (the live view: a pure static call's value under constant arguments is read only once the callee's own return is known. A
        // call whose arguments are constant now and not later reads the callee's return then, which is Top while the callee is not
        // reached: the value would rise, 0 to Top. So the call stays, its edge reaches the callee, and its value is Top until then.)
        if (Previous is { Optimistic: true } live && (v.State != Val.S.Bottom || removable) && call.X is MethodDesc pm && pm.Signature.IsStatic && !Opaque(pm)
            && !(pm.OwningType is MetadataType po && po.GetNamespace().StartsWith("Il2Native.Runtime", StringComparison.Ordinal)) && Substitutions.Method(pm) is not { HasValue: true } && !live.HasReturn(pm))
        { removable = false; return Val.Top; }
        if (v.State != Val.S.Bottom || removable || call.X is not MethodDesc m) return v;
        if (TypeObjectCall(m, args) is { } tv) { removable = true; return tv; }
        // (GetType() of any object: its Type object, always a RuntimeType, never null; the call stays (a null receiver throws))
        if (!NoGetTypeExact && !Sccp.s_noTypeObjects && RoundFacts.Current != null && IsObjectGetType(m) && RuntimeTypeOf(m.Context) is { } rtt) return Val.Exact(s_getTypeExactBreak ? m.Context.GetWellKnownType(WellKnownType.String) : rtt);
        if ((CallKind)call.Sub == CallKind.Direct)
        {
            if (Previous != null && Opaque(m) && Native?.Invoke(m) is { } nt && !Opaque(nt)) return Previous.Return(nt);
            return Previous != null && !Opaque(m) ? Previous.Return(m) : Val.Bottom;
        }
        if (RoundFacts.NoDevirtValues) return Val.Bottom;
        // (the live view: a virtual call on a receiver that is null now never returns, which is Top; a later receiver of a type is below it)
        if (Previous is { Optimistic: true } && args.Length > 0 && args[0].Equals(Val.Null)) return Val.Top;
        // (devirtualized by exact type: a direct call of the one implementation, which the import's edge reaches)
        if (Devirtualize(call, args) is { } dv) return Previous != null && !Opaque(dv) ? Previous.Return(dv) : Val.Bottom;
        // a virtual call on an object of a known exact type: its one implementation's value
        if (args.Length > 0 && args[0].Type is { IsValueType: false } exact && Resolve?.Invoke(exact, m) is { } one)
        {
            // (the live view: the exact type's implementation counts once the slot's dispatch has found it, so that a receiver
            // that later loses its exact type reads the same implementations plus more: the value only descends)
            if (Previous is { Optimistic: true } && !Previous.Implements(m, one)) return Val.Top;
            return ValueOf(one, args);
        }
        // (one copy for every implementation: ValueOf only reads it; made when one PureCalls may evaluate is met: the others'
        // value does not depend on the arguments. IL2NATIVE_NO_LAZY_ARGS=1: always made)
        Val[]? a = s_noLazyArgs ? (Val[])args.Clone() : null;
        // (an implementation whose value is Bottom whatever the arguments (one PureCalls refuses for any, whose return is Bottom:
        // both stay so, as facts only descend) makes the call's Bottom once the slot has it: asked first, through the coarse
        // Implements (a yes stays), so the slot's set is not read and its growth does not redo the import. The engine's view
        // only (serial; lowering's reads stay as they were). IL2NATIVE_NO_BOTTOM_IMPL=1: not)
        bool bottomFirst = !s_noBottomImpl && Previous != null;
        if (bottomFirst && Previous!.BottomImpls.TryGetValue(m, out var bi) && Previous.Implements(m, bi) && ImplValue(bi, args, ref a).State == Val.S.Bottom) return Val.Bottom;
        // otherwise every implementation over the types the round before constructed, with the same value
        if (Previous is { Optimistic: true } && Previous.Impls(m) is { Length: 0 }) return Val.Top;
        if (Previous != null && Previous.Impls(m) is { Length: > 0 } impls)
        {
            var r = Val.Top;
            foreach (var impl in impls)
            {
                var iv = ImplValue(impl, args, ref a);
                if (iv.State == Val.S.Bottom)
                {
                    if (bottomFirst && Pure.AlwaysImpure(impl)) Previous.BottomImpls.TryAdd(m, impl);
                    return Val.Bottom;
                }
                r = Val.Meet(r, iv);
                if (s_devirtValuesBreak) break;
            }
            return r;
        }
        return Val.Bottom;
    }

    /// <summary>GetType() of an object of a known exact type is that type's Type object; FullName, Name and Namespace of
    /// the Type object of a type whose name is plain (not generic, not an array, a pointer or a by-ref: the namespace,
    /// the containing types joined with '+', the name, as .NET's RuntimeType gives them) are its text. Both calls have
    /// no effect and the receiver is known not null, so they go (Sccp.Facts' Objects; IL2NATIVE_NO_TYPE_OBJECTS=1: not).</summary>
    static bool IsObjectGetType(MethodDesc m) => m.GetName() == "GetType" && m.Signature.Length == 0 && !m.Signature.IsStatic && m.OwningType.IsObject;

    static Val? TypeObjectCall(MethodDesc m, Val[] args)
    {
        if (!Sccp.s_noTypeObjects && GetTypeOfConstantName(m, args) is { } named) return named;
        if (Sccp.s_noTypeObjects || args.Length != 1 || m.Signature.Length != 0 || m.Signature.IsStatic) return null;
        if (m.OwningType is not MetadataType ot) return null;
        string owner = ot.GetNamespace() + "." + ot.GetName();
        if (owner == "System.Object" && m.GetName() == "GetType" && args[0].State == Val.S.NonNull && args[0].Type is MetadataType exact && args[0].Obj == null
            && !exact.IsNullable && !exact.ContainsSignatureVariables(treatGenericParameterLikeSignatureVariable: true) && !exact.IsCanonicalSubtype(Internal.TypeSystem.CanonicalFormKind.Any))
            return Val.TypeObject(exact);
        if (owner is "System.Type" or "System.RuntimeType" or "System.Reflection.MemberInfo" && args[0].Obj is MetadataType t && PlainName(t) is var (ns, name, full))
            return m.GetName() switch
            {
                "get_FullName" => Val.Object(full, null),
                "get_Name" => Val.Object(name, null),
                "get_Namespace" when ns != null => Val.Object(ns, null),
                _ => null,
            };
        return null;
    }

    /// <summary>Type.GetType(name[, throwOnError[, ignoreCase]]) of a constant name that names a type (FlowBuilder.FindType, the
    /// rule the type flow names it by, which makes it a type the program can ask for): that type's Type object, as the runtime's
    /// lookup (TypeInfo.GetTypeByName) would give it; the call has no other effect when it finds the type, so it goes, and with it
    /// the runtime's parser when no other call needs it. Not for a name ignoring case (two types may differ only in case: the
    /// runtime's table picks), nor for a by-ref or pointer type (no type object of its own here), an array that is not a vector or a generic instance (whose reflection data only the runtime's call makes), nor a name it finds nothing for
    /// (null or a TypeLoadException: the runtime's call).</summary>
    static Val? GetTypeOfConstantName(MethodDesc m, Val[] args)
    {
        if (!m.Signature.IsStatic || m.Signature.Length is < 1 or > 3 || args.Length != m.Signature.Length || !m.Signature[0].IsString || m.GetName() != "GetType"
            || m.OwningType is not MetadataType o || o.GetName() != "Type" || o.GetNamespace() != "System") return null;
        for (int i = 1; i < m.Signature.Length; i++) if (!m.Signature[i].IsWellKnownType(Internal.TypeSystem.WellKnownType.Boolean)) return null;
        if (args[0].Obj is not string name) return null;
        if (m.Signature.Length == 3 && !(args[2].IsConst && args[2].V == 0)) return null;
        if (FlowBuilder.FindType(m.Context, name) is not { } t || t.IsByRef || t.IsPointer || t.IsFunctionPointer
            || t.ContainsSignatureVariables(treatGenericParameterLikeSignatureVariable: true) || ContainsByRefOrPointer(t)) return null;
        return Val.TypeObject(t);

        // (a by-ref or a pointer anywhere, or a generic instance: an instance a name gives may be one the program never makes,
        // whose type object has no reflection data of its own here (its name, its arguments); the runtime's call makes it whole)
        static bool ContainsByRefOrPointer(TypeDesc t)
        {
            // (an array that is not a vector too: its Type object is the one the runtime's array tables give (TypeInfo.MdArrays, a made array's),
            // which a type the code only names is not: Type.GetType("Pear[,]") must be typeof(Pear).MakeArrayType(2))
            if (t is Internal.TypeSystem.ArrayType { IsSzArray: false }) return true;
            if (t is Internal.TypeSystem.ParameterizedType p) return p.IsByRef || p.IsPointer || ContainsByRefOrPointer(p.ParameterType);
            return t.HasInstantiation;
        }
    }

    static (string? Ns, string Name, string Full)? PlainName(MetadataType t)
    {
        if (t.HasInstantiation || t.IsGenericDefinition || t is not Internal.TypeSystem.Ecma.EcmaType) return null;
        var name = t.GetName();
        if (t.ContainingType is MetadataType outer)
        {
            if (PlainName(outer) is not var (ons, _, ofull)) return null;
            // (IL2NATIVE_TYPE_OBJECTS_BREAK=1, the rule broken: a nested type's name joined with '.', not RuntimeType's '+')
            return (ons, name, ofull + (s_typeObjectsBreak ? "." : "+") + name);
        }
        var ns = t.GetNamespace();
        return (ns.Length == 0 ? null : ns, name, ns.Length == 0 ? name : ns + "." + name);
    }

    /// <summary>The value a static has after its type's static constructor ran at compile time (the compiler's
    /// Lower/Preinit), or null; set by the compiler.</summary>
    public Func<FieldDesc, Val?>? PreinitStatic;
    public static readonly bool NoPreinitFacts = Environment.GetEnvironmentVariable("IL2NATIVE_NO_PREINIT_FACTS") == "1";

    /// <summary>A store the compile-time run of a static constructor made into an instance field of an object it left
    /// in the module's data: the field's value is met with it, as with a store in code that runs.</summary>
    public void NotePreinitStore(FieldDesc f, Val v)
    {
        var had = _fields.TryGetValue(f, out var o);
        var nv = had ? Val.Meet(o, v) : v;
        if (s_fieldTrace != null && f.ToString()!.Contains(s_fieldTrace)) Console.Error.WriteLine($"preinit store {f}: {v} -> {nv}");
        _fields[f] = nv;
    }

    public Val StaticField(Node load)
    {
        if (load.X is not FieldDesc f) return Val.Bottom;
        if (Substitutions.Field(f) is long v) return Val.Of(v);
        if (s_fieldTrace != null && f.ToString()!.Contains(s_fieldTrace)) Console.Error.WriteLine($"static load {f}: previous {(Previous == null ? "null" : Previous.Optimistic ? "live" : "closed")}, preinit fn {(PreinitStatic == null ? "null" : PreinitStatic(f)?.ToString() ?? "-")}, log {(Previous?.CurLog == null ? "null" : "on")}");
        // a static the compile-time run of its type's static constructor set, and no code stores
        if (Previous != null && PreinitStatic != null && !NoPreinitFacts && !f.IsThreadStatic && !f.HasRva && !f.IsLiteral)
        {
            var pv = PreinitStatic(f);
            Previous.LogRead('p', f, 0, pv?.ToString() ?? "-");
            if (pv is { } known && !Previous.Written(f)) return known;
        }
        // an unwritten static: its default (a field with data in the image, or a literal, is not one)
        if (Previous != null && !Previous.Written(f) && !f.HasRva && !f.IsLiteral && !f.IsThreadStatic)
        {
            var k = Kinds.Of(f.FieldType);
            if (k is VK.I32 or VK.I64 or VK.Ptr) return Val.Of(0);
            if (k == VK.Ref) return Val.Null;
        }
        return Val.Bottom;
    }
}
