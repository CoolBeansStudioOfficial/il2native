#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using Il2Native.IL.Ir;
using Il2Native.IL.Types;
using Internal.TypeSystem;

namespace Il2Native.IL.Lower;

// Delegates made at run time (IL front end; the old compiler's Compiler/DynamicDelegates.cs does the same).
//
// Rt.ObjectArrayDelegate(type id, handler): a delegate of the type whose target is the handler (a Func<object[], object>)
// and whose function is the type's object-array thunk: it boxes the arguments into an object[], calls the handler, and
// converts the result back. Used by Delegate.CreateDelegate (Internal.Runtime.Augments.DynamicDelegateAugments).
//
// Delegate.DynamicInvokeImpl (Runtime/System/Delegate.Mono.cs): the count is checked, then Rt.DynamicArguments(d, args)
// makes the array of the arguments as the parameters take them (the argument thunk: an instance check for a reference,
// the value or a widened primitive or the default for a value type, ArgumentException otherwise), then
// Rt.DynamicInvokeRaw(d, array) invokes d (the dynamic thunk: the arguments unboxed, the result boxed). Rt.DelegateArity(d)
// is the count of d's type's parameters, -1 when the program has no thunk for the type.
//
// The thunks are written for each delegate type the program makes (or, for the object-array form, names: every type
// with a type id) whose Invoke has no pointer or ref-like parameter (by-ref ones only in the object-array form, ThunkableDelegate). They are made in the lowering's fixpoint
// (RequestDelegateThunks); the dispatch functions are written once the types are final (EmitDelegateSupport).
public sealed partial class IlCompiler
{
    bool _objectArrayUsed;
    [Flags]
    enum DynamicDelegateDemand : byte { None = 0, Arity = 1, Arguments = 2, Invoke = 4 }

    DynamicDelegateDemand _dynamicDemand;
    internal const string DynamicDelegateArgumentsKey = "dynamic delegate arguments", DynamicDelegateInvokeKey = "dynamic delegate invocation";

    /// <summary>The argument conversion and actual call allocate different storage.
    /// A method that only asks for arity does not allocate either thunk's storage.</summary>
    IEnumerable<(TypeDesc Type, bool Box)> DynamicThunkStorage(TypeDesc type, DynamicDelegateDemand demand)
    {
        var signature = DelegateInvokeOf(type).Signature;
        if (demand == DynamicDelegateDemand.Arguments)
        {
            yield return (_ctx.GetWellKnownType(WellKnownType.Object).MakeArrayType(), false);
            foreach (var arg in signature)
                if (Kinds.Of(arg) != VK.Ref)
                    yield return arg.IsNullable ? (arg.Instantiation[0], true) : (arg, false);
            yield break;
        }
        foreach (var arg in signature)
            if (arg.IsNullable || Kinds.Of(arg) == VK.Struct) yield return (arg, false);
        var result = signature.ReturnType;
        if (result.IsVoid || Kinds.Of(result) == VK.Ref) yield break;
        yield return (result, false);
        if (result.IsNullable) yield return (result.Instantiation[0], true);
    }

    void RegisterDynamicThunkStorage(TypeDesc type, DynamicDelegateDemand demand)
    {
        foreach (var (made, box) in DynamicThunkStorage(type, demand))
            if (box) Boxed(made); else Constructed(made);
    }
    LowFunction? _objectArrayDelegateFn, _delegateArityFn, _dynamicInvokeFn, _dynamicArgumentsFn;
    readonly Dictionary<TypeDesc, LowFunction> _objectArrayThunks = new(), _dynamicThunks = new(), _argumentThunks = new();
    readonly Dictionary<TypeDesc, int> _arities = [];

