#nullable enable
using System.Collections.Generic;
using System.Linq;
using Il2Native.IL.Ir;
using Il2Native.IL.Types;
using Internal.TypeSystem;
using Internal.TypeSystem.Ecma;

namespace Il2Native.IL.Lower;

// Activator.CreateInstance<T>() and CreateInstance(Type[, nonPublic]) (SPEC 4.3) for the types the module keeps: the
// IL CoreLib's RuntimeType.CreateInstanceOfT, CreateInstanceMono and CallDefaultStructConstructor (which need
// reflection's constructor records) are served by generated functions, rt.create_instance(type id, nonPublic, wrap)
// and rt.struct_ctor(type id, address, wrap), switches over the types the program can name at run time: those it
// constructs and those it takes a Type object of (typeof; CreateInstance<T> is typeof(T) inside). Each case does what
// CoreCLR does: a class's parameterless constructor (a non-public one only with nonPublic), a struct's (or its zero
// value), null for a Nullable; MissingMethodException with CoreCLR's messages for an abstract class, an interface,
// string, a class without one (ThrowHelpers.CannotCreate); a constructor's exception wrapped in
// TargetInvocationException unless the caller asks it not to be (wrap).
public sealed partial class IlCompiler
{
    readonly HashSet<TypeDesc> _typeOfs = [];
    readonly List<TypeDesc> _typeOfOrder = [];
    readonly HashSet<TypeDesc> _activationSeen = [];
    readonly List<TypeDesc> _activationOrder = [];
    LowFunction? _createInstance, _structCtor;

    /// <summary>The program takes the Type object of t (typeof): Activator can be asked for one.</summary>
    internal void NoteTypeOf(TypeDesc t) { if (InJob) { Later(() => NoteTypeOf(t)); return; } if (_typeOfs.Add(t)) _typeOfOrder.Add(t); } // (in a job: at the join)

    /// <summary>rt.create_instance(type id, nonPublic, wrap) -> the new object (its body when the program is known).</summary>
    LowFunction CreateInstanceFn => _createInstance ?? StandFn("rt.create_instance", "rt.create_instance", new LowSig([VK.I32, VK.I32, VK.I32], [VK.I32]), () => _createInstance ??= Module.AddFunction("rt.create_instance", new LowSig([VK.I32, VK.I32, VK.I32], [VK.I32]))); // (in a job: at the join)
    /// <summary>rt.struct_ctor(type id, address, wrap): a struct's parameterless constructor on the value at address.</summary>
    LowFunction StructCtorFn => _structCtor ?? StandFn("rt.struct_ctor", "rt.struct_ctor", new LowSig([VK.I32, VK.I32, VK.I32], []), () => _structCtor ??= Module.AddFunction("rt.struct_ctor", new LowSig([VK.I32, VK.I32, VK.I32], []))); // (in a job: at the join)

    /// <summary>RuntimeType.CreateInstanceOfT (this), CreateInstanceMono (this, nonPublic, wrap) and
    /// CallDefaultStructConstructor (this, ref value).</summary>
    internal bool TryActivation(LowBuilder e, MethodDesc m, FNode n, FunctionLowering fl)
    {
        if (m.OwningType is not MetadataType rtt || rtt.Module != _ctx.SystemModule || rtt.GetName() != "RuntimeType" || rtt.GetNamespace() != "System") return false;
        var name = m.GetName();
        if (!(name == "CreateInstanceOfT" && m.Signature.Length == 0 || name == "CreateInstanceMono" && m.Signature.Length == 2
              || name == "CallDefaultStructConstructor" && m.Signature.Length == 1)) return false;
        CheckLoweringCall("System", "RuntimeType", "get_TypeId");
        var typeId = rtt.GetMethods().First(x => x.GetName() == "get_TypeId");
        fl.PushArgs(n);
        int a = e.AddLocal(VK.I32), b = e.AddLocal(VK.I32);
        NoteActivation();
        switch (name)
        {
            case "CreateInstanceOfT": e.Call(FunctionFor(typeId)); e.I32(0); e.I32(1); e.Call(CreateInstanceFn); break;
            case "CreateInstanceMono": e.Set(b); e.Set(a); e.Call(FunctionFor(typeId)); e.Get(a); e.Get(b); e.Call(CreateInstanceFn); break;
            default: e.Set(a); e.Call(FunctionFor(typeId)); e.Get(a); e.I32(1); e.Call(StructCtorFn); break;
        }
        fl.SetResult(n);
        return true;
    }

