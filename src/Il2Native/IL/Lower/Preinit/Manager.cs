#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Il2Native.IL.Reach;
using Internal.TypeSystem;

namespace Il2Native.IL.Lower.Preinit;

/// <summary>What interpreting a type's static constructor gave: its statics as it left them, or why it cannot be done.</summary>
internal sealed class TypeResult
{
    public bool Ok;
    public string? Why;
    public Dictionary<FieldDesc, object?>? Statics;
    public bool InProgress;
}

/// <summary>Static constructor preinitialization for a whole compilation (NativeAOT's
/// PreinitializationManager over TypePreinit): the type's static constructor is interpreted once (Interp.cs), the
/// result kept for every round of the compilation (it does not depend on the facts of a round), and what the module
/// does with it (data in place of a run-time constructor and its check) is the compiler's (Emit.cs). A type whose
/// interpretation fails, or that a later check refuses (<see cref="Refuse"/>), keeps its lazy constructor as before.</summary>
internal sealed class PreinitManager
{
    public static readonly bool Off = Environment.GetEnvironmentVariable("IL2NATIVE_NO_PREINIT") == "1";
    /// <summary>IL2NATIVE_PREINIT_ONLY=text: only the types whose name contains it (a bisecting aid).</summary>
    static readonly string? s_only = Environment.GetEnvironmentVariable("IL2NATIVE_PREINIT_ONLY") is { Length: > 0 } o ? o : null;
    /// <summary>IL2NATIVE_PREINIT_TRACE=file: each type's outcome, appended (the reason for each one left lazy).</summary>
    static readonly string? s_trace = Environment.GetEnvironmentVariable("IL2NATIVE_PREINIT_TRACE") is { Length: > 0 } t ? t : null;

    /// <summary>IL2NATIVE_NO_RUNTIME_PREINIT=1: the runtime's own classes (Il2Native.Runtime) keep their static constructors lazy, as before; otherwise their
    /// constructors run at compile time like any type's where the interpreter can run them (the allocator's own statics are then data, and its every
    /// access is free of the initializer check).</summary>
    static readonly bool s_noRuntimePreinit = Environment.GetEnvironmentVariable("IL2NATIVE_NO_RUNTIME_PREINIT") == "1";
    public readonly Substitutions Substitutions;
    readonly Dictionary<TypeDesc, TypeResult> _results = new();
    /// <summary>The types whose static constructor ran at compile time so far, with the statics it left.</summary>
    internal IEnumerable<(TypeDesc Type, Dictionary<FieldDesc, object?> Statics)> OkResults()
    {
        var ok = new List<(TypeDesc, Dictionary<FieldDesc, object?>)>();
        lock (_results) foreach (var r in _results) if (r.Value.Ok && r.Value.Statics != null) ok.Add((r.Key, r.Value.Statics));
        return ok;
    }
    internal int ResultCount { get { lock (_results) return _results.Count; } }
    internal (int All, int Ok) ResultCounts => (_results.Count, _results.Values.Count(r => r.Ok));
    readonly Dictionary<string, PStr> _literals = new();
    readonly TypeDesc _stringType;

    public PreinitManager(TypeSystemContext ctx, Substitutions subs)
    {
        Substitutions = subs;
        _stringType = ctx.GetWellKnownType(WellKnownType.String);
    }

    /// <summary>The implementation of a slot on objects of an exact type: IlCompiler's static lookup over the type's own
    /// context. (No delegate and no compiler: the manager lives on the build attempt and must hold nothing of a
    /// round's compiler.)</summary>
    public MethodDesc? Implementation(TypeDesc exact, MethodDesc slot) => IlCompiler.ImplementationOn((Il2Native.IL.Types.IlContext)exact.Context, exact, slot);

    /// <summary>The string an ldstr makes: one object per text.</summary>
    public PStr Literal(string s)
    {
        if (!_literals.TryGetValue(s, out var l)) _literals[s] = l = new PStr(s, true);
        return l;
    }

    readonly Dictionary<TypeDesc, PTypeObj> _typeObjects = new();

    /// <summary>The Type object of a type: one per type.</summary>
    public PTypeObj TypeObject(TypeDesc t)
    {
        if (!_typeObjects.TryGetValue(t, out var o)) _typeObjects[t] = o = new PTypeObj(t);
        return o;
    }

    TypeDesc? _runtimeType;
    public TypeDesc RuntimeTypeType => _runtimeType ??= _stringType.Context.SystemModule.GetType("System"u8, "RuntimeType"u8);

    /// <summary>A string the program made (a concatenation): an object of its own.</summary>
    public PStr NewString(string s) => new(s, false);

    /// <summary>An object of this class can be made at compile time and live in the module's data.</summary>
    public bool CanAllocate(DefType t, out string why)
    {
        why = "";
        if (t.ContainsSignatureVariables() || t.IsCanonicalSubtype(CanonicalFormKind.Any)) { why = "open type " + t; return false; }
        if (t is MetadataType mt && mt.GetNamespace().StartsWith("Il2Native.Runtime", StringComparison.Ordinal)) { why = "runtime type " + t; return false; }
        if (Il2Native.IL.Lower.IlCompiler.FinalizerOf(t) != null) { why = "finalizable " + t; return false; }
        return true;
    }

