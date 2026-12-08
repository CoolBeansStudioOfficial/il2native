#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using Il2Native.IL.Lower;
using Internal.TypeSystem;

namespace Il2Native.IL.Memory;

// Reflection's writes to fields: which fields FieldInfo.SetValue can reach, and what it
// writes there.
//
// Every FieldInfo il2native's CoreLib can make is a record's (Lower/MemberRecords.cs) or writes nothing:
// - RuntimeType.GetFields_internal (GetField, GetFields, GetMember, GetMembers, FindMembers, the binder) and
//   FieldInfo.GetFieldFromHandle (ldtoken of a field: DelegateMethods.cs TokenQueries) both make a RuntimeFieldInfo over a
//   record entry; Meta.FieldFromEntry and RuntimeFieldInfo.Clone keep the entry they are given;
// - RuntimeFieldBuilder (Reflection.Emit) throws NotSupported from SetValue, and a FieldInfo the program derives itself
//   writes through its own code, which the solve sees.
// And every write through one runs the record's field thunk (ReflectionThunk.Field_), the only code that stores into a
// field for reflection: RuntimeFieldInfo.SetValue calls SetValueInternal, which invokes the entry's thunk with the value
// (word 3; 0 throws: no access kept); UnsafeSetValue (RuntimeFieldHandle.SetValueInternal), SetValueDirect,
// TypedReference.MakeTypedReference (GetFieldDataReferenceInternal, GetFieldOffset) and SetTypedReference throw.
//
// A record's thunk is made by lowering (MakeField, when the setter path is reached) from the queries the type flow
// resolved, so it is imported late in the round that makes it and is a seed of every round after: from round 1 on, the
// solve covers the thunk of every field a record of the round before lists. The round being solved lists no other: a
// thunk it would import late handles references, which makes another round (Solver.Late: NeedsAnotherRound once the type
// sets were solved; the encoded round can never be one, CheckEncodable), and the records assert it in the checked build
// (MemberRecords.cs). Round 0, and a solve without the type sets, cannot know their own late imports, so there every
// field is settable as soon as a setter is reached (the rule before this piece).
public sealed partial class ProgramSolution
{
    static readonly bool s_noReflectScope = Environment.GetEnvironmentVariable("IL2NATIVE_NO_REFLECT_SCOPE") == "1";
    /// <summary>IL2NATIVE_REFLECT_SCOPE_BREAK=1 (SPEC 7 twin, the rule broken): the scope is empty, so no field is taken as
    /// settable by reflection (f997 fails).</summary>
    static readonly bool s_reflectScopeBreak = Environment.GetEnvironmentVariable("IL2NATIVE_REFLECT_SCOPE_BREAK") == "1";
    static readonly bool s_reflectTrace = Environment.GetEnvironmentVariable("IL2NATIVE_REFLECT_TRACE") == "1";

    bool? _reflectionSetsFields;
    bool _reflectScopeDone;
    /// <summary>The typical definitions of the settable fields; null: every field.</summary>
    HashSet<FieldDesc>? _reflectScope;
    List<FieldDesc>? _reflectThunkFields;

    /// <summary>Some field setter is reached (FieldInfo.SetValue and its overrides: SetValue* on a FieldInfo subclass, which
    /// takes in RuntimeFieldInfo.SetValueInternal, the thunks' one caller with a value).</summary>
    public bool ReflectionSetsFields => _reflectionSetsFields ??= Methods.Items.Any(m => m.GetName().StartsWith("SetValue", StringComparison.Ordinal) && DerivesFrom(m.OwningType, "System.Reflection", "FieldInfo"));

    /// <summary>Reflection can set this field: a setter is reached and the field can have a FieldInfo whose record keeps a
    /// field thunk (the records' rule, from the type flow's resolved queries, read from the thunks the solve covers).
    /// Every instantiation of a settable field is settable. IL2NATIVE_NO_REFLECT_SCOPE=1: every field as soon as a setter is
    /// reached.</summary>
    public bool ReflectionSettable(FieldDesc f) => ReflectionSetsFields && (ReflectScope() is not { } s || s.Contains(f.GetTypicalFieldDefinition()));