    internal LowFunction ObjectArrayDelegateFn => _objectArrayDelegateFn ??= Module.AddFunction("rt.object_array_delegate", new LowSig([VK.I32, VK.I32], [VK.I32]));
    internal LowFunction DelegateArityFn => _delegateArityFn ??= Module.AddFunction("rt.delegate_arity", new LowSig([VK.I32], [VK.I32]));
    internal LowFunction DynamicInvokeFn => _dynamicInvokeFn ??= Module.AddFunction("rt.dynamic_invoke", new LowSig([VK.I32, VK.I32], [VK.I32]));
    internal LowFunction DynamicArgumentsFn => _dynamicArgumentsFn ??= Module.AddFunction("rt.dynamic_arguments", new LowSig([VK.I32, VK.I32], [VK.I32]));

    /// <summary>The thunks the program's delegate types need, made in the lowering's fixpoint; true if any was made.</summary>
    internal bool RequestDelegateThunks()
    {
        if (!_objectArrayUsed && _dynamicDemand == DynamicDelegateDemand.None) return false;
        bool any = false;
        foreach (var t in _types.ToList())
        {
            if (!ThunkableDelegate(t, byRef: _objectArrayUsed)) continue;
            if (_objectArrayUsed && !_objectArrayThunks.ContainsKey(t))
            {
                // (made by the dispatch at run time: its destructor and its dispatch cases are needed)
                _objectArrayThunks[t] = ObjectArrayThunk(t);
                Constructed(t);
                any = true;
            }
            if (_dynamicDemand == DynamicDelegateDemand.None || !_constructed.Contains(t) || !ThunkableDelegate(t, byRef: false)) continue;
            if ((_dynamicDemand & DynamicDelegateDemand.Arity) != 0 && !_arities.ContainsKey(t))
                _arities.Add(t, DelegateInvokeOf(t).Signature.Length);
            if ((_dynamicDemand & DynamicDelegateDemand.Arguments) != 0 && !_argumentThunks.ContainsKey(t))
            {
                RegisterDynamicThunkStorage(t, DynamicDelegateDemand.Arguments);
                _argumentThunks[t] = ArgumentsThunk(t);
                any = true;
            }
            if ((_dynamicDemand & DynamicDelegateDemand.Invoke) != 0 && !_dynamicThunks.ContainsKey(t))
            {
                RegisterDynamicThunkStorage(t, DynamicDelegateDemand.Invoke);
                _dynamicThunks[t] = DynamicThunk(t);
                any = true;
            }
        }
        return any;
    }

    /// <summary>The dispatch functions, written once the thunks are all made (GenerateLate).</summary>
    void EmitDelegateSupport()
    {
        if (_objectArrayDelegateFn != null)
        {
            var e = new LowBuilder(_objectArrayDelegateFn);
            foreach (var (dt, th) in _objectArrayThunks)
            {
                var tOff = IlContext.FieldOffset(DelegateFieldOf(dt, "_target"));
                var fOff = IlContext.FieldOffset(DelegateFieldOf(dt, "_fn"));
                e.Get(0); e.Tid(TypeId(dt)); e.Op(LOp.I32Eq);
                e.If();
                int obj = e.AddLocal(VK.I32);
                e.I32(IlContext.InstanceSize((DefType)dt)); e.Tid(TypeId(dt)); e.Call(Rt.AllocObject); e.Set(obj);
                e.Get(obj); e.Get(1); e.Call(Rt.Retain); e.Store(LOp.I32Store, tOff);
                e.Get(obj); e.I32Fn(Module, th); e.Store(LOp.I32Store, fOff);
                e.Get(obj); e.Return();
                e.End();
            }
            e.I32(0);
        }
        if (_delegateArityFn != null)
        {
            var e = new LowBuilder(_delegateArityFn);
            foreach (var (dt, arity) in _arities)
            {
                e.Get(0); e.Load(LOp.I32Load, 4); e.Tid(TypeId(dt)); e.Op(LOp.I32Eq);
                e.If(); e.I32(arity); e.Return(); e.End();
            }
            e.I32(-1);
        }
        if (_dynamicArgumentsFn != null)
        {
            var e = new LowBuilder(_dynamicArgumentsFn);
            foreach (var (dt, th) in _argumentThunks)
            {
                e.Get(0); e.Load(LOp.I32Load, 4); e.Tid(TypeId(dt)); e.Op(LOp.I32Eq);
                e.If(); e.Get(0); e.Get(1); e.Call(th); e.Return(); e.End();
            }
            e.Unreachable();
        }
        if (_dynamicInvokeFn != null)
        {
            var e = new LowBuilder(_dynamicInvokeFn);
            foreach (var (dt, th) in _dynamicThunks)
            {
                e.Get(0); e.Load(LOp.I32Load, 4); e.Tid(TypeId(dt)); e.Op(LOp.I32Eq);
                e.If(); e.Get(0); e.Get(1); e.Call(th); e.Return(); e.End();
            }
            e.Unreachable();
        }
    }

