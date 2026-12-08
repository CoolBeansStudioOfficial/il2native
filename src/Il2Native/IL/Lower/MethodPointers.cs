#nullable enable
using System;
using System.Collections.Generic;
using Il2Native.IL.Types;
using Il2Native.Wasm;
using Internal.TypeSystem;
using WOp = Il2Native.Wasm.Op;

namespace Il2Native.IL.Lower;

// MethodHandle.GetFunctionPointer (and GetNativeCode, MethodBase.MethodHandle.GetFunctionPointer + calli): a method handle is its
// reflection record's entry (a constructor's with 1 added, DelegateMethods.cs TokenAddress), and the pointer is what ldftn of the
// method gives, its function's table slot. rt.method_pointer maps the one to the other for the reflected methods the reach keeps
// for it: the reach needs a reflected method's body once RuntimeMethodHandle.GetFunctionPointer or GetNativeCode is marked, as it
// does once the invoker is (Reach/Dataflow/Reflection.cs Invocable), and here a record's method has its function made then.
// A method of a made generic instance, a shared generic method, an abstract one or a delegate's has none: 0, and CoreLib throws
// NotSupportedException as before. IL2NATIVE_NO_METHOD_POINTERS=1: no method has one (every call throws, as before).
public sealed partial class IlCompiler
{
    static readonly bool s_noMethodPointers = Environment.GetEnvironmentVariable("IL2NATIVE_NO_METHOD_POINTERS") == "1";
    WasmFunction? _methodPointerFn;
    /// <summary>The record methods (constructors too) a pointer can be asked of, with their functions, in the order the records were made.</summary>
    readonly Dictionary<MethodDesc, WasmFunction> _pointerFns = new();

    internal WasmFunction MethodPointerFn => _methodPointerFn ??= Module.AddFunction("rt.method_pointer", new FuncType([ValType.I32], [ValType.I32]));

    /// <summary>Whether a pointer can be asked of a record's method: CoreLib's RuntimeMethodHandle.GetFunctionPointer or GetNativeCode was
    /// reached by the round before (or there is none), and so was the method (the reach needs its body then).</summary>
    bool PointerWanted(MethodDesc m)
    {
        if (s_noMethodPointers || !Pointable(m)) return false;
        if (Facts.Previous is not { } prev) return true;
        if (!prev.Reached(m)) return false;
        var t = _ctx.SystemModule.GetType("System"u8, "RuntimeMethodHandle"u8, throwIfNotFound: false);
        if (t == null) return false;
        foreach (var x in t.GetMethods())
            if (x.Signature.IsStatic && x.GetName() is "GetFunctionPointer" or "GetNativeCode" && prev.Reached(x)) return true;
        return false;
    }

    /// <summary>A method ldftn could take the pointer of with no instantiation context: not abstract, not of a template or a shared
    /// instance, not open, not an intrinsic, not a delegate's.</summary>
    static bool Pointable(MethodDesc m) =>
        !m.IsAbstract && !m.IsGenericMethodDefinition && !m.OwningType.IsGenericDefinition && !m.OwningType.IsDelegate
        && !m.OwningType.ContainsSignatureVariables(treatGenericParameterLikeSignatureVariable: true)
        && !HasOpenArgs(m) && !IlContext.IsAnyTemplate(m.OwningType) && !IsCanonGenericInstance(m)
        && !m.IsCanonicalMethod(CanonicalFormKind.Any) && !IsIntrinsic(m);

    static bool HasOpenArgs(MethodDesc m)
    {
        foreach (var a in m.Instantiation) if (a.ContainsSignatureVariables(treatGenericParameterLikeSignatureVariable: true)) return true;
        return false;
    }

    /// <summary>A record's method or constructor: its function made when a pointer can be asked of it.</summary>
    void NotePointerTarget(MethodDesc m)
    {
        if (_pointerFns.ContainsKey(m) || !PointerWanted(m)) return;
        _pointerFns[m] = FunctionFor(m);
    }

    /// <summary>rt.method_pointer: a handle to its method's table slot + 1 (0: none).</summary>
    void EmitMethodPointers()
    {
        if (_methodPointerFn == null) return;
        var e = new Emitter(_methodPointerFn);
        foreach (var (m, fn) in _pointerFns)
        {
            Func<int>? at = m.IsConstructor ? (_ctorEntryOf.TryGetValue(m, out var ca) ? () => ca() + 1 : null) : _entryOf.GetValueOrDefault(m);
            if (at == null) continue;
            e.Get(0); e.I32Addr(new LateAddr(at)); e.Op(WOp.I32Eq);
            e.If(); e.I32Fn(Module, fn); e.I32(1); e.Op(WOp.I32Add); e.Op(WOp.Return); e.End();
        }
        e.I32(0);
    }
}