    /// <summary>Whether the reflection scope is the records' (false: every field, round 0 or IL2NATIVE_NO_REFLECT_SCOPE).</summary>
    internal bool ReflectionScoped => ReflectionSetsFields && ReflectScope() != null;

    /// <summary>The settable fields, decided once per solve: the records' fields when the solve covers the round before's
    /// late imports (the type sets are being solved), else null (every field).</summary>
    HashSet<FieldDesc>? ReflectScope()
    {
        if (_reflectScopeDone) return _reflectScope;
        _reflectScopeDone = true;
        var thunks = new List<FieldDesc>();
        foreach (var m in Methods.Items)
            if (m is ReflectionThunk { What: ReflectionThunk.Kind.Field, Field: { } f }) thunks.Add(f);
        _reflectThunkFields = thunks;
        _reflectScope = s_noReflectScope || _ts == null ? null : s_reflectScopeBreak ? new HashSet<FieldDesc>() : thunks.Select(f => f.GetTypicalFieldDefinition()).ToHashSet();
        if (s_reflectTrace) ReflectTrace();
        return _reflectScope;
    }

    bool _valueParamDone;
    (MethodDesc Method, int Index)? _valueParam;

    /// <summary>RuntimeFieldInfo.SetValueInternal(FieldInfo, object, object): the value every reflection write stores
    /// (after SetValue's CheckValue conversion) is its parameter 2, which it passes to the record's thunk as
    /// `new object[] { value }`. Null when it is not reached.</summary>
    (MethodDesc Method, int Index)? ReflectionValueParam
    {
        get
        {
            if (_valueParamDone) return _valueParam;
            _valueParamDone = true;
            foreach (var m in Methods.Items)
                if (m.GetName() == "SetValueInternal" && m.Signature.IsStatic && m.Signature.Length == 3 && m.OwningType is MetadataType { } t
                    && t.GetName() == "RuntimeFieldInfo" && t.GetNamespace() == "System.Reflection" && t.Module == t.Context.SystemModule)
                    return _valueParam = (m, 2);
            return null;
        }
    }

    /// <summary>The value a record's field-writing thunk stores: its args[0], which is always RuntimeFieldInfo.SetValueInternal's
    /// value parameter (the thunks' one caller with arguments, through TypeInfo.Invoke's table call; GetValueInternal passes
    /// none, and the thunk then reads). The type sets give the thunk's read of args[0] that parameter's set, a fixed-point
    /// edge, instead of the unknown set of an externally called method's argument. Null for any other method, or when no
    /// setter is reached (the thunk then never stores).</summary>
    /// The guard: a thunk the IR names (a call, an ldftn, a delegate) has other callers, whose arguments are not known: null
    /// for it (its argument stays unknown).
    public (MethodDesc Method, int Param)? FieldThunkValue(MethodDesc thunk) =>
        thunk is ReflectionThunk { What: ReflectionThunk.Kind.Field } && ReflectionValueParam is { } p && !ThunksNamedInIr().Contains(thunk) ? p : null;

    HashSet<MethodDesc>? _thunksNamed;

    /// <summary>The reflection thunks some covered body names (calls, call targets, function pointers, delegate targets):
    /// none in a program the compiler made them for, since only the records hold them.</summary>
    HashSet<MethodDesc> ThunksNamedInIr() => _thunksNamed ??= ThunksNamedBy(Methods.Items.Select(m => Summary(m)));

    /// <summary>The reflection thunks these summaries name (the guard of FieldThunkValue, and MemberRecords.cs's assert).</summary>
    internal static HashSet<MethodDesc> ThunksNamedBy(IEnumerable<MethodSummary?> summaries)
    {
        var r = new HashSet<MethodDesc>();
        foreach (var su in summaries)
        {
            if (su == null) continue;
            foreach (var c in su.Calls) if (c is ReflectionThunk) r.Add(c);
            foreach (var c in su.CallTargets) if (c is ReflectionThunk) r.Add(c);
            foreach (var c in su.FunctionPointers) if (c is ReflectionThunk) r.Add(c);
            foreach (var d in su.Delegates) if (d.Target is ReflectionThunk) r.Add(d.Target);
        }
        return r;
    }

