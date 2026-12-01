#nullable enable
using System;
using System.Linq;
using Il2Wasm.IL.Ir;
using Il2Wasm.IL.Memory;
using Il2Wasm.IL.Types;
using Il2Wasm.Wasm;
using Internal.TypeSystem;
using WOp = Il2Wasm.Wasm.Op;

namespace Il2Wasm.IL.Lower;

// The lookups of shared canonical code (docs/SPEC.md 6.6), after NativeAOT's generic dictionary lookups (ILCompiler.Compiler GenericDictionaryLookup.cs,
// GenericLookupResult.cs: a type handle, a cast, an allocator, a type's array, each from the generic context): a node of a template's instance method
// that names a type argument (typeof(T), `o is T`, (T)o, new List<T>(), new T[n]) is lowered to the exact type's id, found from `this` (the object's
// exact type, seen as an instance of the method's own definition) by evaluating the node's type expression over that instance's arguments
// (Boundary/DynTypes.cs: Lookup). The node itself carries the canonical form (X), which every pass sees; Node.I is the index of its runtime-determined
// form (Ir/RdRegistry.cs). A static method or a generic method has no `this` to ask: its operations still throw (the hidden context parameter is the
// next step).
sealed partial class FunctionLowering
{
    /// <summary>The runtime-determined type a node of shared code names, when this method can look it up (an instance method of a template).</summary>
    TypeDesc? RdTypeOf(Node n)
    {
        if (n.I == 0 || !IlContext.CanonEnabled || _body.Method is Internal.IL.Stubs.ILStubMethod) return null;
        var m = _body.Method;
        if (!(IlContext.IsCanonTemplate(m.OwningType) || StructCtx || GenericCtx) || m.IsGenericMethodDefinition) return null;
        var rd = RdRegistry.Get(n.I);
        // (a method or constructor of a shared generic struct: the arguments of the struct must have expressions; the first stands for them)
        if ((n.Op == Opc.Call || n.Op == Opc.NewObj) && rd is MethodDesc { HasInstantiation: false } sm0 && sm0.OwningType is { IsValueType: true, IsRuntimeDeterminedSubtype: true } so)
        {
            TypeDesc? first = null;
            for (int i = 0; i < so.Instantiation.Length; i++)
            {
                var a = so.Instantiation[i];
                if (a.IsRuntimeDeterminedSubtype) { if (C.RdExpression(a) == null) return null; first ??= a; }
            }
            return first;
        }
        // (a call of a generic method over type arguments: every argument must have an expression; the first stands for them)
        if ((n.Op == Opc.Call || n.Op == Opc.LdFtn) && rd is MethodDesc { HasInstantiation: true } gcall)
        {
            TypeDesc? first = null;
            for (int i = 0; i < gcall.Instantiation.Length; i++)
            {
                var a = gcall.Instantiation[i];
                if (a.IsRuntimeDeterminedSubtype) { if (C.RdExpression(a) == null) return null; first ??= a; }
            }
            if (gcall.OwningType is { IsValueType: true, IsRuntimeDeterminedSubtype: true } gso)
            {
                // (a generic method of a shared struct: the struct's arguments go in the record too)
                for (int i = 0; i < gso.Instantiation.Length; i++)
                {
                    var a = gso.Instantiation[i];
                    if (a.IsRuntimeDeterminedSubtype) { if (C.RdExpression(a) == null) return null; first ??= a; }
                }
            }
            else if (gcall.Signature.IsStatic && gcall.OwningType.IsRuntimeDeterminedSubtype) { if (C.RdExpression(gcall.OwningType) == null) return null; first ??= gcall.OwningType; }
            return first;
        }
        TypeDesc? t = n.Op switch
        {
            Opc.TypeOf or Opc.CastClass or Opc.IsInst or Opc.NewArr => rd as TypeDesc,
            Opc.NewObj => (rd as MethodDesc)?.OwningType is { IsValueType: false } nt ? nt : null,
            Opc.LdSFld or Opc.StSFld or Opc.LdSFldA => (rd as FieldDesc)?.OwningType,
            Opc.Call or Opc.LdFtn => rd is MethodDesc { Signature.IsStatic: true } sm ? sm.OwningType : null,
            _ => null,
        };
        return t != null && C.RdExpression(t) != null ? t : null;
    }

    readonly System.Collections.Generic.Dictionary<TypeDesc, int> _rdTids = new();