    /// <summary>A delegate type the thunks serve: a closed delegate type whose Invoke takes and returns no by-ref, pointer
    /// or ref-like value. byRef: by-ref parameters too, to a value an object can hold (not a Nullable or a ref-like one): the
    /// object-array thunk boxes the value referred to and copies the array's element back after the call (as .NET's
    /// DelegateHelpers.CreateObjectArrayDelegateRefEmit does).</summary>
    static bool ThunkableDelegate(TypeDesc t, bool byRef)
    {
        // (an open generic delegate, Getter<,>, has no code and no Invoke to call: its signature has variables)
        if (!t.IsDelegate || t.IsGenericDefinition || t.ContainsSignatureVariables(treatGenericParameterLikeSignatureVariable: true) || t.IsCanonicalSubtype(CanonicalFormKind.Any)) return false;
        var sig = DelegateInvokeOf(t).Signature;
        foreach (var p in sig) if (!Plain(p) && !(byRef && p is ByRefType { ParameterType: var et } && Plain(et) && !et.IsNullable)) return false;
        return Plain(sig.ReturnType) || sig.ReturnType.IsVoid;
    }

    static bool Plain(TypeDesc p) => !(p.IsByRef || p.IsPointer || p.IsFunctionPointer || p is MetadataType { IsByRefLike: true });

    static MethodDesc DelegateInvokeOf(TypeDesc t) => t.GetMethods().First(IsDelegateInvoke);

    /// <summary>Func&lt;object[], object&gt;.Invoke: the handler's call.</summary>
    MethodDesc HandlerInvoke()
    {
        var objT = _ctx.GetWellKnownType(Internal.TypeSystem.WellKnownType.Object);
        var func = (MetadataType)_ctx.SystemModule.GetType("System"u8, "Func`2"u8);
        var ft = func.MakeInstantiatedType(objT.MakeArrayType(), objT);
        return ft.GetMethods().First(IsDelegateInvoke);
    }

