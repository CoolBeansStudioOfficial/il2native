#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using Il2Native.IL.Ir;
using Il2Native.IL.Lower;
using Internal.TypeSystem;

namespace Il2Native.IL.Memory;

// The roots of Top memory type sets that a later analysis replaces with proven sets. Each rule is
// called by TypeSets.cs where the root was made, answers what it can prove or null (unknown, as before), and is monotone: it
// reads the solve's variables through ReadVar/ReadKey (the asking method is registered as a reader, so it runs again when they
// grow) and writes through Write/WriteAddr. It decides nothing from the order of the solve. Switches: IL2NATIVE_NO_TYPE_ROOTS=1
// (every rule off: the rules before), IL2NATIVE_NO_ROOT_SPANS, IL2NATIVE_NO_ROOT_REFLECT, IL2NATIVE_NO_ROOT_DELEGATES (one rule each).
// IL2NATIVE_TYPEROOTS_TRACE=1 prints what each rule found per solve.
//
// 1. Element addresses (SpanElementAddress, LocalAddress). A span's element address is Unsafe.Add over Span._reference, whose
//    address set the solve already has (ref fields). The element arithmetic of TypeSets.cs (ElementAddress) places it only when
//    every key is an array's elements or an [InlineArray] field. These rules place the other blocks a span is made over:
//    - an [InlineArray] LOCAL of references (C#'s params and collection-expression buffers, <>y__InlineArrayN<T>): its
//      address names its element field's key, the same key the element field of every buffer of that struct type has (one
//      key for all buffers of one type: a join, so sound). Every way to the buffer's memory then names that key: LocA,
//      Unsafe.As<TBuffer, T> (element 0), Unsafe.Add on it (element i, below), a field address (LdFldA: the field's key),
//      and a by-value copy read by ldfld (the field's key). An address of it that escapes escapes a Field key, which
//      EscapeKeys follows (it skips the one key of every frame variable, whose reads are unknown).
//    - Unsafe.Add/Subtract/AddByteOffset/SubtractByteOffset on a ref of a reference type, over a set of such blocks, stays in
//      them: an array's elements stay its elements, an [InlineArray] field or buffer stays its element field, and a span made
//      over a struct's field (CoreLib's TwoObjects/ThreeObjects: CreateReadOnlySpan(ref two.Arg0, 2)) stays in the
//      owner's fields of the same type (every one of them: a span of one field over-approximates). A frame variable's one
//      key (LocalKey) stays unknown.
//    Only a ref of a reference type is placed: a struct element's fields are read by field address, which names the field's
//    own key wherever the struct lives.
// 2. Reflection results (ReflectionInvokeResult).
//    - Meta.ArgsFrom's Rt.Borrow<object>: the objects a reflection call's thunk is given. A reference argument is what the
//      caller's object[] held (Elem(object)); a value argument is a box from that array or the box CheckArguments made when it
//      converted the argument to the parameter's type: a box of a value-type parameter type (or an enum's underlying type) of a
//      method or constructor whose record keeps a thunk. Before: a box of every value type, which passed the cap (Top).
//    - TypeInfo.Invoke(thunk, target, args): the join of the results of the thunks the call can run, by the member kind of the
//      caller: a FieldInfo's (RuntimeFieldInfo.GetValueInternal and SetValueInternal: the field record's thunk, Field or
//      Literal), a MethodInfo's (Method) or a ConstructorInfo's (Ctor). Any other caller (the attribute factories): unknown.
//    Sound because the records hold no thunk the solve does not cover in a round whose sets are used: a thunk imported late
//    handles references, which makes another round (Solver.Late, NeedsAnotherRound), and an uncovered method's result is
//    unknown (VarId).
// 3. Delegate-only external parameters (ExternalParameter, DelegateParamWrites). A method whose address only delegate creations
//    take (`newobj D(target, ldftn m)`) is called only by D's Invoke (and Invoke of D's variant relatives, and shared code's
//    canonical D), with Invoke's arguments, and its parameter 0 is the creation's target when the delegate is closed. So its
//    parameters are not unknown: each Invoke writes its arguments into the parameters of the methods D's creation sites name
//    (over the receiver's exact types when known), each creation writes its target, and the parameters start empty. The four
//    shapes (k: Invoke's parameters, p: m's, `this` counted): p = k + 1 closed (over an instance, or a static's first
//    parameter: an extension method's delegate): parameter 0 the target, parameter j Invoke's argument j - 1; p = k open (an
//    open instance delegate: Invoke's argument 0 is `this`; or a plain static): parameter j Invoke's argument j. A multicast
//    delegate (Combine, WithList) runs every method of its list, each made by a creation of D, so writing to every method D's
//    creation sites name covers it. The creation index is the summaries' (MethodSummary.Delegates, FunctionPointers): a method
//    qualifies when every ldftn/ldvirtftn of it is a delegate creation's, it is not a root, not Il2Native.Runtime's, not an
//    attribute constructor or a finalizer, not a value type's instance method (its `this` is an address into the box), and its
//    shape is one of the four for every D it is made under. Off (every such parameter unknown, as before) when the delegate
//    model is off, a delegate is made dynamically (CreateDelegate, a function pointer's delegate, the object-array thunks), or a
//    delegate can be invoked by its arguments' array (DynamicInvoke: Rt.DynamicInvokeRaw) or BeginInvoke is reached.
public sealed partial class ProgramSolution
{
    static readonly bool s_noTypeRoots = Environment.GetEnvironmentVariable("IL2NATIVE_NO_TYPE_ROOTS") == "1";
    static readonly bool s_noRootSpans = s_noTypeRoots || Environment.GetEnvironmentVariable("IL2NATIVE_NO_ROOT_SPANS") == "1";
    /// <summary>IL2NATIVE_ROOT_SPANS_BREAK=1 (SPEC 7 twin, the rule broken): an element move names only the block its ref
    /// started at, not the block's other slots (c745's span over two fields fails).</summary>
    static readonly bool s_rootSpansBreak = Environment.GetEnvironmentVariable("IL2NATIVE_ROOT_SPANS_BREAK") == "1";
    static readonly bool s_noRootReflect = s_noTypeRoots || Environment.GetEnvironmentVariable("IL2NATIVE_NO_ROOT_REFLECT") == "1";
    static readonly bool s_noRootDelegates = s_noTypeRoots || Environment.GetEnvironmentVariable("IL2NATIVE_NO_ROOT_DELEGATES") == "1";
    static readonly bool s_typeRootsTrace = Environment.GetEnvironmentVariable("IL2NATIVE_TYPEROOTS_TRACE") == "1";

