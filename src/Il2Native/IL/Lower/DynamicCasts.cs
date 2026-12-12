#nullable enable
using System.Collections.Generic;
using System.Linq;
using Il2Native.IL.Ir;
using Internal.TypeSystem;

namespace Il2Native.IL.Lower;

// IDynamicInterfaceCastable (ported from NativeAOT, MIT: src/coreclr/nativeaot/Runtime.Base/src/System/Runtime/TypeCast.cs,
// IsInstanceOfInterface / CheckCastInterface and their IDynamicInterfaceCastable slow paths): an object whose type implements it
// is asked when a cast to an interface it does not implement fails (IsInterfaceImplemented: with throwIfNotImplemented false for `is`
// and `as`, true for a cast that would throw). Only a program that constructs such a type has any of this: the interface tests and
// casts are written as they always were for any other.
public sealed partial class IlCompiler
{
    static readonly bool s_rcDiagOn = System.Environment.GetEnvironmentVariable("IL2NATIVE_RC_DIAG") == "1";
    LowFunction? _rcDiag;
    bool _dynamicCasts;
    int _dynamicScan;
    LowFunction? _dynamicHelper, _dynamicThrow, _dynamicGet, _dynamicNotFound, _dynamicStoreFits;
    // (per interface method called: the implementation interfaces the object may answer with, and their default methods for it)
    readonly Dictionary<MethodDesc, List<(TypeDesc Impl, MethodDesc Method)>> _dynamicImpls = new();
    readonly HashSet<(MethodDesc, TypeDesc)> _dynamicPairs = [];
    readonly HashSet<MethodDesc> _dynamicSlots = [];

    /// <summary>An interface marked [DynamicInterfaceCastableImplementation]: what an object's GetInterfaceImplementation may answer.</summary>
    static bool IsDynamicImplementation(TypeDesc t) =>
        t.IsInterface && !t.IsGenericDefinition && t.GetTypeDefinition() is Internal.TypeSystem.Ecma.EcmaType et && et.HasCustomAttribute("System.Runtime.InteropServices", "DynamicInterfaceCastableImplementationAttribute");
    readonly HashSet<TypeDesc> _dynamicTargets = [];

    /// <summary>A call through an interface a dynamic cast can serve (RequestDynamicCastables' slots).</summary>
    internal static bool DynamicSlot(MethodDesc slot) => slot.OwningType.IsInterface && !slot.IsGenericMethodDefinition;

    /// <summary>The default method of the implementation interface impl for the slot, which a call through the slot on an object that answers
    /// impl calls (a generic method: the definition's default method, instantiated as the call is). One rule, two users: RequestDynamicCastables
    /// and the engine's DynamicImplementation node (Lower/GeneratorNeeds.cs).</summary>
    internal MethodDesc? DynamicDefault(MethodDesc slot, TypeDesc impl)
    {
        if (!impl.CanCastTo(slot.OwningType)) return null;
        var defSlot = slot.HasInstantiation ? slot.GetMethodDefinition() : slot;
        if (_ctx.GetVirtualMethodAlgorithmForType(impl).ResolveInterfaceMethodToDefaultImplementationOnType(defSlot, impl, out var dim) != DefaultInterfaceMethodResolution.DefaultImplementation || dim.IsAbstract) return null;
        return slot.HasInstantiation ? _ctx.GetInstantiatedMethod(dim.GetMethodDefinition(), slot.Instantiation) : dim;
    }