    /// <summary>The object-array thunk of a delegate type: (handler, args...) -> result, the arguments boxed into an
    /// object[] that the handler is called with, the result unboxed (its box released). Arguments are lent, the result
    /// owned; a struct result is written to the caller's buffer, the last parameter.</summary>
    LowFunction ObjectArrayThunk(TypeDesc dt)
    {
        var inv = DelegateInvokeOf(dt);
        var sig = inv.Signature;
        var f = Module.AddFunction("delegate object-array thunk " + dt, Sig(inv));
        f.TableRoot = true;
        var e = new LowBuilder(f);
        var arrT = _ctx.GetWellKnownType(Internal.TypeSystem.WellKnownType.Object).MakeArrayType();
        Constructed(arrT);
        var handler = DelegateInvoke(HandlerInvoke());
        int n = sig.Length;
        int arr = e.AddLocal(VK.I32);
        e.I32(n); e.I32(4); e.Tid(TypeId(arrT)); e.Call(Rt.AllocArray); e.Set(arr);
        for (int i = 0; i < n; i++)
        {
            var pt = sig[i];
            bool byRef = pt is ByRefType;
            if (pt is ByRefType br) pt = br.ParameterType;
            e.Get(arr);
            // (a by-ref parameter: the value it refers to, which a struct's own parameter is already the address of)
            if (Kinds.Of(pt) == VK.Ref) { e.Get(i + 1); if (byRef) e.Load(LOp.I32Load, 0); e.Call(Rt.Retain); }
            else if (pt.IsNullable) { int pi = i + 1; NullableToBox(e, pt, () => e.Get(pi)); }
            else
            {
                // (a value is boxed: its box is the array's)
                Constructed(pt);
                int box = e.AddLocal(VK.I32);
                e.I32(IlContext.ObjectHeader + Math.Max(4, Kinds.SizeOf(pt))); e.Tid(TypeId(pt)); e.Call(Rt.AllocObject); e.Set(box);
                e.Get(box); e.I32(IlContext.ObjectHeader); e.Op(LOp.I32Add);
                if (Kinds.Of(pt) == VK.Struct)
                {
                    e.Get(i + 1); e.I32(SizeOfStructOf(pt)); e.Emit(LOp.MemoryCopy);
                    if (Kinds.Counted(pt)) { e.Get(box); e.I32(IlContext.ObjectHeader); e.Op(LOp.I32Add); e.Call(Rt.RetainStruct(pt)); }
                }
                else { e.Get(i + 1); if (byRef) LoadTyped(e, pt, 0); StoreTyped(e, pt, 0); }
                e.Get(box);
            }
            e.Store(LOp.I32Store, ElemDataOffset + 4 * i);
        }
        // (the by-ref parameters get the array's elements back, after the call and when it throws: the finally of .NET's thunk,
        // each converted as unbox.any converts: InvalidCastException, or NullReferenceException for a null value)
        void CopyBack()
        {
            for (int i = 0; i < n; i++)
            {
                if (sig[i] is not ByRefType { ParameterType: var et }) continue;
                int o = e.AddLocal(VK.I32);
                e.Get(arr); e.Load(LOp.I32Load, ElemDataOffset + 4 * i); e.Set(o);
                if (Kinds.Of(et) == VK.Ref)
                {
                    int old = e.AddLocal(VK.I32);
                    e.Get(o); e.Call(CastFn(et)); e.Call(Rt.Retain); e.Drop();
                    e.Get(i + 1); e.Load(LOp.I32Load, 0); e.Set(old);
                    e.Get(i + 1); e.Get(o); e.Store(LOp.I32Store, 0);
                    e.Get(old); e.Call(Rt.Release);
                }
                else if (Kinds.Of(et) == VK.Struct)
                {
                    int src = e.AddLocal(VK.I32);
                    e.Get(o); e.Call(UnboxFn(et)); e.I32(IlContext.ObjectHeader); e.Op(LOp.I32Add); e.Set(src);
                    if (Kinds.Counted(et)) { e.Get(src); e.Call(Rt.RetainStruct(et)); e.Get(i + 1); e.Call(Rt.ReleaseStruct(et)); }
                    e.Get(i + 1); e.Get(src); e.I32(SizeOfStructOf(et)); e.Emit(LOp.MemoryCopy);
                }
                else { e.Get(i + 1); e.Get(o); e.Call(UnboxFn(et)); e.I32(IlContext.ObjectHeader); e.Op(LOp.I32Add); LoadTyped(e, et, 0); StoreTyped(e, et, 0); }
            }
        }
        // (the handler is called with the array, which it borrows; the array is released after: its elements with it)
        // (a handler that throws lets the array go too)
        int result = e.AddLocal(VK.I32), thrown = e.AddLocal(VK.I32);
        var done = e.Block();
        var caught = e.Block(VK.I32);
        e.TryTable(null, (0, ExceptionTag, caught));
        e.Get(0); e.Get(arr); e.Call(handler); e.Set(result);
        e.Br(done);
        e.End();
        e.Unreachable();
        e.End();
        e.Set(thrown);
        CopyBack();
        e.Get(arr); e.Call(Rt.Release);
        e.Get(thrown); e.Throw(ExceptionTag);
        e.End();
        CopyBack();
        e.Get(arr); e.Call(Rt.Release);
        var rt = sig.ReturnType;
        if (rt.IsVoid) { e.Get(result); e.Call(Rt.Release); }
        else if (Kinds.Of(rt) == VK.Ref) e.Get(result);
        else if (rt.IsNullable)
        {
            // (a Nullable<T> comes back as null or a T's box: the value is copied to the caller's buffer, with counts of its own)
            BoxToNullable(e, rt, result, () => e.Get(n + 1));
            e.Get(result); e.Call(Rt.Release);
        }
        else if (Kinds.Of(rt) == VK.Struct)
        {
            // (the box's copy, with counts of its own; the box goes)
            e.Get(n + 1); e.Get(result); e.Call(UnboxFn(rt)); e.I32(IlContext.ObjectHeader); e.Op(LOp.I32Add); e.I32(SizeOfStructOf(rt)); e.Emit(LOp.MemoryCopy);
            if (Kinds.Counted(rt)) { e.Get(n + 1); e.Call(Rt.RetainStruct(rt)); }
            e.Get(result); e.Call(Rt.Release);
        }
        else
        {
            int v = e.AddLocal(FunctionLowering.ValOf(Kinds.Of(rt)));
            e.Get(result); e.Call(UnboxFn(rt)); e.I32(IlContext.ObjectHeader); e.Op(LOp.I32Add); LoadTyped(e, rt, 0); e.Set(v);
            e.Get(result); e.Call(Rt.Release);
            e.Get(v);
        }
        e.Return();
        return f;
    }