    // ------------------------------------------------------------------ 1. element addresses

    /// <summary>The address of a frame variable (LocA) the solve can place: an [InlineArray] local whose element is a reference names its
    /// element field's key (shared by every buffer of that struct type). Null: not one (the frame's one key, as before).</summary>
    internal IdSet? LocalAddress(MethodDesc m, Node loca)
    {
        if (s_noRootSpans || _tokMode || loca.Type is not ByRefType { ParameterType: var lt }) return null;
        return InlineElementField(lt) is { } ef ? Pool.Of(Keys.Intern(FKey(ef))) : null;
    }

    readonly Dictionary<TypeDesc, FieldDesc?> _inlineElementField = new();

    /// <summary>The one declared field of an [InlineArray] struct, when it holds a reference; else null.</summary>
    FieldDesc? InlineElementField(TypeDesc t)
    {
        if (t is not MetadataType { IsValueType: true, IsInlineArray: true } st) return null;
        if (_inlineElementField.TryGetValue(t, out var known)) return known;
        FieldDesc? only = null;
        bool one = true;
        foreach (var x in st.GetFields()) { if (x.IsStatic) continue; if (only != null) { one = false; break; } only = x; }
        return _inlineElementField[t] = one && only != null && Kinds.Of(only.FieldType) == VK.Ref ? only : null;
    }

    /// <summary>The address a call returns when it moves a reference's address within the block it names (Unsafe.Add, Subtract,
    /// AddByteOffset, SubtractByteOffset on a ref of a reference type): the keys of those blocks (see the file's header), or null (not
    /// such a call, or an operand the solve cannot place).</summary>
    internal IdSet? SpanElementAddress(MethodDesc callee, Node call, Func<Node, IdSet?> addrOf)
    {
        if (s_noRootSpans || _tokMode || call.A.Length == 0 || !IsRef(call.A[0])) return null;
        if (!ElementArithmetic(callee, callee) || callee.Signature[0] is not ByRefType { ParameterType: var et } || Kinds.Of(et) != VK.Ref) return null;
        return addrOf(call.A[0]) is { } inner ? s_rootSpansBreak ? inner : BlockKeys(inner, ForwardMove(callee, call)) : null;
    }