    /// <summary>The type's result (interpreted on the first ask): Ok with its statics, or not Ok with the reason.</summary>
    public TypeResult Scan(MetadataType t)
    {
        if (_results.TryGetValue(t, out var r))
            return r.InProgress ? new TypeResult { Why = "static constructors in a cycle" } : r;
        r = new TypeResult { InProgress = true };
        _results[t] = r;
        string? why = Policy(t);
        if (why == null)
        {
            var statics = new Dictionary<FieldDesc, object?>();
            try
            {
                foreach (var f in t.GetFields())
                    if (f.IsStatic && !f.IsLiteral && !f.IsThreadStatic && !f.HasRva) statics[f] = Interp.Default(f.FieldType);
                new Interp(this, t, statics).RunCctor();
                r.Ok = true; r.Statics = statics;
            }
            catch (PreinitFail e) { why = e.Message; }
            catch (TypeSystemException e) { why = "type system: " + e.Message; }
            catch (Exception e) when (e is InvalidProgramException or NotSupportedException or InvalidOperationException or KeyNotFoundException or ArgumentException or InvalidCastException or IndexOutOfRangeException or NullReferenceException)
            {
                // (an interpreter bug or IL it did not expect: the constructor stays lazy)
                why = "internal: " + e.GetType().Name + " " + e.Message;
            }
        }
        r.Why = why;
        r.InProgress = false;
        Trace(t, r);
        return r;
    }

    string? Policy(MetadataType t)
    {
        if (Off) return "switched off";
        if (!t.HasStaticConstructor) return "no static constructor";
        if (t.IsGenericDefinition || t.ContainsSignatureVariables() || t.IsCanonicalSubtype(CanonicalFormKind.Any)) return "open type";
        if (s_noRuntimePreinit && t.GetNamespace().StartsWith("Il2Native.Runtime", StringComparison.Ordinal)) return "runtime type";
        if (s_only != null && !t.ToString().Contains(s_only, StringComparison.Ordinal)) return "not in IL2NATIVE_PREINIT_ONLY";
        return null;
    }

    /// <summary>A later check keeps the type lazy (the graph has an object the module cannot hold in data). Sticky: every
    /// round after it leaves the type lazy too.</summary>
    public void Refuse(MetadataType t, string why)
    {
        if (!_results.TryGetValue(t, out var r)) return;
        if (r.Ok) lock (Refusals) Refusals.Add(t);
        r.Ok = false; r.Why = why; r.Statics = null;
        Trace(t, r);
    }

    /// <summary>The types a later check refused after their scan succeeded, in the order refused: the dataflow engine may
    /// have taken them as preinitialized, and resumes with their constructors (Lower/Dependencies.cs).</summary>
    public readonly List<MetadataType> Refusals = [];

    readonly HashSet<TypeDesc> _traced = [];

    void Trace(MetadataType t, TypeResult r)
    {
        if (s_trace == null || !t.HasStaticConstructor) return;
        lock (_traced) File.AppendAllText(s_trace, $"{(r.Ok ? "preinit" : "lazy   ")}\t{t}\t{r.Why}\n");
    }

    // ------------------------------------------------------------------ facts

    /// <summary>Capture the static-value answers at scan publication. A later
    /// layout refusal cannot edit the premises of this compilation round.</summary>
    internal FrozenPreinitValues FreezeStaticValues()
    {
        var examined = new HashSet<MetadataType>();
        var values = new Dictionary<FieldDesc, Val>();
        foreach (var (type, result) in _results)
        {
            if (type is not MetadataType owner || result.InProgress) continue;
            examined.Add(owner);
            if (!result.Ok || result.Statics == null) continue;
            foreach (var (field, content) in result.Statics)
                if (ValOf(content, field.FieldType) is { } value) values.Add(field, value);
        }
        return new(examined, values);
    }

    internal sealed class FrozenPreinitValues(HashSet<MetadataType> examined, Dictionary<FieldDesc, Val> values)
    {
        internal Val? Read(FieldDesc field)
        {
            if (!field.IsStatic || field.IsLiteral || field.IsThreadStatic || field.HasRva ||
                field.OwningType is not MetadataType { HasStaticConstructor: true } owner)
                return null;
            // A late reader cannot turn an unanswered query into a default
            // value. Unknown keeps both continuations possible.
            if (!examined.Contains(owner)) return Val.Bottom;
            return values.TryGetValue(field, out var value) ? value : null;
        }
    }

    /// <summary>The value a static field has after the type's static constructor, as the constant propagation knows
    /// values; null when nothing is known (the type is lazy, the value is a float, a struct, an object of no known type).</summary>
    public Val? StaticValue(FieldDesc f)
    {
        if (Off || !f.IsStatic || f.IsLiteral || f.IsThreadStatic || f.HasRva || f.OwningType is not MetadataType { HasStaticConstructor: true } owner) return null;
        var r = Scan(owner);
        if (!r.Ok || !r.Statics!.TryGetValue(f, out var v)) return null;
        return ValOf(v, f.FieldType);
    }

    /// <summary>The constant propagation's value for a stored value of the type (null: no value known).</summary>
    public Val? ValOf(object? v, TypeDesc t)
    {
        switch (Il2Native.IL.Ir.Kinds.Of(t))
        {
            case Il2Native.IL.Ir.VK.I32: return v is int i ? Val.Of(i) : null;
            case Il2Native.IL.Ir.VK.Ptr: return v is int p ? Val.Of(p) : null;
            case Il2Native.IL.Ir.VK.I64: return v is long l ? Val.Of(l) : null;
            case Il2Native.IL.Ir.VK.Ref:
                return v switch
                {
                    null => Val.Null,
                    PStr { Literal: true } s => Val.Object(s.S, _stringType),
                    PStr => Val.Exact(_stringType),
                    PCls c => Val.Exact(c.Type),
                    PArr a => Val.Exact(a.Type),
                    _ => Val.NonNull,
                };
            default: return null;
        }
    }
}