    /// <summary>The lookups of the method's nodes, made once on entry: the plan lets go of `this` after its last use in the IR, which these are not.</summary>
    int _rdCtx = -1;
    /// <summary>The method is a generic method over type arguments, shared code: its caller left the context record of its instantiation in the context global.</summary>
    /// <summary>The method is one of a shared generic struct (Span&lt;__Canon&gt;): its caller left the record of the struct's type arguments in the context global.</summary>
    bool StructCtx => IlContext.IsCanonStruct(_body.Method.OwningType);
    bool GenericCtx => _body.Method.HasInstantiation && !_body.Method.IsGenericMethodDefinition && _body.Method.IsCanonicalMethod(CanonicalFormKind.Any);
    /// <summary>The ldftn nodes a delegate's creation consumes (their instance is its target: the delegate's thunk sets the context).</summary>
    readonly System.Collections.Generic.HashSet<Node> _delegateLdFtns = new();

    void PrepareRdLookups()
    {
        if (!IlContext.CanonEnabled) return;
        if ((_body.Method.Signature.IsStatic && IlContext.IsCanonTemplate(_body.Method.OwningType) || GenericCtx || StructCtx) && _body.Blocks.Any(b => b.Code.Any(x => x.I != 0)))
        {
            // (a static method of a template: the instance it runs for is in the context global the caller set)
            _rdCtx = E.AddLocal(ValType.I32);
            E.GGet(C.CanonCtxGlobal()); E.Set(_rdCtx);
        }
        foreach (var b in _body.Blocks)
            foreach (var n in b.Code)
            {
                if (n.Op == Opc.NewObj && n.A.Length == 2 && n.A[1].Op == Opc.LdFtn && n.X is MethodDesc { OwningType.IsDelegate: true }) _delegateLdFtns.Add(n.A[1]);
                if (n.I != 0 && RdTypeOf(n) is { } t && !_rdTids.ContainsKey(t)) _rdTids[t] = RdTidNow(t);
                if (n.I != 0 && n.Op is Opc.Call or Opc.NewObj && RdTypeOf(n) != null && RdRegistry.Get(n.I) is MethodDesc { HasInstantiation: false, OwningType: { IsValueType: true, IsRuntimeDeterminedSubtype: true } } sc)
                    for (int i = 0; i < sc.OwningType.Instantiation.Length; i++)
                        if (sc.OwningType.Instantiation[i].IsRuntimeDeterminedSubtype && !_rdTids.ContainsKey(sc.OwningType.Instantiation[i])) _rdTids[sc.OwningType.Instantiation[i]] = RdTidNow(sc.OwningType.Instantiation[i]);
                if (n.I != 0 && n.Op is Opc.Call or Opc.LdFtn && RdTypeOf(n) != null && RdRegistry.Get(n.I) is MethodDesc { HasInstantiation: true } gc)
                {
                    for (int i = 0; i < gc.Instantiation.Length; i++)
                        if (gc.Instantiation[i].IsRuntimeDeterminedSubtype && !_rdTids.ContainsKey(gc.Instantiation[i])) _rdTids[gc.Instantiation[i]] = RdTidNow(gc.Instantiation[i]);
                    if (gc.OwningType is { IsValueType: true, IsRuntimeDeterminedSubtype: true } gco)
                        for (int i = 0; i < gco.Instantiation.Length; i++)
                            if (gco.Instantiation[i].IsRuntimeDeterminedSubtype && !_rdTids.ContainsKey(gco.Instantiation[i])) _rdTids[gco.Instantiation[i]] = RdTidNow(gco.Instantiation[i]);
                }
            }
    }

    /// <summary>The local holding the exact id of the type a node names.</summary>
    int RdTid(Node n, TypeDesc rdType) => _rdTids.TryGetValue(rdType, out int l) ? l : RdTidNow(rdType);

    int RdTidNow(TypeDesc rdType)
    {
        var m = _body.Method;
        var def = m.OwningType.GetTypeDefinition();
        C.Reflectable(def);
        int tid = E.AddLocal(ValType.I32);
        if (StructCtx && GenericCtx)
        {
            // (a generic method of a shared generic struct: the record holds the struct's arguments, then the method's)
            E.I32(0); E.Get(_rdCtx); E.I32(-100 - m.OwningType.Instantiation.Length); E.I32Addr(C.RdExpression(rdType)!);
            E.Call(C.FunctionFor(C.CoreMethod("Il2Wasm.Runtime", "DynTypes", "LookupGM")));
        }
        else if (StructCtx)
        {
            // (a shared generic struct's method: the record the caller left holds the struct's own type arguments)
            E.I32(0); E.Get(_rdCtx); E.I32(-3); E.I32Addr(C.RdExpression(rdType)!);
            E.Call(C.FunctionFor(C.CoreMethod("Il2Wasm.Runtime", "DynTypes", "LookupGM")));
        }
        else if (GenericCtx)
        {
            // (a generic method: its own parameters from the context record, the owner's from this or the record's instance)
            if (m.Signature.IsStatic || m.OwningType.IsValueType) E.I32(0); else E.Get(0);
            E.Get(_rdCtx);
            if (m.OwningType.HasInstantiation) E.Tid(C.TypeId(def)); else E.I32(-1);
            E.I32Addr(C.RdExpression(rdType)!);
            E.Call(C.FunctionFor(C.CoreMethod("Il2Wasm.Runtime", "DynTypes", "LookupGM")));
        }
        else
        {
            E.Get(_rdCtx >= 0 ? _rdCtx : 0); E.Tid(C.TypeId(def)); E.I32Addr(C.RdExpression(rdType)!);
            E.Call(C.FunctionFor(C.CoreMethod("Il2Wasm.Runtime", "DynTypes", _rdCtx >= 0 ? "LookupOn" : "Lookup")));
        }
        E.Set(tid);
        return tid;
    }