    static readonly bool s_noForwardSiblings = Environment.GetEnvironmentVariable("IL2NATIVE_NO_FORWARD_SIBLINGS") == "1";

    /// <summary>An element move that can only go forward from its ref: Unsafe.Add or AddByteOffset whose ref is a span's start
    /// (a load of Span&lt;T&gt;._reference or ReadOnlySpan&lt;T&gt;._reference: a span's index and its slices' starts are unsigned, never
    /// below the start), or whose offset is a constant of 0 or more. Subtract, a negative or unknown offset from any other ref: not
    /// forward. IL2NATIVE_NO_FORWARD_SIBLINGS=1: never forward (the full set of same-typed fields, the rule before).</summary>
    static bool ForwardMove(MethodDesc callee, Node call)
    {
        if (s_noForwardSiblings || callee.GetName() is not ("Add" or "AddByteOffset") || call.A.Length != 2) return false;
        if (call.A[0] is { Op: Opc.LdFld, X: FieldDesc rf } && rf.GetName() == "_reference" && rf.OwningType is MetadataType st
            && st.GetName() is "Span`1" or "ReadOnlySpan`1" && st.GetNamespace() == "System") return true;
        var off = call.A[1];
        while (off.Op == Opc.Conv && off.A.Length == 1) off = off.A[0];
        return off.Op == Opc.Const && off.I is >= 0 and <= int.MaxValue;
    }

    /// <summary>The keys of the blocks an address set names (an element moved on stays in its block); null: one key is not a block.</summary>
    IdSet? BlockKeys(IdSet keys, bool forward)
    {
        if (keys.IsEmpty) return keys;
        var ids = new List<int>();
        foreach (int k in keys.Items)
        {
            if (k == LocalKey) return null;
            var key = Keys[k];
            switch (key.Kind)
            {
                case KeyKind.Elem: ids.Add(k); break;
                // (a frame variable of its own, IL2NATIVE_LOCAL_KEYS=1: one variable is one block)
                case KeyKind.Var when IsLocalVarKey(key): ids.Add(k); break;
                case KeyKind.Field or KeyKind.Static when key.Target is FieldDesc f:
                    ids.Add(k);
                    if (InlineElementField(f.FieldType) is { } ef) { ids.Add(Keys.Intern(FKey(ef))); break; }
                    // (a span over a field: the owner's other fields of the same type, which a span of several fields may also name; a
                    // forward move (ForwardMove) only those of an instance field at or after f's offset in our layout, where element
                    // arithmetic over the object lands; a static, or an offset the layout cannot give: every one of them)
                    if (f.OwningType is MetadataType owner)
                    {
                        int at = forward && !f.IsStatic ? OffsetOrMinus(f) : -1;
                        foreach (var g in owner.GetFields())
                            if (g.IsStatic == f.IsStatic && g != f && g.FieldType == f.FieldType && (at < 0 || OffsetOrMinus(g) is var go && (go < 0 || go >= at)))
                                ids.Add(Keys.Intern(FKey(g)));
                    }
                    break;
                default: return null;
            }
        }
        return Pool.Of(ids);
    }

    /// <summary>An instance field's offset in our layout (FieldDesc.Offset, as Types/IlContext.FieldOffset reads it), or -1 when the
    /// layout cannot give one: LayoutInt.Indeterminate, the offset of a field after a field whose size depends on a shared type
    /// argument. Any other failure of the layout is the layout's error and is not caught.</summary>
    static int OffsetOrMinus(FieldDesc f) => f.Offset is var o && o.IsIndeterminate ? -1 : o.AsInt;

    static readonly bool s_noEscapeSiblings = Environment.GetEnvironmentVariable("IL2NATIVE_NO_ESCAPE_SIBLINGS") == "1";