    /// <summary>The state lowering Activator's entry points leaves: the switch's functions exist (RequestActivation reads them; the engine's
    /// form is ActivationNode, Reach/Dataflow/Reflection.cs).</summary>
    internal void NoteActivation() { _ = CreateInstanceFn; _ = StructCtorFn; }

    static bool IsPublic(MethodDesc m) => m.GetTypicalMethodDefinition() is EcmaMethod em && (em.Attributes & System.Reflection.MethodAttributes.MemberAccessMask) == System.Reflection.MethodAttributes.Public;

    /// <summary>A type's parameterless instance constructor, public or not (the type system's GetDefaultConstructor
    /// finds only a public one).</summary>
    static MethodDesc? ParameterlessCtor(DefType t)
    {
        foreach (var m in t.GetMethods())
            if (m.IsConstructor && !m.Signature.IsStatic && m.Signature.Length == 0) return m;
        return null;
    }

    /// <summary>What CreateInstance does for t: 0 a constructor (or a struct's zero value), 1 abstract, 2 interface,
    /// 3 a non-public constructor, 4 string, 5 null (a Nullable), 6 no parameterless constructor.</summary>
    static (int how, MethodDesc? ctor) ActivationOf(TypeDesc t)
    {
        if (t.IsString) return (4, null);
        if (t.IsInterface) return (2, null);
        if (t.IsNullable) return (5, null);
        if (t is not DefType dt || t.IsArray || t.IsPointer || t.IsByRef || t.IsFunctionPointer || t.IsGenericDefinition || t.ContainsSignatureVariables(treatGenericParameterLikeSignatureVariable: true)) return (6, null);
        if (t.IsByRefLike) return (6, null);
        var ctor = ParameterlessCtor(dt);
        if (t.IsValueType) return (0, ctor);
        if (dt is MetadataType { IsAbstract: true }) return (1, null);
        if (t.IsDelegate || ctor == null) return (6, null);
        return (!IsPublic(ctor) ? 3 : 0, ctor);
    }

    /// <summary>Activator's case of t (Reflection.cs Activated).</summary>
    static Il2Native.IL.Reach.Dataflow.DepNode ActivatedNode(TypeDesc t) => new Il2Native.IL.Reach.Dataflow.GeneratedNode(Il2Native.IL.Reach.Dataflow.GenKind.Activated, t);

    IEnumerable<TypeDesc> ActivationCandidates() => _typeOfOrder.Concat(_constructedOrder).Where(t => !t.ContainsSignatureVariables(treatGenericParameterLikeSignatureVariable: true) && NotCanon(t)).Distinct();

    /// <summary>Activator has a case that makes an object of t (ActivationOf's 0 and 3: a constructor, or a struct's zero value), its
    /// constructor or null. One rule, two users: RequestActivation and the engine's node of the case (Reach/Dataflow/Reflection.cs Activatable,
    /// GenKind.Activated, conditional on ActivationNode).</summary>
    internal static bool ActivatorMakes(TypeDesc t, out MethodDesc? ctor)
    {
        ctor = null;
        if (t.ContainsSignatureVariables(treatGenericParameterLikeSignatureVariable: true) || !NotCanon(t)) return false;
        var (how, c) = ActivationOf(t);
        if (how is not (0 or 3)) return false;
        ctor = c;
        return true;
    }

    /// <summary>RuntimeHelpers.GetUninitializedObject can make an object of t without a constructor (ActivationOf's 0, 3 and 6 that are DefTypes).
    /// One rule, two users: RequestActivation and the engine's conditional on UninitializedNode (Reflection.cs Activatable).</summary>
    internal static bool UninitializedMakes(TypeDesc t) =>
        !t.ContainsSignatureVariables(treatGenericParameterLikeSignatureVariable: true) && NotCanon(t) && ActivationOf(t).how is 0 or 3 or 6
        && t is DefType && !t.IsArray && !t.IsGenericDefinition && !t.IsByRefLike && !t.IsDelegate && !t.IsPointer && !t.IsByRef && !t.IsFunctionPointer;

