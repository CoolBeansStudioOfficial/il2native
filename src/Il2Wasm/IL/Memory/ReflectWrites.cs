#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using Il2Wasm.IL.Lower;
using Internal.TypeSystem;

namespace Il2Wasm.IL.Memory;

// Reflection's writes to fields (docs/design/SHIFT-5.md 2.1, 3.1): which fields FieldInfo.SetValue can reach, and what it
// writes there.
//
// Every FieldInfo il2wasm's CoreLib can make is a record's (Lower/MemberRecords.cs) or writes nothing:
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
    static readonly bool s_noReflectScope = Environment.GetEnvironmentVariable("IL2WASM_NO_REFLECT_SCOPE") == "1";
    static readonly bool s_reflectTrace = Environment.GetEnvironmentVariable("IL2WASM_REFLECT_TRACE") == "1";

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
    /// Every instantiation of a settable field is settable. IL2WASM_NO_REFLECT_SCOPE=1: every field as soon as a setter is
    /// reached.</summary>
    public bool ReflectionSettable(FieldDesc f) => ReflectionSetsFields && (ReflectScope() is not { } s || s.Contains(f.GetTypicalFieldDefinition()));

    /// <summary>Whether the reflection scope is the records' (false: every field, round 0 or IL2WASM_NO_REFLECT_SCOPE).</summary>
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
        _reflectScope = s_noReflectScope || _ts == null ? null : thunks.Select(f => f.GetTypicalFieldDefinition()).ToHashSet();
        if (s_reflectTrace) ReflectTrace();
        return _reflectScope;
    }

    /// <summary>RuntimeFieldInfo.SetValueInternal(FieldInfo, object, object): the value every reflection write stores
    /// (after SetValue's CheckValue conversion) is its parameter 2. Null when it is not reached.</summary>
    internal (MethodDesc Method, int Index)? ReflectionValueParam
    {
        get
        {
            foreach (var m in Methods.Items)
                if (m.GetName() == "SetValueInternal" && m.Signature.IsStatic && m.Signature.Length == 3 && m.OwningType is MetadataType { } t
                    && t.GetName() == "RuntimeFieldInfo" && t.GetNamespace() == "System.Reflection" && t.Module == t.Context.SystemModule)
                    return (m, 2);
            return null;
        }
    }

    /// <summary>The reached setter calls' value sets, for each settable field (the type sets write them into the field's
    /// keys): the type set of SetValueInternal's value parameter as the type sets have it now (null: unknown), written to
    /// each field a record's thunk sets. The type sets call it again when that parameter's set grows
    /// (ReflectionValueParam). Nothing when the scope is every field: the closing of every field hub is the defence
    /// there.</summary>
    internal void ReflectionWrites(Action<FieldDesc, IdSet?> write)
    {
        if (!ReflectionSetsFields || ReflectScope() == null || _reflectThunkFields is not { Count: > 0 } fields) return;
        IdSet? value = null;
        if (_ts is { } st && ReflectionValueParam is { } vp && st.Ids.TryGetValue(new Var(VarKind.Param, vp.Method, vp.Index, default), out int id)) value = st.Sets[id];
        else if (ReflectionValueParam == null) value = IdSet.Empty;   // (no setter that writes: the thunks are reached by GetValue only)
        foreach (var f in fields)
        {
            // (a reference field's key: a value-typed field's references are the struct's own fields, stored by the thunk)
            if (f.FieldType.IsValueType || f.FieldType.IsPointer || f.FieldType.IsFunctionPointer || f.IsLiteral) continue;
            write(f, value);
        }
    }

    /// <summary>IL2WASM_REFLECT_TRACE=1: the setters reached and a chain of callers from the program's own code to each,
    /// and the settable fields by assembly.</summary>
    void ReflectTrace()
    {
        var setters = Methods.Items.Where(m => m.GetName().StartsWith("SetValue", StringComparison.Ordinal) && DerivesFrom(m.OwningType, "System.Reflection", "FieldInfo")).ToList();
        Console.Error.WriteLine($"reflect: {setters.Count} setters reached; scope {(_reflectScope == null ? "every field (" + (s_noReflectScope ? "IL2WASM_NO_REFLECT_SCOPE" : "no type sets: round 0") + ")" : _reflectScope.Count + " fields")}; {_reflectThunkFields!.Count} field thunks covered");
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