    /// <summary>The keys that escape with an escaping address set: with each reference-typed field or static, the owner's other
    /// fields of the same type and staticness. Element arithmetic the solve does not follow, from one field's address, reaches
    /// them (a span made over the first of a struct's same-typed fields: CoreLib's TwoObjects, CreateReadOnlySpan(ref two.Arg0, 2)),
    /// so their memory is read and written through the Slot keys as well. A larger escape set: sound. IL2NATIVE_NO_ESCAPE_SIBLINGS=1:
    /// the named keys alone, the rule before.</summary>
    internal IdSet EscapeSiblings(IdSet keys)
    {
        if (s_noEscapeSiblings || s_noRootSpans) return keys;
        List<int>? more = null;
        foreach (int k in keys.Items)
        {
            if (k == LocalKey) continue;
            var key = Keys[k];
            if (key.Kind is not (KeyKind.Field or KeyKind.Static) || key.Target is not FieldDesc f || Kinds.Of(f.FieldType) != VK.Ref || f.OwningType is not MetadataType owner) continue;
            foreach (var g in owner.GetFields())
                if (g != f && g.IsStatic == f.IsStatic && g.FieldType == f.FieldType) (more ??= []).Add(Keys.Intern(FKey(g)));
        }
        return more == null ? keys : Pool.Join(keys, Pool.Of(more));
    }

    // ------------------------------------------------------------------ 2. reflection results

    /// <summary>What a reflection call gives the code: Meta.ArgsFrom's Rt.Borrow&lt;object&gt; (a thunk's arguments) and TypeInfo.Invoke's
    /// result (a thunk's result), from the thunks the records keep (see the file's header). Null: not such a call, or unknown.</summary>
    internal IdSet? ReflectionInvokeResult(MethodDesc callee, Node call)
    {
        if (s_noRootReflect || _tokMode || _ts is not { } st || _curMethod is not { } m || !TypeSetsSolving) return null;
        if (IsBorrowObject(callee) && m.OwningType is MetadataType mo && mo.GetName() == "Meta" && mo.GetNamespace() == "Il2Native.Runtime" && m.GetName() == "ArgsFrom")
            return Join(ThunkArgumentBoxes(), ReadKey(st, MemKey.Elem(_all![0].Context.GetWellKnownType(WellKnownType.Object)), null, m));
        if (callee.GetName() == "Invoke" && callee.Signature.IsStatic && callee.Signature.Length == 3 && callee.OwningType is MetadataType ti && ti.GetName() == "TypeInfo" && ti.GetNamespace() == "Il2Native.Runtime")
        {
            ReflectionThunk.Kind[]? kinds = DerivesFrom(m.OwningType, "System.Reflection", "FieldInfo") ? [ReflectionThunk.Kind.Field, ReflectionThunk.Kind.Literal]
                : DerivesFrom(m.OwningType, "System.Reflection", "ConstructorInfo") ? [ReflectionThunk.Kind.Ctor]
                : DerivesFrom(m.OwningType, "System.Reflection", "MethodInfo") ? [ReflectionThunk.Kind.Method] : null;
            if (kinds == null) return null;
            IdSet? acc = IdSet.Empty;
            foreach (var t in Thunks()) if (Array.IndexOf(kinds, t.What) >= 0) { acc = Join(acc, ReadVar(st, new Var(VarKind.Ret, t, 0, default), m)); if (acc == null) break; }
            return acc;
        }
        return null;
    }

    /// <summary>The solve is running (the rules are asked only from it).</summary>
    bool TypeSetsSolving => _curState != null;

    State? _rootsFor;
    List<ReflectionThunk>? _thunks;
    IdSet? _thunkBoxes;

    void RootsBegin()
    {
        if (ReferenceEquals(_rootsFor, _ts)) return;
        _rootsFor = _ts;
        _thunks = null; _thunkBoxes = null; _dlgOnly = null; _dlgBy = null; _dlgOff = null;
    }

    /// <summary>The reflection thunks the solve covers, in the solution's order.</summary>
    List<ReflectionThunk> Thunks()
    {
        RootsBegin();
        if (_thunks != null) return _thunks;
        _thunks = [.. Methods.Items.OfType<ReflectionThunk>()];
        if (s_typeRootsTrace) Console.Error.WriteLine($"typeroots: {_thunks.Count} reflection thunks covered ({string.Join(", ", _thunks.GroupBy(t => t.What).OrderBy(g => g.Key).Select(g => g.Key + " " + g.Count()))})");
        return _thunks;
    }