    /// <summary>Once a constructed type implements IDynamicInterfaceCastable: each interface a test or a cast names has its id and
    /// name, and the helper that asks the object is compiled (ResolveDispatch's fixed point).</summary>
    bool RequestDynamicCastables()
    {
        // (with the fixed point, its key and its nodes: a dynamic cast is possible, and the interfaces it can answer with (GenKind.DynamicImplementation),
        // the same rules (Lower/GeneratorNeeds.cs): lowering reads the nodes)
        if (_flow != null) _dynamicCasts = _flow.IsLive(new Il2Native.IL.Reach.Dataflow.KeyNode(DynamicCastsKey));
        else
            for (; _dynamicScan < _constructedOrder.Count; _dynamicScan++)
                if (_constructedOrder[_dynamicScan].IsIDynamicInterfaceCastable) _dynamicCasts = true;
        if (!_dynamicCasts) return false;
        bool any = false;
        if (_dynamicHelper == null)
        {
            _dynamicHelper = FunctionFor(CoreMethod("Il2Native.Runtime", "DynamicCastable", "IsImplemented"));
            _dynamicThrow = FunctionFor(CoreMethod("Il2Native.Runtime", "DynamicCastable", "ThrowInvalidCast"));
            _dynamicGet = FunctionFor(CoreMethod("Il2Native.Runtime", "DynamicCastable", "GetImplementation"));
            _dynamicNotFound = FunctionFor(CoreMethod("Il2Native.Runtime", "DynamicCastable", "ThrowEntryPointNotFound"));
            _dynamicStoreFits = FunctionFor(CoreMethod("Il2Native.Runtime", "DynamicCastable", "StoreFits"));
            any = true;
        }
        // the calls through interfaces: each slot's implementation interfaces and their methods 
        var annotated = _flow != null
            ? _flow.NodesOf<Il2Native.IL.Reach.Dataflow.GeneratedNode>().Where(n => n.Kind == Il2Native.IL.Reach.Dataflow.GenKind.DynamicImplementation && _flow.IsLive(n)).Select(n => (TypeDesc)n.Key).ToList()
            : _types.Where(IsDynamicImplementation).ToList();
        foreach (var slot in _stubs.Keys.ToList())
        {
            if (!DynamicSlot(slot)) continue;
            if (_dynamicSlots.Add(slot)) { TypeId(slot.OwningType); Reflectable(slot.OwningType); any = true; }
            foreach (var impl in annotated)
            {
                if (!impl.CanCastTo(slot.OwningType) || !_dynamicPairs.Add((slot, impl))) continue;
                any = true;
                if (DynamicDefault(slot, impl) is not { } dim) continue;
                FunctionFor(dim);
                if (!_dynamicImpls.TryGetValue(slot, out var list)) _dynamicImpls[slot] = list = [];
                list.Add((impl, dim));
            }
        }
        foreach (var t in _isinst.Keys.Concat(_cast.Keys).Where(x => x.IsInterface).ToList())
            if (_dynamicTargets.Add(t)) { TypeId(t); Reflectable(t); any = true; }
        return any;
    }

    /// <summary>The ids of the interfaces marked [DynamicInterfaceCastableImplementation] (the answers GetInterfaceImplementation may give).</summary>
    Blob DynamicImplementationIds(System.Func<TypeDesc, int> final)
    {
        var ids = _types.Where(IsDynamicImplementation).Select(final).Distinct().OrderBy(x => x).ToList();
        return DataBlob([.. System.BitConverter.GetBytes(ids.Count), .. ids.SelectMany(System.BitConverter.GetBytes)], 4);
    }

    /// <summary>A dispatch stub's last resort for a receiver whose type implements IDynamicInterfaceCastable: the object names the
    /// interface that implements the slot's (GetImplementation checks it), and the default method of that interface is called with
    /// the receiver; none is EntryPointNotFoundException (NativeAOT: IDynamicInterfaceCastable.GetDynamicInterfaceImplementation).</summary>
    void EmitDynamicDispatch(LowBuilder e, LowFunction f, MethodDesc slot, int tid, List<int> dynIds, System.Func<TypeDesc, int> final)
    {
        if (!_dynamicCasts || !slot.OwningType.IsInterface || slot.IsGenericMethodDefinition || dynIds.Count == 0) return;
        int impl = e.AddLocal(VK.I32);
        EmitIdTest(e, tid, dynIds);
        e.If();
        e.Get(0); e.I32(final(slot.OwningType)); e.I32Addr(DynamicImplementationIds(final)); e.Call(_dynamicGet!); e.Set(impl);
        if (_dynamicImpls.TryGetValue(slot, out var list))
            foreach (var (i, method) in list)
            {
                e.Get(impl); e.I32(final(i)); e.Op(LOp.I32Eq); e.If();
                for (int p = 0; p < f.Sig.Params.Length; p++) e.Get(p);
                e.Call(FunctionFor(method));
                e.Return();
                e.End();
            }
        e.Call(_dynamicNotFound!);
        e.Unreachable();
        e.End();
    }