    /// <summary>Once Activator is reached: each candidate's constructor compiled (ResolveDispatch's fixed point). The cases that make an
    /// object are those whose node the fixed point has (GenKind.Activated, live): lowering reads the marked nodes, it does not decide again.</summary>
    bool RequestActivation()
    {
        bool any = false;
        // (RuntimeHelpers.GetUninitializedObject makes an object of any of these types without a constructor: each that can be
        // instantiated is a type the program constructs, a value type's box too, so its type tests, dispatch and destroy see it)
        if (UninitializedReached())
            foreach (var t in ActivationCandidates().ToList())
                if (!_constructed.Contains(t) && UninitializedMakes(t) && _flow?.IsLive(new Il2Native.IL.Reach.Dataflow.ConstructedNode(t)) != false) { Constructed(t); any = true; }
        if (_createInstance == null) return any;
        var cases = ActivationCandidates().ToList();
        // (and the types the fixed point made a case for that lowering has not named itself)
        if (_flow != null)
            foreach (var n in _flow.NodesOf<Il2Native.IL.Reach.Dataflow.GeneratedNode>())
                if (n is { Kind: Il2Native.IL.Reach.Dataflow.GenKind.Activated, Key: TypeDesc at } && _flow.IsLive(n)) cases.Add(at);
        foreach (var t in cases)
        {
            if (!_activationSeen.Add(t)) continue;
            _activationOrder.Add(t);
            if (ActivatorMakes(t, out var ctor) && _flow?.IsLive(ActivatedNode(t)) != false)
            {
                if (!_constructed.Contains(t)) { Constructed(t); any = true; }
                if (ctor != null && !_functions.ContainsKey(ctor)) { FunctionFor(ctor); any = true; }
            }
        }
        if (TryCoreMethod("Il2Native.Runtime", "ThrowHelpers", "CannotCreate") is { } cc && !_functions.ContainsKey(cc)) { FunctionFor(cc); any = true; }
        if (TryCoreMethod("Il2Native.Runtime", "ThrowHelpers", "InvocationFailed") is { } inv && !_functions.ContainsKey(inv)) { FunctionFor(inv); any = true; }
        return any;
    }

    MethodDesc? _uninitialized;
    bool _uninitializedLooked;

    /// <summary>Whether RuntimeHelpers.GetUninitializedObject's allocation (il2native's GetUninitializedObjectInternal) is compiled, or was
    /// reached by the round before (it can be inlined into its caller).</summary>
    bool UninitializedReached()
    {
        if (!_uninitializedLooked)
        {
            _uninitializedLooked = true;
            _uninitialized = _ctx.SystemModule.GetType("System.Runtime.CompilerServices"u8, "RuntimeHelpers"u8, throwIfNotFound: false)?.GetMethods().FirstOrDefault(m => m.GetName() == "GetUninitializedObjectInternal");
        }
        // (lowering reads the fixed point's node, which the import of GetUninitializedObjectInternal marks (Reflection.cs))
        if (_flow != null) return _flow.IsLive(Il2Native.IL.Reach.Dataflow.UninitializedNode.Instance);
        return _uninitialized != null && (_functions.ContainsKey(_uninitialized) || Facts.Previous is { } prev && prev.Reached(_uninitialized));
    }