    /// <summary>The arguments as the parameters take them: (delegate, args: object[]) -> a new object[] (owned) whose
    /// elements are of the parameters' types (a reference: an instance of the parameter's type; a value: the argument, a
    /// widened primitive, or the default value of the type for null). ArgumentException otherwise, from the checks in
    /// Delegate.DynamicValueArgument and Delegate.DynamicArgumentFailed.</summary>
    LowFunction ArgumentsThunk(TypeDesc dt)
    {
        var sig = DelegateInvokeOf(dt).Signature;
        var f = Module.AddFunction("delegate dynamic arguments " + dt, new LowSig([VK.I32, VK.I32], [VK.I32]));
        var e = new LowBuilder(f);
        var arrT = _ctx.GetWellKnownType(Internal.TypeSystem.WellKnownType.Object).MakeArrayType();
        var valueArg = FunctionFor(CoreMethod("System", "Delegate", "DynamicValueArgument"));
        var refArg = FunctionFor(CoreMethod("System", "Delegate", "DynamicArgumentFailed"));
        int n = sig.Length;
        int res = e.AddLocal(VK.I32);
        e.I32(n); e.I32(4); e.Tid(TypeId(arrT)); e.Call(Rt.AllocArray); e.Set(res);
        // (a check that throws lets the array go, with the arguments converted so far: the rest are null)
        var caught = e.Block(VK.I32);
        e.TryTable(null, (0, ExceptionTag, caught));
        for (int i = 0; i < n; i++)
        {
            var pt = sig[i];
            int o = e.AddLocal(VK.I32);
            e.Get(1); e.Load(LOp.I32Load, ElemDataOffset + 4 * i); e.Set(o);
            e.Get(res);
            if (Kinds.Of(pt) == VK.Ref)
            {
                // (an instance check when the argument is not null; the array gets its own count)
                e.Get(o); e.If();
                e.Get(o); e.Call(IsInstFn(pt)); e.Op(LOp.I32Eqz);
                e.If(); e.Get(o); e.I32Addr(StringLiteral(TypeName(pt))); e.Call(refArg); e.End();
                e.End();
                e.Get(o); e.Call(Rt.Retain);
            }
            else if (pt.IsNullable)
            {
                // (a Nullable<T> argument: null, or a T's box (the widened primitive), owned)
                var vt = pt.Instantiation[0];
                int c = e.AddLocal(VK.I32);
                e.Get(o); e.If();
                e.Get(o); e.Tid(TypeId(vt)); e.I32(TypeCodeOf(vt)); e.I32Addr(StringLiteral(TypeName(vt))); e.Call(valueArg); e.Set(c);
                e.End();
                e.Get(c);
            }
            else
            {
                // (the value or the widened primitive, owned; a null argument: a new box of the default value)
                int c = e.AddLocal(VK.I32);
                e.Get(o); e.Tid(TypeId(pt)); e.I32(TypeCodeOf(pt)); e.I32Addr(StringLiteral(TypeName(pt))); e.Call(valueArg); e.Set(c);
                e.Get(c); e.Op(LOp.I32Eqz);
                e.If(); e.I32(IlContext.ObjectHeader + Math.Max(4, Kinds.SizeOf(pt))); e.Tid(TypeId(pt)); e.Call(Rt.AllocObject); e.Set(c); e.End();
                e.Get(c);
            }
            e.Store(LOp.I32Store, ElemDataOffset + 4 * i);
        }
        e.Get(res);
        e.Return();
        e.End();
        e.Unreachable();
        e.End();
        int ex = e.AddLocal(VK.I32);
        e.Set(ex);
        e.Get(res); e.Call(Rt.Release);
        e.Get(ex); e.Throw(ExceptionTag);
        return f;
    }

