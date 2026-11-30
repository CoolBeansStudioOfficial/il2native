#nullable enable
using System.Collections.Generic;
using System.Linq;
using Il2Wasm.IL.Ir;
using Il2Wasm.Wasm;
using Internal.TypeSystem;
using WOp = Il2Wasm.Wasm.Op;

namespace Il2Wasm.IL.Lower;

// IDynamicInterfaceCastable (ported from NativeAOT, MIT: src/coreclr/nativeaot/Runtime.Base/src/System/Runtime/TypeCast.cs,
// IsInstanceOfInterface / CheckCastInterface and their IDynamicInterfaceCastable slow paths): an object whose type implements it
// is asked when a cast to an interface it does not implement fails (IsInterfaceImplemented: with throwIfNotImplemented false for `is`
// and `as`, true for a cast that would throw). Only a program that constructs such a type has any of this: the interface tests and
// casts are written as they always were for any other.
public sealed partial class IlCompiler
{
    bool _dynamicCasts;
    int _dynamicScan;
    WasmFunction? _dynamicHelper, _dynamicThrow, _dynamicGet, _dynamicNotFound;
    // (per interface method called: the implementation interfaces the object may answer with, and their default methods for it)
    readonly Dictionary<MethodDesc, List<(TypeDesc Impl, MethodDesc Method)>> _dynamicImpls = new();
    readonly HashSet<(MethodDesc, TypeDesc)> _dynamicPairs = [];
    readonly HashSet<MethodDesc> _dynamicSlots = [];

    /// <summary>An interface marked [DynamicInterfaceCastableImplementation]: what an object's GetInterfaceImplementation may answer.</summary>
    static bool IsDynamicImplementation(TypeDesc t) =>
        t.IsInterface && !t.IsGenericDefinition && t.GetTypeDefinition() is Internal.TypeSystem.Ecma.EcmaType et && et.HasCustomAttribute("System.Runtime.InteropServices", "DynamicInterfaceCastableImplementationAttribute");
    readonly HashSet<TypeDesc> _dynamicTargets = [];

    /// <summary>Once a constructed type implements IDynamicInterfaceCastable: each interface a test or a cast names has its id and
    /// name, and the helper that asks the object is compiled (ResolveDispatch's fixed point).</summary>
    bool RequestDynamicCastables()
    {
        for (; _dynamicScan < _constructedOrder.Count; _dynamicScan++)
            if (_constructedOrder[_dynamicScan].IsIDynamicInterfaceCastable) _dynamicCasts = true;
        if (!_dynamicCasts) return false;
        bool any = false;
        if (_dynamicHelper == null)
        {
            _dynamicHelper = FunctionFor(CoreMethod("Il2Wasm.Runtime", "DynamicCastable", "IsImplemented"));
            _dynamicThrow = FunctionFor(CoreMethod("Il2Wasm.Runtime", "DynamicCastable", "ThrowInvalidCast"));
            _dynamicGet = FunctionFor(CoreMethod("Il2Wasm.Runtime", "DynamicCastable", "GetImplementation"));
            _dynamicNotFound = FunctionFor(CoreMethod("Il2Wasm.Runtime", "DynamicCastable", "ThrowEntryPointNotFound"));
            any = true;
        }
        // the calls through interfaces: each slot's implementation interfaces and their methods (stage 2: no generic methods yet)
        var annotated = _types.Where(IsDynamicImplementation).ToList();
        foreach (var slot in _stubs.Keys.ToList())
        {
            if (!slot.OwningType.IsInterface || slot.HasInstantiation) continue;
            if (_dynamicSlots.Add(slot)) { TypeId(slot.OwningType); Reflectable(slot.OwningType); any = true; }
            foreach (var impl in annotated)
            {
                if (!impl.CanCastTo(slot.OwningType) || !_dynamicPairs.Add((slot, impl))) continue;
                any = true;
                if (_ctx.GetVirtualMethodAlgorithmForType(impl).ResolveInterfaceMethodToDefaultImplementationOnType(slot, impl, out var dim) != DefaultInterfaceMethodResolution.DefaultImplementation || dim.IsAbstract) continue;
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
    void EmitDynamicDispatch(Emitter e, WasmFunction f, MethodDesc slot, int tid, List<int> dynIds, System.Func<TypeDesc, int> final)
    {
        if (!_dynamicCasts || !slot.OwningType.IsInterface || slot.HasInstantiation || dynIds.Count == 0) return;
        int impl = e.AddLocal(ValType.I32);
        EmitIdTest(e, tid, dynIds);
        e.If();
        e.Get(0); e.I32(final(slot.OwningType)); e.I32Addr(DynamicImplementationIds(final)); e.Call(_dynamicGet!); e.Set(impl);
        if (_dynamicImpls.TryGetValue(slot, out var list))
            foreach (var (i, method) in list)
            {
                e.Get(impl); e.I32(final(i)); e.Op(WOp.I32Eq); e.If();
                for (int p = 0; p < f.Type.Params.Length; p++) e.Get(p);
                e.Call(FunctionFor(method));
                e.Op(WOp.Return);
                e.End();
            }
        e.Call(_dynamicNotFound!);
        e.Op(WOp.Unreachable);
        e.End();
    }

    /// <summary>The constructed types that implement IDynamicInterfaceCastable.</summary>
    List<TypeDesc> DynamicTypes() => _constructedOrder.Where(x => x.IsIDynamicInterfaceCastable).ToList();

    /// <summary>The cast functions of interfaces, written again with the object asked (throwing: a cast that fails is the object's to
    /// refuse): the static test, then IsInterfaceImplemented(interface, true), then InvalidCastException.</summary>
    void EmitDynamicCasts(System.Func<TypeDesc, int> final)
    {
        if (!_dynamicCasts) return;
        var dyn = DynamicTypes().Select(final).ToList();
        foreach (var (t, f) in _cast.ToList())
        {
            if (!t.IsInterface) continue;
            f.Body.Clear(); f.Locals.Clear();
            var e = new Emitter(f);
            var ids = RelatedConstructed(t, 0, _constructedOrder.Count).Where(x => x.CanCastTo(t)).Select(final).ToList();
            e.Get(0); e.Op(WOp.I32Eqz); e.If(); e.I32(0); e.Op(WOp.Return); e.End();
            int tid = e.AddLocal(ValType.I32);
            e.Get(0); e.Load(WOp.I32Load, 4); e.Set(tid);
            if (ids.Count > 0) { EmitIdTest(e, tid, ids); e.If(); e.Get(0); e.Op(WOp.Return); e.End(); }
            EmitIdTest(e, tid, dyn);
            e.If(); e.Get(0); e.I32(final(t)); e.I32(1); e.Call(_dynamicHelper!); e.If(); e.Get(0); e.Op(WOp.Return); e.End();
            // (the object declined: its own message, "Invalid cast from 'X' to 'Y'.")
            e.Get(0); e.I32(final(t)); e.Call(_dynamicThrow!); e.Op(WOp.Unreachable); e.End();
            e.Get(0); e.I32Addr(StringLiteral(TypeName(t))); e.Call(FunctionFor(CoreMethod("Il2Wasm.Runtime", "ThrowHelpers", "InvalidCast"))); e.Op(WOp.Unreachable);
        }
    }
}