    /// <summary>The boxes a method or constructor thunk's value argument can be after CheckArguments: of each value-type parameter type
    /// (by-ref stripped; a Nullable's T; an enum's underlying type too) the solve constructs.</summary>
    IdSet ThunkArgumentBoxes()
    {
        var thunks = Thunks();
        if (_thunkBoxes is { } known) return known;
        var ids = new SortedSet<int>();
        void Add(TypeDesc t) { if (Exact(t) is { } e) foreach (int i in e.Items) ids.Add(i); }
        foreach (var t in thunks)
        {
            if (t.What is not (ReflectionThunk.Kind.Method or ReflectionThunk.Kind.Ctor) || t.Ctor is not { } target) continue;
            for (int i = 0; i < target.Signature.Length; i++)
            {
                var pt = target.Signature[i] is ByRefType br ? br.ParameterType : target.Signature[i];
                if (!pt.IsValueType) continue;
                Add(pt);
                if (pt.IsEnum) Add(pt.UnderlyingType);
            }
        }
        _thunkBoxes = Pool.Of(ids);
        if (s_typeRootsTrace) Console.Error.WriteLine($"typeroots: thunk argument boxes {ids.Count}");
        return _thunkBoxes.Value;
    }

    // ------------------------------------------------------------------ 3. delegate-only external parameters

    // (per solve) the methods whose parameters are written by Invoke and creations instead of being unknown, with their shape for
    // each delegate type (true: closed); the methods each delegate type's creations name; why the rule is off (null: on)
    Dictionary<MethodDesc, Dictionary<TypeDesc, bool>>? _dlgOnly;
    Dictionary<TypeDesc, List<MethodDesc>>? _dlgBy;
    string? _dlgOff;

    /// <summary>The set an external parameter starts with: empty for a method that is external only because delegate creations take its
    /// address (its parameters are then written by every Invoke and creation that can reach it, DelegateParamWrites); null (unknown) for
    /// any other.</summary>
    internal IdSet? ExternalParameter(MethodDesc m, int index) => DelegateOnly().ContainsKey(m) ? IdSet.Empty : null;

    Dictionary<MethodDesc, Dictionary<TypeDesc, bool>> DelegateOnly()
    {
        RootsBegin();
        if (_dlgOnly != null) return _dlgOnly;
        _dlgOnly = new(); _dlgBy = new();
        _dlgOff = s_noRootDelegates ? "switched off" : _tokMode ? "the token solve" : s_noDelegateModel ? "no delegate model" : _dlgDynamic ? "a delegate is made dynamically" : null;
        if (_dlgOff == null)
            foreach (var m in Methods.Items)
            {
                if (Summary(m) is not { } su) continue;
                foreach (var c in su.Calls.Concat(su.Intrinsics))
                    if (c.GetName() is "DynamicInvokeRaw" or "DynamicInvokeImpl" or "BeginInvoke" or "EndInvoke" && (c.OwningType.IsDelegate || c.OwningType is MetadataType ct && (ct.GetName() == "Delegate" && ct.GetNamespace() == "System" || ct.GetName() == "Rt" && ct.GetNamespace() == "Il2Native.Runtime")))
                    { _dlgOff = "a delegate can be invoked dynamically (" + c + ")"; break; }
                if (_dlgOff != null) break;
            }
        if (_dlgOff != null) { if (s_typeRootsTrace) Console.Error.WriteLine("typeroots: delegate parameters off: " + _dlgOff); return _dlgOnly; }
        // (the summaries' creation index: every creation's delegate type and method, and every address taken)
        var addressTaken = new Dictionary<MethodDesc, int>();
        var created = new Dictionary<MethodDesc, int>();
        foreach (var m in Methods.Items)
            if (Summary(m) is { } su)
            {
                foreach (var f in su.FunctionPointers) addressTaken[f] = addressTaken.GetValueOrDefault(f) + 1;
                foreach (var d in su.Delegates)
                {
                    created[d.Target] = created.GetValueOrDefault(d.Target) + 1;
                    if (!_dlgBy.TryGetValue(d.Delegate, out var l)) _dlgBy[d.Delegate] = l = [];
                    if (!l.Contains(d.Target)) l.Add(d.Target);
                }
            }
        var roots = ExternalRoots ?? [];
        int refused = 0;
        foreach (var (d, ms) in _dlgBy)
        {
            var invoke = d.GetMethods().FirstOrDefault(IlCompiler.IsDelegateInvoke);
            foreach (var m in ms)
            {
                if (_dlgOnly.TryGetValue(m, out var shapes) && shapes == null) continue;
                bool? closed = invoke == null ? null : (m.Signature.Length + (m.Signature.IsStatic ? 0 : 1) - invoke.Signature.Length) switch { 1 => true, 0 => false, _ => null };
                bool ok = closed != null && created.GetValueOrDefault(m) == addressTaken.GetValueOrDefault(m) && !roots.Contains(m)
                    && m.OwningType is MetadataType ot && ot.GetNamespace() != "Il2Native.Runtime" && !(m.IsConstructor && DerivesFrom(ot, "System", "Attribute"))
                    && !(m.GetName() == "Finalize" && !m.Signature.IsStatic) && !(ot.IsValueType && !m.Signature.IsStatic);
                if (!ok) { _dlgOnly[m] = null!; refused++; continue; }
                (_dlgOnly[m] = shapes ?? new())[d] = closed!.Value;
            }
        }
        foreach (var m in _dlgOnly.Where(x => x.Value == null).Select(x => x.Key).ToList()) _dlgOnly.Remove(m);
        if (s_typeRootsTrace) Console.Error.WriteLine($"typeroots: delegate parameters: {_dlgOnly.Count} methods made only into delegates ({_dlgOnly.Values.Count(s => s.Values.Any(c => c))} closed under some type), {refused} refused, {_dlgBy.Count} delegate types");
        return _dlgOnly;
    }