    /// <summary>The dynamic thunk of a delegate type: (delegate, args: object[]) -> the result boxed (null for void), the
    /// arguments unboxed from the array (they are of the parameters' types: ArgumentsThunk). A struct argument is passed
    /// from a copy of its own; a struct result is written to a box made for it.</summary>
    LowFunction DynamicThunk(TypeDesc dt)
    {
        var inv = DelegateInvokeOf(dt);
        var sig = inv.Signature;
        var f = Module.AddFunction("delegate dynamic thunk " + dt, new LowSig([VK.I32, VK.I32], [VK.I32]));
        var e = new LowBuilder(f);
        var invoke = DelegateInvoke(inv);
        int n = sig.Length;
        var rt = sig.ReturnType;
        var copies = new List<int>();
        int resBox = -1;
        // (a call that throws lets the arguments' copies and the result's box go)
        var caught = e.Block(VK.I32);
        e.TryTable(null, (0, ExceptionTag, caught));
        e.Get(0);
        for (int i = 0; i < n; i++)
        {
            var pt = sig[i];
            e.Get(1); e.Load(LOp.I32Load, ElemDataOffset + 4 * i);
            if (Kinds.Of(pt) == VK.Ref) continue;
            if (pt.IsNullable)
            {
                // (a Nullable<T> argument: from null or a T's box, into a buffer of its own)
                int ob = e.AddLocal(VK.I32), nb = e.AddLocal(VK.I32);
                e.Set(ob);
                e.I32(IlContext.ObjectHeader + Math.Max(4, Kinds.SizeOf(pt))); e.Tid(TypeId(pt)); e.Call(Rt.AllocObject); e.Set(nb);
                BoxToNullable(e, pt, ob, () => { e.Get(nb); e.I32(IlContext.ObjectHeader); e.Op(LOp.I32Add); });
                copies.Add(nb);
                e.Get(nb); e.I32(IlContext.ObjectHeader); e.Op(LOp.I32Add);
                continue;
            }
            e.Call(UnboxFn(pt));
            e.I32(IlContext.ObjectHeader); e.Op(LOp.I32Add);
            if (Kinds.Of(pt) != VK.Struct) { LoadTyped(e, pt, 0); continue; }
            // (a struct argument: a copy, so the callee's own writes stay off the boxed value)
            int src = e.AddLocal(VK.I32), copy = e.AddLocal(VK.I32);
            e.Set(src);
            e.I32(IlContext.ObjectHeader + Math.Max(4, Kinds.SizeOf(pt))); e.Tid(TypeId(pt)); e.Call(Rt.AllocObject); e.Set(copy);
            e.Get(copy); e.I32(IlContext.ObjectHeader); e.Op(LOp.I32Add); e.Get(src); e.I32(SizeOfStructOf(pt)); e.Emit(LOp.MemoryCopy);
            if (Kinds.Counted(pt)) { e.Get(copy); e.I32(IlContext.ObjectHeader); e.Op(LOp.I32Add); e.Call(Rt.RetainStruct(pt)); }
            copies.Add(copy);
            e.Get(copy); e.I32(IlContext.ObjectHeader); e.Op(LOp.I32Add);
        }
        if (Kinds.Of(rt) == VK.Struct && !rt.IsVoid)
        {
            resBox = e.AddLocal(VK.I32);
            e.I32(IlContext.ObjectHeader + Math.Max(4, Kinds.SizeOf(rt))); e.Tid(TypeId(rt)); e.Call(Rt.AllocObject); e.Set(resBox);
            e.Get(resBox); e.I32(IlContext.ObjectHeader); e.Op(LOp.I32Add);
        }
        // (a struct result is written to the buffer, a void one is nothing: nothing is on the stack after the call then)
        e.Call(invoke);
        int res = -1;
        if (rt.IsNullable && !rt.IsVoid)
        {
            // (a Nullable<T> result is null or a T's box)
            res = NullableToBox(e, rt, () => { e.Get(resBox); e.I32(IlContext.ObjectHeader); e.Op(LOp.I32Add); });
            e.Set(res);
            e.Get(resBox); e.Call(Rt.Release);
        }
        else if (rt.IsVoid || resBox >= 0) { }
        else if (Kinds.Of(rt) == VK.Ref) { res = e.AddLocal(VK.I32); e.Set(res); }
        else
        {
            int v = e.AddLocal(FunctionLowering.ValOf(Kinds.Of(rt)));
            e.Set(v);
            res = e.AddLocal(VK.I32);
            e.I32(IlContext.ObjectHeader + Math.Max(4, Kinds.SizeOf(rt))); e.Tid(TypeId(rt)); e.Call(Rt.AllocObject); e.Set(res);
            e.Get(res); e.I32(IlContext.ObjectHeader); e.Op(LOp.I32Add); e.Get(v); StoreTyped(e, rt, 0);
        }
        foreach (int c in copies) { e.Get(c); e.Call(Rt.Release); }
        if (rt.IsVoid) e.I32(0);
        else if (resBox >= 0 && !rt.IsNullable) e.Get(resBox);
        else e.Get(res);
        e.Return();
        e.End();
        e.Unreachable();
        e.End();
        int ex = e.AddLocal(VK.I32);
        e.Set(ex);
        foreach (int c in copies) { e.Get(c); e.Call(Rt.Release); }
        if (resBox >= 0) { e.Get(resBox); e.Call(Rt.Release); }
        e.Get(ex); e.Throw(ExceptionTag);
        return f;
    }