    /// <summary>The constructed types that implement IDynamicInterfaceCastable.</summary>
    List<TypeDesc> DynamicTypes() => _constructedOrder.Where(x => x.IsIDynamicInterfaceCastable).ToList();

    /// <summary>Rt.StoreCheck (a store into an array of a covariant type) asks the object too: before the check as it was, an object whose
    /// type implements IDynamicInterfaceCastable that the array's element type does not statically admit is asked
    /// (DynamicCastable.StoreFits; NativeAOT's StelemRef path). The check as it was is kept as a function of its own.</summary>
    void EmitDynamicStoreCheck(System.Func<TypeDesc, int> final)
    {
        if (!_dynamicCasts) return;
        var m = CoreMethod("Il2Native.Runtime", "Rt", "StoreCheck");
        if (!_functions.TryGetValue(m, out var f)) return;
        var inner = Module.AddFunction("rt.store_check_static", f.Sig);
        f.MoveBodyTo(inner);
        var e = new LowBuilder(f);
        int tid = e.AddLocal(VK.I32);
        e.Get(1); e.If();
        e.Get(1); e.Load(LOp.I32Load, 4); e.Set(tid);
        EmitIdTest(e, tid, DynamicTypes().Select(final));
        e.If(); e.Get(0); e.Get(1); e.Call(_dynamicStoreFits!); e.If(); e.Return(); e.End(); e.End();
        e.End();
        e.Get(0); e.Get(1); e.Call(inner);
    }

    /// <summary>The cast functions of interfaces, written again with the object asked (throwing: a cast that fails is the object's to
    /// refuse): the static test, then IsInterfaceImplemented(interface, true), then InvalidCastException.</summary>
    void EmitDynamicCasts(System.Func<TypeDesc, int> final)
    {
        if (!_dynamicCasts) return;
        var dyn = DynamicTypes().Select(final).ToList();
        foreach (var (t, f) in _cast.ToList())
        {
            if (!t.IsInterface) continue;
            f.ResetBody();
            var e = new LowBuilder(f);
            var ids = RelatedConstructed(t, 0, _constructedOrder.Count).Where(x => x.CanCastTo(t)).Select(final).ToList();
            e.Get(0); e.Op(LOp.I32Eqz); e.If(); e.I32(0); e.Return(); e.End();
            int tid = e.AddLocal(VK.I32);
            e.Get(0); e.Load(LOp.I32Load, 4); e.Set(tid);
            if (ids.Count > 0) { EmitIdTest(e, tid, ids); e.If(); e.Get(0); e.Return(); e.End(); }
            EmitIdTest(e, tid, dyn);
            e.If(); e.Get(0); e.I32(final(t)); e.I32(1); e.Call(_dynamicHelper!); e.If(); e.Get(0); e.Return(); e.End();
            // (the object declined: its own message, "Invalid cast from 'X' to 'Y'.")
            e.Get(0); e.I32(final(t)); e.Call(_dynamicThrow!); e.Unreachable(); e.End();
            e.Get(0); e.I32Addr(StringLiteral(TypeName(t))); e.Call(FunctionFor(CoreMethod("Il2Native.Runtime", "ThrowHelpers", "InvalidCast"))); e.Unreachable();
        }
    }
}