    /// <summary>IL2NATIVE_REFLECT_TRACE=1: the setters reached and a chain of callers from the program's own code to each,
    /// and the settable fields by assembly.</summary>
    void ReflectTrace()
    {
        var setters = Methods.Items.Where(m => m.GetName().StartsWith("SetValue", StringComparison.Ordinal) && DerivesFrom(m.OwningType, "System.Reflection", "FieldInfo")).ToList();
        Console.Error.WriteLine($"reflect: {setters.Count} setters reached; scope {(_reflectScope == null ? "every field (" + (s_noReflectScope ? "IL2NATIVE_NO_REFLECT_SCOPE" : "no type sets: round 0") + ")" : _reflectScope.Count + " fields")}; {_reflectThunkFields!.Count} field thunks covered");
        if (setters.Count == 0) return;
        // (callers: direct calls, and slot calls by the slot and the methods of the same name and signature they override)
        var callers = new Dictionary<MethodDesc, List<MethodDesc>>();
        foreach (var m in Methods.Items)
            if (Summary(m) is { } su)
            {
                foreach (var c in su.Calls) Add(c, m);
                foreach (var (slot, _, _) in su.SlotCalls) Add(slot, m);
            }
        void Add(MethodDesc callee, MethodDesc caller)
        {
            var k = callee.GetTypicalMethodDefinition();
            if (!callers.TryGetValue(k, out var l)) callers[k] = l = [];
            if (!l.Contains(caller)) l.Add(caller);
        }
        IEnumerable<MethodDesc> CallersOf(MethodDesc m)
        {
            var d = m.GetTypicalMethodDefinition();
            if (callers.TryGetValue(d, out var l)) foreach (var c in l) yield return c;
            if (!m.IsVirtual) yield break;
            for (var b = d.OwningType.BaseType; b != null; b = b.BaseType)
                foreach (var bm in b.GetMethods())
                    if (bm.IsVirtual && bm.GetName() == d.GetName() && bm.Signature.Length == d.Signature.Length && callers.TryGetValue(bm.GetTypicalMethodDefinition(), out var bl))
                        foreach (var c in bl) yield return c;
        }
        static bool Framework(MethodDesc m) => m.OwningType is MetadataType { Module: Internal.TypeSystem.Ecma.EcmaModule em } && (em == em.Context.SystemModule || (em.Assembly.GetName().Name ?? "") is var n && (n.StartsWith("System", StringComparison.Ordinal) || n.StartsWith("Microsoft", StringComparison.Ordinal) || n == "netstandard" || n == "mscorlib"));
        foreach (var s in setters)
        {
            Console.Error.WriteLine("reflect: setter " + s);
            // (breadth first back to the program's own code: each chain printed callee first)
            var parent = new Dictionary<MethodDesc, MethodDesc?> { [s] = null };
            var q = new Queue<MethodDesc>();
            q.Enqueue(s);
            int shown = 0;
            while (q.Count > 0 && shown < 6)
            {
                var m = q.Dequeue();
                foreach (var c in CallersOf(m))
                {
                    if (parent.ContainsKey(c)) continue;
                    parent[c] = m;
                    if (!Framework(c) || c is ReflectionThunk)
                    {
                        var chain = new List<string>();
                        for (MethodDesc? x = c; x != null; x = parent[x]) chain.Add(x.ToString()!);
                        Console.Error.WriteLine("reflect:   from " + string.Join(" -> ", chain));
                        shown++;
                        continue;
                    }
                    q.Enqueue(c);
                }
            }
            if (shown == 0) Console.Error.WriteLine($"reflect:   no caller outside the framework ({parent.Count - 1} framework callers, e.g. {string.Join(", ", parent.Keys.Skip(1).Take(4))})");
        }
        if (_reflectThunkFields.Count > 0)
            foreach (var g in _reflectThunkFields.GroupBy(f => f.OwningType is MetadataType { Module: Internal.TypeSystem.Ecma.EcmaModule em } ? em.Assembly.GetName().Name ?? "?" : "?").OrderByDescending(g => g.Count()))
                Console.Error.WriteLine($"reflect:   settable in {g.Key}: {g.Count()} fields, e.g. {string.Join(", ", g.Take(3))}");
    }
}