    /// <summary>A Nullable&lt;T&gt; at an address (pushAddr pushes it) as .NET boxes it: a T's box (a copy of the value with counts of
    /// its own) when it has one, null when not. The box is left on the stack (owned) and its local is returned.</summary>
    int NullableToBox(LowBuilder e, TypeDesc t, Action pushAddr)
    {
        var vt = t.Instantiation[0];
        Boxed(vt);
        var (hv, vf) = FunctionLowering.NullableFields(t);
        int es = SizeOfAny(vt);
        int box = e.AddLocal(VK.I32);
        pushAddr(); e.Load(LOp.I32Load8U, hv);
        e.If();
        e.I32(IlContext.ObjectHeader + Math.Max(4, es)); e.Tid(TypeId(vt)); e.Call(Rt.AllocObject); e.Set(box);
        e.Get(box); e.I32(IlContext.ObjectHeader); e.Op(LOp.I32Add); pushAddr(); if (vf != 0) { e.I32(vf); e.Op(LOp.I32Add); } e.I32(es); e.Emit(LOp.MemoryCopy);
        if (Kinds.Counted(vt)) { e.Get(box); e.I32(IlContext.ObjectHeader); e.Op(LOp.I32Add); e.Call(Rt.RetainStruct(vt)); }
        e.Else();
        e.I32(0); e.Set(box);
        e.End();
        e.Get(box);
        return box;
    }