    void EmitCreateInstance(System.Func<TypeDesc, int> final)
    {
        if (_createInstance == null) return;
        var cannot = FunctionFor(CoreMethod("Il2Native.Runtime", "ThrowHelpers", "CannotCreate"));
        var invocation = FunctionFor(CoreMethod("Il2Native.Runtime", "ThrowHelpers", "InvocationFailed"));
        {
            var e = new LowBuilder(_createInstance);
            int o = e.AddLocal(VK.I32), ex = e.AddLocal(VK.I32), exact = e.AddLocal(VK.I32);
            // (a made instance of a canonical template (DynTypes.cs): its template's case, the exact id kept for the object's hidden word)
            e.Get(0); e.Set(exact);
            if (CanonTemplates.Count > 0)
            {
                e.Get(0); e.I32(_types.Count + 2); e.Op(LOp.I32GeU); e.If(); e.Get(0); e.Call(_dynForward!); e.Set(0); e.End();
            }
            foreach (var t in _activationOrder)
            {
                var (how, ctor) = ActivationOf(t);
                if (how == 6) continue;
                // (a case the fixed point has no node for makes nothing: the not-found answer, as for a type with no constructor)
                if (how is 0 or 3 && _flow?.IsLive(ActivatedNode(t)) == false) continue;
                e.Get(0); e.I32(final(t)); e.Op(LOp.I32Eq); e.If();
                if (how is 1 or 2 or 4) { e.Get(0); e.I32(how); e.Call(cannot); e.Unreachable(); e.End(); continue; }
                if (how == 5) { e.I32(0); e.Return(); e.End(); continue; }
                // (a non-public constructor: only with nonPublic)
                if (ctor != null && !IsPublic(ctor)) { e.Get(1); e.Op(LOp.I32Eqz); e.If(); e.Get(0); e.I32(3); e.Call(cannot); e.End(); }
                int size = t.IsValueType ? IlContext.ObjectHeader + System.Math.Max(4, Kinds.SizeOf(t)) : IlContext.InstanceSize((DefType)t);
                if (!PushUniversalInstanceSize(e, t, exact)) e.I32(size); // HOOK(B): a made universal instance's size
                e.Tid(TypeId(t)); e.Call(Rt.AllocObject); e.Set(o);
                if (IlContext.IsCanonTemplate(t) || IlContext.IsUniversalTemplate(t)) { e.Get(o); e.Get(exact); e.Store(LOp.I32Store, IlContext.HiddenIdOffset((DefType)t)); }
                // (an immortal-instance class's object, unless its constructor always throws: Memory/ImmortalInstances.cs)
                if (ctor != null && !t.IsValueType && Solution is { } imm && imm.ActivationMakesImmortal(t, ctor)) { e.Get(o); e.I32(-1); e.Store(LOp.I32Store); }
                if (ctor != null && t.IsValueType) { e.Get(0); e.Get(o); e.I32(IlContext.ObjectHeader); e.Op(LOp.I32Add); e.Get(2); e.Call(StructCtorFn); }
                else if (ctor != null) EmitCtorCall(e, ctor, o, ex, invocation, () => { e.Get(o); e.Call(Rt.Release); });
                e.Get(o); e.Return();
                e.End();
            }
            e.Get(0); e.I32(6); e.Call(cannot);
            e.Unreachable();
        }
        {
            var e = new LowBuilder(StructCtorFn);
            int ex = e.AddLocal(VK.I32);
            foreach (var t in _activationOrder)
            {
                if (!t.IsValueType || ActivationOf(t) is not (0, { } ctor) || _flow?.IsLive(ActivatedNode(t)) == false) continue;
                e.Get(0); e.I32(final(t)); e.Op(LOp.I32Eq); e.If();
                EmitCtorCall(e, ctor, 1, ex, invocation, null);
                e.Return();
                e.End();
            }
        }
    }

    /// <summary>The constructor on `self` (a local: the object, or the struct's address); its exception, after `fail`
    /// (the object let go), wrapped in TargetInvocationException when local 2 (wrap) is set, and thrown.</summary>
    void EmitCtorCall(LowBuilder e, MethodDesc ctor, int self, int ex, LowFunction invocation, System.Action? fail)
    {
        var done = e.Block();
        var caught = e.Block(VK.I32);
        e.TryTable(null, (0, ExceptionTag, caught));
        e.Get(self);
        e.Call(FunctionFor(ctor));
        e.Br(done);
        e.End();
        e.Unreachable();
        e.End();
        e.Set(ex);
        fail?.Invoke();
        e.Get(2);
        e.If(); e.Get(ex); e.Call(invocation); e.Get(ex); e.Call(Rt.Release); e.Set(ex); e.End();
        e.Get(ex); EmitThrow(e);
        e.End();
    }
}
