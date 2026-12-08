#nullable enable
using System.Collections.Generic;
using System.Linq;
using Il2Native.IL.Ir;
using Il2Native.IL.Types;
using Il2Native.Wasm;
using Internal.TypeSystem;
using WOp = Il2Native.Wasm.Op;

namespace Il2Native.IL.Lower;

// Adapters between exact and universal calling conventions (docs/design/SHIFT-4.md 2.2.3; CoreRT's CallingConventionConverter, made at
// compile time because wasm cannot make code at run time). A universal method takes each value of universal type by address (borrowed, as a
// struct argument is) and returns one through a buffer, the last parameter, as a struct result is. So a struct's position needs nothing; a
// position whose exact type is a primitive or an enum (a wasm value) is stored into a shadow-stack slot whose address is passed, and a
// primitive result is read back from its buffer. Reference-type arguments are the __Canon templates' (CanonicalSpecs.TemplateDispatch).
public sealed partial class IlCompiler
{
    readonly Dictionary<(MethodDesc Slot, MethodDesc Impl), WasmFunction> _univAdapters = new();

    /// <summary>The adapters made so far (piece B's report: bounded by slots reached × universal templates implementing them).</summary>
    internal int UniversalAdapterCount => _univAdapters.Count;

    /// <summary>The dispatch cases a slot of an exact owner over value types (IGet&lt;Point&gt;.Get, IList&lt;int&gt;.get_Item) gets for the universal
    /// templates whose universal form implements it: the template and the function to call with the slot's own parameters (the implementation
    /// itself when the conventions agree, else its adapter). Shift 6's dispatch writer adds them through piece D's IDispatchCases.</summary>
    internal IReadOnlyList<(TypeDesc Template, WasmFunction Fn)> UniversalCases(MethodDesc slot)
    {
        var cases = new List<(TypeDesc Template, WasmFunction Fn)>();
        foreach (var p in UniversalImplementations(slot)) cases.Add((p.Template, AdapterFor(slot, p.Impl)));
        return cases;
    }

    /// <summary>ResolveDispatch's part (each round): the universal implementations a slot's cases will call get compiled; true when one was queued.</summary>
    internal bool RequestUniversalCases(MethodDesc slot)
    {
        bool any = false;
        foreach (var (t, impl) in UniversalImplementations(slot))
            if (!_functions.ContainsKey(impl)) { _compiling = null; _dispatchWhy = (slot, t); FunctionFor(impl); _dispatchWhy = default; any = true; }
        return any;
    }

    IEnumerable<(TypeDesc Template, MethodDesc Impl)> UniversalImplementations(MethodDesc slot)
    {
        if (_univTemplates.Count == 0 || !IlContext.UniversalActive || slot.HasInstantiation || slot.OwningType is not InstantiatedType owner
            || owner.ContainsSignatureVariables(treatGenericParameterLikeSignatureVariable: true) || owner.IsCanonicalSubtype(CanonicalFormKind.Any))
            yield break;
        if (owner.ConvertToCanonForm(CanonicalFormKind.Universal) is not InstantiatedType uowner || uowner == owner) yield break;
        var uslot = _ctx.GetMethodForInstantiatedType(slot.GetTypicalMethodDefinition(), uowner);
        foreach (var t in new List<TypeDesc>(_univTemplates))
        {
            if (!_typeIds.ContainsKey(t) || !t.CanCastTo(uowner)) continue;
            if (Implementation(t, uslot) is { IsAbstract: false } impl) yield return (t, impl);
        }
    }

    /// <summary>The function a call of the exact slot's signature makes to the universal implementation: the implementation itself, or an adapter.</summary>
    WasmFunction AdapterFor(MethodDesc slot, MethodDesc impl)
    {
        var target = FunctionFor(impl);
        var es = slot.Signature; var us = impl.Signature;
        bool Converts(TypeDesc exact, TypeDesc univ) => Kinds.IsUniversal(univ) && Kinds.Of(exact) != VK.Struct;
        bool any = Converts(es.ReturnType, us.ReturnType) && !es.ReturnType.IsVoid;
        for (int i = 0; i < es.Length; i++) any |= Converts(es[i], us[i]);
        if (!any) return target;
        if (_univAdapters.TryGetValue((slot, impl), out var have)) return have;
        var f = Module.AddFunction("usg adapter " + slot + " -> " + impl, Sig(slot));
        _univAdapters[(slot, impl)] = f;
        var e = new Emitter(f);
        int first = es.IsStatic ? 0 : 1;
        bool retConv = !es.ReturnType.IsVoid && Converts(es.ReturnType, us.ReturnType);
        // (the slots: 8 bytes each, for every converted parameter and the result, below the stack pointer for the call's length)
        var slots = new List<int>();
        for (int i = 0; i < es.Length; i++) if (Converts(es[i], us[i])) slots.Add(i);
        int total = 8 * (slots.Count + (retConv ? 1 : 0));
        int sp = e.AddLocal(ValType.I32);
        e.GGet(StackPointer); e.I32(total); e.Op(WOp.I32Sub); e.Tee(sp); e.GSet(StackPointer);
        for (int k = 0; k < slots.Count; k++)
        {
            int i = slots[k];
            e.Get(sp); e.Get(first + i); e.Store(StoreOp(Kinds.Of(es[i])), 8 * k);
        }
        if (!es.IsStatic) e.Get(0);
        for (int i = 0; i < es.Length; i++)
        {
            int k = slots.IndexOf(i);
            if (k >= 0) { e.Get(sp); if (k != 0) { e.I32(8 * k); e.Op(WOp.I32Add); } }
            else e.Get(first + i);
        }
        // (a struct result's buffer is the slot's own last parameter; a primitive's is the adapter's slot)
        if (!es.ReturnType.IsVoid && Kinds.Of(es.ReturnType) == VK.Struct) e.Get(first + es.Length);
        else if (retConv)
        {
            // (zeroed first: the callee writes the value's own bytes, which a narrow type leaves short of the word)
            e.Get(sp); e.I64(0); e.Store(WOp.I64Store, 8 * slots.Count);
            e.Get(sp); e.I32(8 * slots.Count); e.Op(WOp.I32Add);
        }
        e.Call(target);
        if (retConv) { e.Get(sp); e.Load(ResultLoad(es.ReturnType), 8 * slots.Count); }
        e.Get(sp); e.I32(total); e.Op(WOp.I32Add); e.GSet(StackPointer);
        return f;
    }

    static WOp StoreOp(VK k) => k switch { VK.I64 => WOp.I64Store, VK.F32 => WOp.F32Store, VK.F64 => WOp.F64Store, _ => WOp.I32Store };
    /// <summary>A primitive result read from its buffer as the exact convention has it in a wasm value (narrow types extended as their sign says).</summary>
    static WOp ResultLoad(TypeDesc t)
    {
        var u = t.IsEnum ? t.UnderlyingType : t;
        return u.Category switch
        {
            TypeFlags.Boolean or TypeFlags.Byte => WOp.I32Load8U,
            TypeFlags.SByte => WOp.I32Load8S,
            TypeFlags.Int16 => WOp.I32Load16S,
            TypeFlags.UInt16 or TypeFlags.Char => WOp.I32Load16U,
            _ => Kinds.Of(t) switch { VK.I64 => WOp.I64Load, VK.F32 => WOp.F32Load, VK.F64 => WOp.F64Load, _ => WOp.I32Load },
        };
    }
}