    /// <summary>The address of a static field of an instance a node names: its block of statics for the exact instance, plus the field's offset.</summary>
    bool TryRdStaticAddr(Node n, FieldDesc f)
    {
        if (n.I == 0 || RdTypeOf(n) is not { } owner || f.IsLiteral || f.HasRva || !IlContext.IsCanonTemplate(f.OwningType)) return false;
        C.Constructed(f.OwningType); // (the owner is a template too: its statics and static constructor exist)
        if (f.IsThreadStatic) C.NoteDynThreadStatics();
        IlCompiler.NoteRdOwner(f.OwningType);
        int tid = RdTid(n, owner);
        bool refBlock = Kinds.Of(f.FieldType) == VK.Ref || Kinds.Of(f.FieldType) == VK.Struct && Kinds.Counted(f.FieldType);
        E.Get(tid); E.I32(f.IsThreadStatic ? (f.HasGCStaticBase ? 3 : 2) : refBlock ? 1 : 0);
        E.Call(C.FunctionFor(C.CoreMethod("Il2Wasm.Runtime", "DynTypes", "StaticBase")));
        E.I32(f.Offset.AsInt); E.Op(WOp.I32Add);
        return true;
    }

    /// <summary>A call of a static method of an instance: the instance it runs for is put in the context global before the call, and its statics made.</summary>
    void RdStaticCallContext(Node n)
    {
        if (n.I == 0 || RdTypeOf(n) == null) return;
        PushContextValue(n);
        E.GSet(C.CanonCtxGlobal());
    }

    /// <summary>Pushes what a callee of a tagged node reads in the context global: the record of a generic method's instantiation, or the instance a static method of a made instance
    /// runs for (its statics made first).</summary>
    void PushContextValue(Node n)
    {
        var owner = RdTypeOf(n)!;
        if (RdRegistry.Get(n.I) is MethodDesc { HasInstantiation: false } smm && smm.OwningType is { IsValueType: true, IsRuntimeDeterminedSubtype: true } sowner)
        {
            // (a shared generic struct's method: the record of the struct's type arguments, chained like a generic method's)
            int stotal = sowner.Instantiation.Length, schunks = (stotal + 2) / 3;
            int smore = E.AddLocal(ValType.I32);
            E.I32(0); E.Set(smore);
            for (int k = schunks - 1; k >= 0; k--)
            {
                E.I32(-1); E.I32(k == 0 ? stotal : stotal - 3 * k);
                for (int j = 0; j < 3; j++)
                {
                    int i = 3 * k + j;
                    if (i >= stotal) { E.I32(-1); continue; }
                    var a = sowner.Instantiation[i];
                    if (a.IsRuntimeDeterminedSubtype) E.Get(RdTid(n, a));
                    else { C.TypeId(a); C.Reflectable(a); E.Tid(C.TypeId(a)); }
                }
                E.Get(smore);
                E.Call(C.FunctionFor(C.CoreMethod("Il2Wasm.Runtime", "DynTypes", "MethodContext")));
                E.Set(smore);
            }
            E.Get(smore);
            return;
        }
        if (RdRegistry.Get(n.I) is MethodDesc { HasInstantiation: true } gm)
        {
            // (a generic method over type arguments: the record of its instantiation, with the instance a static method of a made instance runs for)
            var gids = new System.Collections.Generic.List<TypeDesc>();
            if (gm.OwningType is { IsValueType: true, IsRuntimeDeterminedSubtype: true } gown) for (int i = 0; i < gown.Instantiation.Length; i++) gids.Add(gown.Instantiation[i]);
            for (int i = 0; i < gm.Instantiation.Length; i++) gids.Add(gm.Instantiation[i]);
            int total = gids.Count, chunks = (total + 2) / 3;
            int more = E.AddLocal(ValType.I32);
            E.I32(0); E.Set(more);
            void Id(int i)
            {
                if (i >= total) { E.I32(-1); return; }
                var a = gids[i];
                if (a.IsRuntimeDeterminedSubtype) E.Get(RdTid(n, a));
                else { C.TypeId(a); C.Reflectable(a); E.Tid(C.TypeId(a)); }
            }
            // (the record is a chain of three ids a link, made from the last link back)
            for (int k = chunks - 1; k >= 0; k--)
            {
                if (k == 0)
                {
                    if (gm.Signature.IsStatic && gm.OwningType.IsRuntimeDeterminedSubtype && !gm.OwningType.IsValueType)
                    {
                        int ot = RdTid(n, gm.OwningType);
                        E.Get(ot); E.Call(C.FunctionFor(C.CoreMethod("Il2Wasm.Runtime", "DynTypes", "EnsureStatics")));
                        E.Get(ot);
                    }
                    else E.I32(-1);
                    E.I32(total);
                }
                else { E.I32(-1); E.I32(total - 3 * k); }
                Id(3 * k); Id(3 * k + 1); Id(3 * k + 2);
                E.Get(more);
                E.Call(C.FunctionFor(C.CoreMethod("Il2Wasm.Runtime", "DynTypes", "MethodContext")));
                E.Set(more);
            }
            E.Get(more);
            return;
        }
        int tid = RdTid(n, owner);
        E.Get(tid); E.Call(C.FunctionFor(C.CoreMethod("Il2Wasm.Runtime", "DynTypes", "EnsureStatics")));
        E.Get(tid);
    }

