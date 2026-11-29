#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using Il2Wasm.IL.Reach;
using Il2Wasm.Wasm;
using Internal.TypeSystem;
using WOp = Il2Wasm.Wasm.Op;

namespace Il2Wasm.IL.Lower;

// Delegate.Method (Delegate.GetMethodImpl reads Rt.DelegateMethodEntry(fn)): the method a delegate's function calls, as the
// reflection record's entry for it. A delegate's function is what DelegateTargetFn made for the method it was made over (the
// method itself, its dispatch stub or its thunk), so the compiler knows each delegate function's method; a lambda's or a
// local function's is a method of the compiler-generated class like any other. NativeAOT's Delegate.Method does the same
// from the function pointer (ReflectionAugments.GetDelegateMethod, through the reflection metadata of the method), and has
// the method only when metadata for it was kept: here the record is kept for the methods of the delegates the program makes
// once the program can ask (Delegate.Method, GetMethodInfo or anything that reads them is reached).
public sealed partial class IlCompiler
{
    bool _delegateMethodUsed;
    WasmFunction? _delegateMethodFn;
    readonly Dictionary<WasmFunction, MethodDesc> _delegateFnMethods = new();
    /// <summary>The entry (its address, fixed when the module is laid out) of each listed method, preferring the record of the
    /// method's own type.</summary>
    readonly Dictionary<MethodDesc, Func<int>> _entryOf = new();
    /// <summary>The generic method instances the records list (they are not found by the scan of a type's methods), by owner.</summary>
    readonly Dictionary<TypeDesc, List<MethodDesc>> _extraMethods = new();

    readonly HashSet<WasmFunction> _delegateVirtual = new();

    internal WasmFunction DelegateMethodFn => _delegateMethodFn ??= Module.AddFunction("rt.delegate_method", new FuncType([ValType.I32], [ValType.I32]));

    /// <summary>The queries the delegates' methods make: the method by name in its own type, with its own scope.</summary>
    void DelegateMethodQueries(List<MemberQuery> queries)
    {
        if (!_delegateMethodUsed) return;
        foreach (var m in _delegateFnMethods.Values)
        {
            if (m.OwningType.ContainsSignatureVariables(treatGenericParameterLikeSignatureVariable: true) || m.OwningType.IsCanonicalSubtype(CanonicalFormKind.Any)) continue;
            queries.Add(new MemberQuery(m.OwningType, QKind.Method, m.GetName(), (m.Signature.IsStatic ? QStatic : QInstance) | (IsPublic(m) ? QPublic : QNonPublic)));
            if (m.HasInstantiation && !m.IsGenericMethodDefinition) AddExtra(m);
            // (a delegate over a virtual method is of what its target's type overrides it with: those are listed too)
            if (m.IsVirtual && !m.IsFinal && !m.Signature.IsStatic && !m.HasInstantiation)
                foreach (var t in _constructedOrder.ToList())
                {
                    if (t.IsInterface || t.IsValueType || t is not DefType || t.ContainsSignatureVariables(treatGenericParameterLikeSignatureVariable: true) || !t.CanCastTo(m.OwningType)) continue;
                    var impl = m.OwningType.IsInterface ? null : t.FindVirtualFunctionTargetMethodOnObjectType(m);
                    if (impl != null && impl != m) queries.Add(new MemberQuery(impl.OwningType, QKind.Method, impl.GetName(), QInstance | (IsPublic(impl) ? QPublic : QNonPublic)));
                }
        }
    }

    void AddExtra(MethodDesc m)
    {
        if (!_extraMethods.TryGetValue(m.OwningType, out var l)) _extraMethods[m.OwningType] = l = [];
        if (!l.Contains(m)) l.Add(m);
    }

    /// <summary>rt.delegate_method: a delegate's function to the entry of its method (0: not known).</summary>
    void EmitDelegateMethods()
    {
        if (_delegateMethodFn == null) return;
        var e = new Emitter(_delegateMethodFn);
        foreach (var (fn, m) in _delegateFnMethods)
        {
            if (!_entryOf.TryGetValue(m, out var at)) continue;
            e.Get(0); e.I32Fn(Module, fn); e.Op(WOp.I32Eq);
            bool virt = _delegateVirtual.Contains(fn);
            e.If(); e.I32Addr(new LateAddr(virt ? () => at() | 1 : at)); e.Op(WOp.Return); e.End();
        }
        e.I32(0);
    }
}