    /// <summary>The object in a local (null, or a T's box) as a Nullable&lt;T&gt; written to an address (pushAddr pushes it): none from
    /// null, else the box's value with counts of its own (InvalidCastException for any other object).</summary>
    void BoxToNullable(LowBuilder e, TypeDesc t, int obj, Action pushAddr)
    {
        var vt = t.Instantiation[0];
        var (hv, vf) = FunctionLowering.NullableFields(t);
        int es = SizeOfAny(vt);
        pushAddr(); e.I32(0); e.I32(SizeOfStructOf(t)); e.Emit(LOp.MemoryFill);
        e.Get(obj);
        e.If();
        e.Get(obj); e.Call(UnboxFn(vt, exact: true)); e.Drop();
        pushAddr(); if (vf != 0) { e.I32(vf); e.Op(LOp.I32Add); } e.Get(obj); e.I32(IlContext.ObjectHeader); e.Op(LOp.I32Add); e.I32(es); e.Emit(LOp.MemoryCopy);
        pushAddr(); e.I32(1); e.Store(LOp.I32Store8, hv);
        if (Kinds.Counted(vt)) { pushAddr(); if (vf != 0) { e.I32(vf); e.Op(LOp.I32Add); } e.Call(Rt.RetainStruct(vt)); }
        e.End();
    }

    /// <summary>System.TypeCode of a primitive type (the widening's target), 0 for the others.</summary>
    static int TypeCodeOf(TypeDesc t) => t.Category switch
    {
        TypeFlags.Boolean => 3, TypeFlags.Char => 4, TypeFlags.SByte => 5, TypeFlags.Byte => 6, TypeFlags.Int16 => 7, TypeFlags.UInt16 => 8,
        TypeFlags.Int32 => 9, TypeFlags.UInt32 => 10, TypeFlags.Int64 => 11, TypeFlags.UInt64 => 12, TypeFlags.Single => 13, TypeFlags.Double => 14,
        _ => 0,
    };

    static int SizeOfStructOf(TypeDesc t) => ((DefType)t).InstanceFieldSize.AsInt;

    /// <summary>The offset of element 0 of an object[] (its length is at 12).</summary>
    const int ElemDataOffset = 16;

    /// <summary>A value of a primitive or enum type loaded from an address (as FunctionLowering.Load).</summary>
    static void LoadTyped(LowBuilder e, TypeDesc t, int offset)
    {
        switch (t.Category)
        {
            case TypeFlags.Boolean: case TypeFlags.Byte: e.Load(LOp.I32Load8U, offset); break;
            case TypeFlags.SByte: e.Load(LOp.I32Load8S, offset); break;
            case TypeFlags.Char: case TypeFlags.UInt16: e.Load(LOp.I32Load16U, offset); break;
            case TypeFlags.Int16: e.Load(LOp.I32Load16S, offset); break;
            case TypeFlags.Int64: case TypeFlags.UInt64: e.Load(LOp.I64Load, offset); break;
            case TypeFlags.Single: e.Load(LOp.F32Load, offset); break;
            case TypeFlags.Double: e.Load(LOp.F64Load, offset); break;
            case TypeFlags.Enum: LoadTyped(e, t.UnderlyingType, offset); break;
            default: e.Load(LOp.I32Load, offset); break;
        }
    }

    /// <summary>A value of a primitive or enum type stored at an address (the address first, then the value).</summary>
    static void StoreTyped(LowBuilder e, TypeDesc t, int offset)
    {
        switch (t.Category)
        {
            case TypeFlags.Boolean: case TypeFlags.Byte: case TypeFlags.SByte: e.Store(LOp.I32Store8, offset); break;
            case TypeFlags.Char: case TypeFlags.UInt16: case TypeFlags.Int16: e.Store(LOp.I32Store16, offset); break;
            case TypeFlags.Int64: case TypeFlags.UInt64: e.Store(LOp.I64Store, offset); break;
            case TypeFlags.Single: e.Store(LOp.F32Store, offset); break;
            case TypeFlags.Double: e.Store(LOp.F64Store, offset); break;
            case TypeFlags.Enum: StoreTyped(e, t.UnderlyingType, offset); break;
            default: e.Store(LOp.I32Store, offset); break;
        }
    }
}
