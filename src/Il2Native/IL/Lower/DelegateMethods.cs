#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using Il2Native.IL.Reach;
using Internal.TypeSystem;

using Il2Native.IL.Ir;

namespace Il2Native.IL.Lower;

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
    LowFunction? _delegateMethodFn;
    readonly Dictionary<LowFunction, MethodDesc> _delegateFnMethods = new();
    /// <summary>The entry (its address, fixed when the module is laid out) of each listed method, preferring the record of the
    /// method's own type.</summary>
    readonly Dictionary<MethodDesc, Func<int>> _entryOf = new();
    /// <summary>The generic method instances the records list (they are not found by the scan of a type's methods), by owner.</summary>
    readonly Dictionary<TypeDesc, List<MethodDesc>> _extraMethods = new();

    readonly HashSet<LowFunction> _delegateVirtual = new();

    readonly Dictionary<FieldDesc, Func<int>> _fieldEntryOf = new();
    readonly Dictionary<MethodDesc, Func<int>> _ctorEntryOf = new();
    readonly List<object> _tokenMembers = new();
    readonly HashSet<object> _tokenSeen = new();

    /// <summary>A method, constructor or field the code takes the handle of (ldtoken: MethodBase.GetMethodFromHandle,
    /// FieldInfo.GetFieldFromHandle, what the C# compiler emits for expression trees over members): its record entry is the handle.</summary>
    internal void NoteToken(object member) { if (InJob) { Later(() => NoteToken(member)); return; } if (_tokenSeen.Add(member)) _tokenMembers.Add(member); } // (in a job: at the join)

    /// <summary>The handle of a member: the address of its record entry (a constructor's with 1 added, as RuntimeConstructorInfo's
    /// handle is); 0 when the member has no entry.</summary>
    internal int TokenAddress(object member) => member switch
    {
        FieldDesc f => _fieldEntryOf.TryGetValue(f, out var a) ? a() : 0,
        MethodDesc c when c.IsConstructor || c.IsStaticConstructor => _ctorEntryOf.TryGetValue(c, out var ca) ? ca() + 1 : 0,
        MethodDesc m => _entryOf.TryGetValue(m, out var ma) ? ma() : 0,
        _ => 0,
    };

    static readonly bool s_noAccessorProperties = Environment.GetEnvironmentVariable("IL2NATIVE_NO_ACCESSOR_PROPERTIES") == "1";

    void TokenQueries(List<MemberQuery> queries)
    {
        foreach (var o in _tokenMembers) if (TokenQueriesOf(o, queries.Add, AddExtra) is { } owner) Reflectable(owner);
    }

    /// <summary>The queries one member the code takes the handle of makes (TokenQueries; the engine declares the same per marked body, Lower/GeneratorNeeds.cs TokenNeeds):
    /// the member by name in its own type, with its own scope, and an accessor's property; a generic method instance is a record's extra.
    /// The owner, which is made reflectable; null for an open or shared owner (no queries).</summary>
    internal static TypeDesc? TokenQueriesOf(object o, Action<MemberQuery> query, Action<MethodDesc> extra)
    {
        var owner = o is FieldDesc fd ? fd.OwningType : ((MethodDesc)o).OwningType;
        if (owner.ContainsSignatureVariables(treatGenericParameterLikeSignatureVariable: true) || owner.IsCanonicalSubtype(CanonicalFormKind.Any)) return null;
        switch (o)
        {
            case FieldDesc f:
            {
                bool st = f.IsStatic;
                bool pub = f.GetTypicalFieldDefinition() is Internal.TypeSystem.Ecma.EcmaField ef && (ef.Attributes & System.Reflection.FieldAttributes.FieldAccessMask) == System.Reflection.FieldAttributes.Public;
                query(new MemberQuery(owner, QKind.Field, f.GetName(), (st ? QStatic : QInstance) | (pub ? QPublic : QNonPublic)));
                break;
            }
            case MethodDesc { IsConstructor: true } c:
                query(new MemberQuery(owner, QKind.Ctor, ".ctor", QInstance | (IsPublic(c) ? QPublic : QNonPublic), c.Signature.Length));
                break;
            case MethodDesc m:
                query(new MemberQuery(owner, QKind.Method, m.GetName(), (m.Signature.IsStatic ? QStatic : QInstance) | (IsPublic(m) ? QPublic : QNonPublic)));
                // (the accessor of a property: Expression.Property(expression, method) finds the property from it, as the expression trees the C# compiler
                // writes for `s => s.Length` do, so the property is kept with the accessor)
                if (m.GetName() is { Length: > 4 } an && (an.StartsWith("get_", StringComparison.Ordinal) || an.StartsWith("set_", StringComparison.Ordinal)) && m.GetTypicalMethodDefinition() is Internal.TypeSystem.Ecma.EcmaMethod { IsSpecialName: true }
                    && !s_noAccessorProperties)
                    query(new MemberQuery(owner, QKind.Property, an.Substring(4), (m.Signature.IsStatic ? QStatic : QInstance) | (IsPublic(m) ? QPublic : QNonPublic)));
                if (m.HasInstantiation && !m.IsGenericMethodDefinition) extra(m);
                break;
        }
        return owner;
    }

    readonly System.Collections.Concurrent.ConcurrentDictionary<MethodDesc, List<object>> _scanTokens = new();

    /// <summary>TokenMembersOfIl of a method's own body (its IL, instantiated), once per method; none for a method with no IL of its own.</summary>
    List<object> TokenMembersOf(MethodDesc m)
    {
        if (_scanTokens.TryGetValue(m, out var l)) return l;
        l = [];
        if (m is not ReflectionThunk && m.GetTypicalMethodDefinition() is Internal.TypeSystem.Ecma.EcmaMethod typical && Internal.IL.EcmaMethodIL.Create(typical) is Internal.IL.MethodIL il)
        {
            if (m != typical) il = new Internal.IL.InstantiatedMethodIL(m, il);
            try { TokenMembersOfIl(il, l.Add); } catch (TypeSystemException) { }
        }
        return _scanTokens.GetOrAdd(m, l);
    }

    /// <summary>The members a method's code takes the handle of, as its import makes them LdToken nodes (Ir/Importer.cs ldtoken): every ldtoken
    /// of a field or method but a field's data for RuntimeHelpers.InitializeArray or CreateSpan. Read from the IL, the scan's view of what lowering
    /// notes (NoteToken) from the lowered LdToken nodes.</summary>
    internal static void TokenMembersOfIl(Internal.IL.MethodIL il, Action<object> member)
    {
        var rd = new Internal.IL.ILReader(il.GetILBytes());
        while (rd.HasNext)
        {
            var op = rd.ReadILOpcode();
            if (op != Internal.IL.ILOpcode.ldtoken) { rd.Skip(op); continue; }
            var tok = il.GetObject(rd.ReadILToken(), Internal.TypeSystem.NotFoundBehavior.ReturnNull);
            if (tok is not (FieldDesc or MethodDesc)) continue;
            if (tok is FieldDesc && rd.HasNext && rd.PeekILOpcode() == Internal.IL.ILOpcode.call)
            {
                int back = rd.Offset;
                rd.ReadILOpcode();
                bool data = il.GetObject(rd.ReadILToken(), Internal.TypeSystem.NotFoundBehavior.ReturnNull) is MethodDesc init && init.GetName() is "InitializeArray" or "CreateSpan";
                rd.Seek(back);
                if (data) continue;
            }
            member(tok);
        }
    }

    internal LowFunction DelegateMethodFn => _delegateMethodFn ?? StandFn("rt.delegate_method", "rt.delegate_method", new LowSig([VK.I32], [VK.I32]), () => _delegateMethodFn ??= Module.AddFunction("rt.delegate_method", new LowSig([VK.I32], [VK.I32]))); // (in a job: at the join)

    /// <summary>The queries the delegates' methods make: the method by name in its own type, with its own scope.</summary>
    void DelegateMethodQueries(List<MemberQuery> queries)
    {
        if (!_delegateMethodUsed) return;
        foreach (var m in _delegateFnMethods.Values) DelegateMethodQueriesOf(m, _constructedOrder.ToList(), queries.Add, AddExtra);
    }

    /// <summary>The queries one delegate's method makes, and the generic method instance it lists (<paramref name="extra"/>): lowering's
    /// (DelegateMethodQueries, over the delegates it made) and the engine's (the DelegateMethod node of each delegate a marked body makes, Lower/GeneratorNeeds.cs).</summary>
    internal static void DelegateMethodQueriesOf(MethodDesc m, IEnumerable<TypeDesc> constructed, Action<MemberQuery> query, Action<MethodDesc> extra)
    {
        if (m.OwningType.ContainsSignatureVariables(treatGenericParameterLikeSignatureVariable: true) || m.OwningType.IsCanonicalSubtype(CanonicalFormKind.Any)) return;
        query(new MemberQuery(m.OwningType, QKind.Method, m.GetName(), (m.Signature.IsStatic ? QStatic : QInstance) | (IsPublic(m) ? QPublic : QNonPublic)));
        if (m.HasInstantiation && !m.IsGenericMethodDefinition) extra(m);
        // (a delegate over a virtual method is of what its target's type overrides it with: those are listed too)
        if (m.IsVirtual && !m.IsFinal && !m.Signature.IsStatic && !m.HasInstantiation)
            foreach (var t in constructed)
            {
                if (t.IsInterface || t.IsValueType || t is not DefType || t.ContainsSignatureVariables(treatGenericParameterLikeSignatureVariable: true) || !t.CanCastTo(m.OwningType)) continue;
                var impl = m.OwningType.IsInterface ? null : t.FindVirtualFunctionTargetMethodOnObjectType(m);
                if (impl != null && impl != m) query(new MemberQuery(impl.OwningType, QKind.Method, impl.GetName(), QInstance | (IsPublic(impl) ? QPublic : QNonPublic)));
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
        var e = new LowBuilder(_delegateMethodFn);
        foreach (var (fn, m) in _delegateFnMethods)
        {
            if (!_entryOf.TryGetValue(m, out var at)) continue;
            e.Get(0); e.I32Fn(Module, fn); e.Op(LOp.I32Eq);
            bool virt = _delegateVirtual.Contains(fn);
            e.If(); e.I32Addr(new LateAddr(virt ? () => at() | 1 : at)); e.Return(); e.End();
        }
        e.I32(0);
    }
}