    /// <summary>A node of shared code lowered through a lookup (typeof, a cast, a type test, an array); false: it is not one.</summary>
    bool TryRdOp(Node n)
    {
        if (n.Op is not (Opc.TypeOf or Opc.CastClass or Opc.IsInst or Opc.NewArr or Opc.LdFtn) || n.Op == Opc.LdFtn && _delegateLdFtns.Contains(n) || RdTypeOf(n) is not { } rdType) return false;
        if (n.Op == Opc.LdFtn && n.X is MethodDesc { Signature.IsStatic: false })
        {
            E.I32Addr(C.StringLiteral("a function pointer to an instance generic method over a type argument")); E.Call(C.FunctionFor(C.CoreMethod("Il2Wasm.Runtime", "DynTypes", "Unsupported")));
            E.I32(0); Set(n);
            return true;
        }
        int tid = RdTid(n, rdType);
        switch (n.Op)
        {
            case Opc.TypeOf:
                E.Get(tid); E.Call(C.FunctionFor(C.CoreMethod("System", "Type", "FromId"))); Set(n);
                return true;
            case Opc.LdFtn:
                // (a function pointer to a static method of a made instance: the fat pointer, which a calli tests: FunctionLowering's CallI)
                IlCompiler.NoteFatSig(C.FunctionFor((MethodDesc)n.X!).Type);
                E.I32Fn(C.Module, C.FunctionFor((MethodDesc)n.X!)); PushContextValue(n); E.Call(C.FunctionFor(C.CoreMethod("Il2Wasm.Runtime", "DynTypes", "FatPointer")));
                Set(n);
                return true;
            case Opc.NewArr:
                if (n.Type is ArrayType nat && IlContext.IsCanonStruct(nat.ElementType)) C.NoteCanonStructArray(nat);
                Get(n.A[0]); E.Get(tid); E.Call(C.FunctionFor(C.CoreMethod("Il2Wasm.Runtime", "DynTypes", "NewRefArray")));
                Set(n);
                return true;
            default:
            {
                int o = E.AddLocal(ValType.I32);
                var isInst = C.FunctionFor(C.CoreMethod("Il2Wasm.Runtime", "DynTypes", "IsInstance"));
                Get(n.A[0]); E.Set(o);
                if (n.Op == Opc.CastClass)
                {
                    E.Get(o); E.If();
                    E.Get(o); E.Get(tid); E.Call(isInst); E.Op(WOp.I32Eqz);
                    E.If(); E.Get(o); E.Get(tid); E.Call(C.FunctionFor(C.CoreMethod("Il2Wasm.Runtime", "DynTypes", "CastFailed"))); E.End();
                    E.End();
                    E.Get(o);
                }
                else
                {
                    E.Get(o); E.If(ValType.I32);
                    E.Get(o); E.Get(tid); E.Call(isInst); E.If(ValType.I32); E.Get(o); E.Else(); E.I32(0); E.End();
                    E.Else(); E.I32(0); E.End();
                }
                if (LoadRetains(n)) { Rc(n, RcCategory.Generic); E.Call(RetainFn(n)); }
                Set(n);
                return true;
            }
        }
    }
}