    /// <summary>A delegate's Invoke writes its arguments into the parameters of the methods its creations name; a creation writes its target
    /// into a closed delegate's parameter 0 (see the file's header). Called by TypeSets.cs's Sinks for every call and newobj.</summary>
    internal void DelegateParamWrites(MethodDesc caller, Node n, Func<Node, IdSet?> of, Action<MethodDesc> enqueue, Dictionary<int, IdSet?> addrs)
    {
        if (s_noRootDelegates || _tokMode || _ts is not { } st || n.X is not MethodDesc cm || !cm.OwningType.IsDelegate) return;
        var only = DelegateOnly();
        if (only.Count == 0) return;
        if (n.Op == Opc.NewObj)
        {
            // (a creation: its target into a closed method's parameter 0)
            if (n.A.Length == 2 && n.A[1].Op is Opc.LdFtn or Opc.LdVirtFtn && n.A[1].X is MethodDesc tm && only.TryGetValue(tm, out var sh) && sh.TryGetValue(cm.OwningType, out bool cl) && cl && n.A[0].Kind == VK.Ref)
                Write(st, new Var(VarKind.Param, tm, 0, default), of(n.A[0]), enqueue);
            return;
        }
        if (n.Op != Opc.Call || !IlCompiler.IsDelegateInvoke(cm) || n.A.Length == 0) return;
        // (the delegate types the receiver can be: its exact types, or every type made whose Invoke this call can be)
        // (shared code's canonical D: every instance of its definition, whatever the receiver's set says)
        var types = new List<TypeDesc>();
        var dc = cm.OwningType;
        bool canon = dc.IsCanonicalSubtype(CanonicalFormKind.Any);
        if (!canon && n.A[0].Kind == VK.Ref && Real(of(n.A[0])) is { } rs) { foreach (int i in rs.Items) types.Add(TypeOfId(i)); }
        else foreach (var x in _dlgBy!.Keys) if (x == dc || (canon ? x.GetTypeDefinition() == dc.GetTypeDefinition() : x.CanCastTo(dc))) types.Add(x);
        foreach (var d in types)
        {
            if (!_dlgBy!.TryGetValue(d, out var ms)) continue;
            foreach (var tm in ms)
            {
                if (!only.TryGetValue(tm, out var sh) || !sh.TryGetValue(d, out bool closed)) continue;
                int shift = closed ? 0 : 1;   // (parameter j is Invoke's node operand j + shift; operand 0 is the delegate)
                int p = tm.Signature.Length + (tm.Signature.IsStatic ? 0 : 1);
                for (int j = closed ? 1 : 0; j < p; j++)
                {
                    int ai = j + shift;
                    if (ai >= n.A.Length) break;
                    var a = n.A[ai];
                    if (a.Kind == VK.Ref) Write(st, new Var(VarKind.Param, tm, j, default), of(a), enqueue);
                    else if (IsRef(a)) WriteAddr(st, new Var(VarKind.AddrParam, tm, j, default), AddrOf(caller, a, st, addrs), enqueue);
                }
            }
        }
    }
}
