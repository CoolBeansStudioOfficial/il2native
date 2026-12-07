#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using Internal.TypeSystem;
using Il2Wasm.IL.Reach.Dataflow;

namespace Il2Wasm.IL.Reach;

/// <summary>What one round of reaching the whole program found, for the next round (NetWasm's reducing reachability
/// closure, on il2wasm's IR). The first round assumes nothing; each later round uses what the round before saw, and
/// reaches a subset of it, because every fact only removes code: so each round's facts hold for the next, and the
/// rounds stop when a round proves nothing new (IL2WASM_IL_ROUNDS=n caps them; 1: one round, no facts).
/// <list type="bullet">
/// <item>the static fields some reached code writes (stsfld, or their address taken): every other one reads as its
/// default (IL2WASM_NO_UNWRITTEN_STATICS=1: none);</item>
/// <item>each method's arguments, met over all the calls the constant propagation saw, for methods reached by no other
/// way (a dispatch, ldftn, the entry, the runtime's generated code): a constant at every call is a constant in the body
/// (IL2WASM_NO_CONSTANT_ARGS=1: none);</item>
/// <item>each dispatch slot's implementations over the types the round constructed: a virtual call whose every
/// implementation has the same constant value has that value (IL2WASM_NO_DEVIRT_VALUES=1: none).</item>
/// </list></summary>
public sealed class RoundFacts
{
    public static readonly int Rounds = int.TryParse(Environment.GetEnvironmentVariable("IL2WASM_IL_ROUNDS"), out var r) && r > 0 ? r : 8;
    public static readonly bool NoUnwrittenStatics = Environment.GetEnvironmentVariable("IL2WASM_NO_UNWRITTEN_STATICS") == "1";
    public static readonly bool NoConstantArgs = Environment.GetEnvironmentVariable("IL2WASM_NO_CONSTANT_ARGS") == "1";
    public static readonly bool NoDevirtValues = Environment.GetEnvironmentVariable("IL2WASM_NO_DEVIRT_VALUES") == "1";

    public readonly HashSet<FieldDesc> WrittenStatics;
    public readonly Dictionary<MethodDesc, Val[]> Args;
    public readonly HashSet<MethodDesc> Indirect;
    public readonly Dictionary<MethodDesc, MethodDesc[]> Implementations;
    /// <summary>Each method's value at every return the constant propagation saw run.</summary>
    public readonly Dictionary<MethodDesc, Val> Returns;
    readonly string _fingerprint;

    public RoundFacts(HashSet<FieldDesc> written, Dictionary<MethodDesc, Val[]> args, HashSet<MethodDesc> indirect, Dictionary<MethodDesc, MethodDesc[]> impls, Dictionary<MethodDesc, Val> returns)
    {
        WrittenStatics = written; Args = args; Indirect = indirect; Implementations = impls; Returns = returns;
        // (a round's facts, as text in a fixed order: two rounds that proved the same have the same)
        var parts = new List<string>();
        parts.AddRange(written.Select(f => "w " + f));
        parts.AddRange(args.Where(a => !indirect.Contains(a.Key)).Select(a => "a " + a.Key + " " + string.Join(",", a.Value)));
        parts.AddRange(impls.Select(i => "i " + i.Key + " " + string.Join(",", i.Value.Select(x => x.ToString()).OrderBy(x => x, StringComparer.Ordinal))));
        parts.AddRange(returns.Where(r => r.Value.State != Val.S.Bottom).Select(r => "r " + r.Key + " " + r.Value));
        parts.Sort(StringComparer.Ordinal);
        _fingerprint = string.Join("\n", parts);
        if (Environment.GetEnvironmentVariable("IL2WASM_IL_ROUNDS_DUMP") is { Length: > 0 } dump) System.IO.File.WriteAllText(dump + "." + s_dumps++, _fingerprint);
    }

    static int s_dumps;

    /// <summary>The live view of the worklist (Lower/Worklist.cs): the facts read as they stand while the program is still being
    /// reached, each starting from the optimistic end and only descending as more of the program is reached: an argument no
    /// call has been seen to give is Top (not yet called), a return not yet seen is Top, a field of a class no object has been
    /// made of is Top, a slot with no implementation yet is the empty set, an instance method's this with no constructed
    /// subtype is Top. Only the worklist's own facts are optimistic: a finished round's are read as before.</summary>
    public bool Optimistic;

    /// <summary>The dataflow engine's view (docs/design/SHIFT-6.md 3.2, IL2WASM_DATAFLOW=1): every fact is a cell of the engine,
    /// read through the view of the node being processed on this thread (<see cref="Current"/>), which records the read. The
    /// answers are the live view's (Optimistic: Top is the optimistic end). Nothing is written on read: no memo, no shared
    /// log (the import cache's log is per thread), so imports can run on several threads at once.</summary>
    public bool EngineMode;
    /// <summary>The view of the node the engine is processing on this thread (EngineMode).</summary>
    [ThreadStatic] internal static IFactView? Current;
    [ThreadStatic] static List<(char Kind, object Key, int Index, string Answer)>? t_log;

    static IFactView View => Current ?? throw new InvalidOperationException("dataflow: a fact read outside the engine's processing");
    /// <summary>The types Unsafe.As reinterprets (a set cell of the engine).</summary>
    internal static readonly Cell AliasedCell = new('x', "aliased");

    /// <summary>The log the import cache records reads into: the round's, or in EngineMode this thread's.</summary>
    List<(char Kind, object Key, int Index, string Answer)>? CurLog => EngineMode ? t_log : Log;

    /// <summary>Starts (a list) or stops (null) recording the reads of an import for the import cache.</summary>
    internal void SetLog(List<(char, object, int, string)>? log) { if (EngineMode) t_log = log; else Log = log; }

    /// <summary>A read recorded for the import cache (one ProgramFacts makes itself: a preinitialized static's value).</summary>
    internal void LogRead(char kind, object key, int index, string answer) => CurLog?.Add((kind, key, index, answer));
    /// <summary>The live view's implementations per slot (their lists, appended as types are constructed).</summary>
    public Dictionary<MethodDesc, List<MethodDesc>>? LiveImpls;
    readonly Dictionary<MethodDesc, MethodDesc[]> _liveImplArrays = new();

    /// <summary>A type constructed in the live view: it and its bases are constructed classes.</summary>
    public void AddConstructed(TypeDesc t)
    {
        if (!Constructed.Add(t)) return;
        for (TypeDesc? b = t; b != null; b = b.BaseType) ConstructedClasses.Add(b);
        if (t is MetadataType { IsValueType: false } && !t.IsArray)
            for (TypeDesc? b = t; b != null; b = b.BaseType)
            {
                _thisCount[b] = _thisCount.GetValueOrDefault(b) + 1;
                if (!_thisOne.ContainsKey(b)) _thisOne[b] = t;
            }
    }

    readonly Dictionary<TypeDesc, int> _thisCount = new();
    readonly Dictionary<TypeDesc, TypeDesc> _thisOne = new();

    /// <summary>The live view's this: -1 when the rule does not apply to the method, else how many constructed classes derive
    /// from its owner (0, 1, or 2 for more), and with one, that type.</summary>
    int ThisInfo(MethodDesc m, out TypeDesc? one)
    {
        one = null;
        if (NoExactThis || m.Signature.IsStatic || m.OwningType is not MetadataType owner || owner.IsValueType || owner.IsInterface || owner.IsCanonicalSubtype(CanonicalFormKind.Any)) return -1;
        if (owner.GetNamespace() == "System" && owner.GetName() is "Object" or "ValueType" or "Enum" or "Delegate" or "MulticastDelegate" or "Array" or "String") return -1;
        if (Aliased.Contains(owner)) return 2;
        int n = _thisCount.GetValueOrDefault(owner);
        if (n == 1 && _thisOne[owner] is MetadataType { IsDelegate: false } o && !o.IsString && !Aliased.Contains(o)) { one = o; return 1; }
        return n == 0 ? 0 : 2;
    }

    public bool SameAs(RoundFacts o) => _fingerprint == o._fingerprint;

    public override string ToString() => $"{Fields.Count(f => f.Value.State != Val.S.Bottom)} fields with a value, {WrittenStatics.Count} statics written, {Args.Count(a => !Indirect.Contains(a.Key) && a.Value.Any(v => v.IsConst))} methods with a constant argument, {Args.Count(a => !Indirect.Contains(a.Key) && a.Value.Any(v => v.State == Val.S.Range))} with a range, {Returns.Count(r => r.Value.State == Val.S.Range)} returns in a range, {Implementations.Count} slots";

    /// <summary>The reads an import makes of these facts, while ProgramFacts.Import records them (ImportCache): each
    /// read's kind, key, index and answer.</summary>
    internal List<(char Kind, object Key, int Index, string Answer)>? Log;

    /// <summary>A read again, as ImportCache replays it on a later round's facts.</summary>
    internal string Answer(char kind, object key, int index) => kind switch
    {
        'a' => ArgCore((MethodDesc)key, index).ToString(),
        'r' => ReturnCore((MethodDesc)key).ToString(),
        'f' => FieldCore((FieldDesc)key).ToString(),
        'w' => WrittenCore((FieldDesc)key) ? "1" : "0",
        'p' => PreinitValue?.Invoke((FieldDesc)key)?.ToString() ?? "-",
        'x' => ReachedCore((MethodDesc)key) ? "1" : "0",
        'c' => string.Join(";", ConstructedCore((TypeDesc)key).Select(t => t.ToString())),
        'i' => EngineMode ? EngineImplsText((MethodDesc)key) : ImplsTextOf((MethodDesc)key),
        'j' => EngineMode ? (View.Implements((((MethodDesc, MethodDesc))key).Item1, (((MethodDesc, MethodDesc))key).Item2) ? "1" : "0") : throw new InvalidOperationException("read j"),
        'h' => HasReturnCore((MethodDesc)key) ? "1" : "0",
        'o' => Optimistic ? "1" : "0",
        _ => throw new InvalidOperationException("read " + kind),
    };

    /// <summary>The engine's implementations of a slot, as an array and as the import cache's text, made once per size of the
    /// slot's set: the engine's sets only grow, in order (Engine.SetOf, an append-only list; its own reads record the count),
    /// so a set of the same list and count is the same set, and a larger one extends the text of a smaller one. Before
    /// (IL2WASM_NO_IMPLS_MEMO=1) every read made a new array, and every recorded read the whole text: a third of the
    /// self-compile's reach went to joining the names of a large slot's implementations.</summary>
    sealed class EngineImplsMemo { public IReadOnlyCollection<object>? List; public int N; public MethodDesc[] Arr = []; public string? Text; public int TextN; }
    readonly Dictionary<MethodDesc, EngineImplsMemo> _engineImpls = new();
    static readonly bool s_noImplsMemo = Environment.GetEnvironmentVariable("IL2WASM_NO_IMPLS_MEMO") == "1";

    EngineImplsMemo EngineImpls(MethodDesc slot, IReadOnlyCollection<object> set)
    {
        lock (_engineImpls)
        {
            if (!_engineImpls.TryGetValue(slot, out var c)) _engineImpls[slot] = c = new EngineImplsMemo();
            if (ReferenceEquals(c.List, set) && c.N == set.Count) return c;
            var arr = new MethodDesc[set.Count];
            int k = 0;
            foreach (var x in set) { if (k == arr.Length) break; arr[k++] = (MethodDesc)x; }
            if (!ReferenceEquals(c.List, set)) { c.Text = null; c.TextN = 0; }
            c.List = set; c.N = arr.Length; c.Arr = arr;
            return c;
        }
    }

    /// <summary>ImplsText of the engine's implementations of a slot (the memo's text, extended by the names added since).</summary>
    string EngineImplsText(MethodDesc slot)
    {
        if (s_noImplsMemo) return ImplsText(ImplsCore(slot));
        var c = EngineImpls(slot, View.Set(new Cell('i', slot)));
        lock (_engineImpls)
        {
            if (c.Text != null && c.TextN == c.N) return c.Text;
            var sb = new System.Text.StringBuilder(c.Text ?? "");
            for (int i = c.Text == null ? 0 : c.TextN; i < c.N; i++) { if (i > 0) sb.Append(';'); sb.Append(c.Arr[i].ToString()); }
            c.Text = sb.ToString(); c.TextN = c.N;
            return c.Text;
        }
    }

    static string ImplsText(MethodDesc[]? impls) => impls == null ? "-" : string.Join(";", impls.Select(x => x.ToString()));

    /// <summary>A slot's implementations as text, made once per round (the import cache records and replays it for
    /// every import that reads the slot; one copy each).</summary>
    string ImplsTextOf(MethodDesc slot)
    {
        if (!_implsText.TryGetValue(slot, out var t)) _implsText[slot] = t = ImplsText(ImplsCore(slot));
        return t;
    }

    readonly Dictionary<MethodDesc, string> _implsText = new();

    /// <summary>The types the round before constructed (made objects of: new, boxes, arrays, the runtime's own).</summary>
    public HashSet<TypeDesc> Constructed = [];
    /// <summary>Per slot, an implementation whose value under this view is Bottom for any arguments (ProgramFacts.Call).</summary>
    internal readonly System.Collections.Concurrent.ConcurrentDictionary<MethodDesc, MethodDesc> BottomImpls = new();
    public static readonly bool NoExactThis = Environment.GetEnvironmentVariable("IL2WASM_NO_EXACT_THIS") == "1";
    readonly Dictionary<TypeDesc, TypeDesc?> _thisTypes = new();

    /// <summary>The one constructed type an instance method of a class can run on (a subtype of its type: every
    /// object is of a constructed type), or null: none or several, a value type's method (its this is an address), an
    /// interface's, a type Unsafe.As reinterprets, or a generic type's canonical form.</summary>
    public TypeDesc? ThisType(MethodDesc m)
    {
        if (NoExactThis || m.OwningType is not MetadataType owner || owner.IsValueType || owner.IsInterface || owner.IsCanonicalSubtype(CanonicalFormKind.Any)) return null;
        // (the bases of value types, strings, arrays and delegates: their objects are boxes and the runtime's own
        // allocations, which the constructed classes do not list)
        if (owner.GetNamespace() == "System" && owner.GetName() is "Object" or "ValueType" or "Enum" or "Delegate" or "MulticastDelegate" or "Array" or "String") return null;
        if (!Optimistic && _thisTypes.TryGetValue(owner, out var t)) return t;
        TypeDesc? one = null;
        int n = 0;
        if (!Aliased.Contains(owner))
            foreach (var c in Constructed)
                if (c is MetadataType { IsValueType: false } mc && !c.IsArray && Derives(mc, owner)) { one = c; if (++n > 1) break; }
        // (an array, a string or a delegate is made without new: only a class some new made is known)
        var t2 = n == 1 && one is MetadataType { IsDelegate: false } && !one.IsString && !Aliased.Contains(one) ? one : null;
        if (!Optimistic) _thisTypes[owner] = t2;
        return t2;
    }

    static bool Derives(TypeDesc t, TypeDesc owner)
    {
        for (TypeDesc? b = t; b != null; b = b.BaseType) if (b == owner) return true;
        return false;
    }

    /// <summary>The value of a method's argument at every call, or Bottom.</summary>
    public Val Arg(MethodDesc m, int i)
    {
        var v = ArgCore(m, i);
        if (Verify) CheckVal('a', m, i, v);
        CurLog?.Add(('a', m, i, v.ToString()));
        return v;
    }

    Val ArgCore(MethodDesc m, int i)
    {
        if (EngineMode) return EngineArg(m, i);
        // (an instance method's this: an object of a type the round before constructed, a subtype of the method's own;
        // when there is one such type, it is that type exactly, however the method is called)
        if (Optimistic && i == 0)
        {
            int n = ThisInfo(m, out var o1);
            if (n == 0) return Val.Top;
            if (n == 1) return Val.Exact(o1!);
            // (two or more types: an object, never null, as the one type's Exact was: what the callers pass does not matter, and a
            // caller's value of another type or a null could not follow the Exact down the lattice)
            if (n == 2) return Val.NonNull;
        }
        else if (i == 0 && !m.Signature.IsStatic && ThisType(m) is { } exact)
        {
            // (never null: an instance method is called on an object; and never less than the calls' own meet, which
            // could be null-or-this-type, so the fact only narrows from one round to the next)
            return Val.Exact(exact);
        }
        if (NoConstantArgs || Indirect.Contains(m)) return Val.Bottom;
        if (!Args.TryGetValue(m, out var a) || i >= a.Length) return Optimistic ? Val.Top : Val.Bottom;
        // (IL2WASM_IL_ARGS_ONLY=text, a debugging aid: argument facts only for the methods whose name contains it)
        if (s_argsOnly != null && !m.ToString()!.Contains(s_argsOnly)) return Val.Bottom;
        // (Top: the method was not called last round, so it is not called now: nothing is known)
        return a[i].State == Val.S.Top && !Optimistic ? Val.Bottom : a[i];
    }

    /// <summary>EngineMode's argument: as the live view's (an instance method's this from the classes constructed under its
    /// owner, read coarsely: none, the one, or many), then the argument's cell (Top: no call seen yet).</summary>
    Val EngineArg(MethodDesc m, int i)
    {
        var v = View;
        if (i == 0 && !NoExactThis && !m.Signature.IsStatic && m.OwningType is MetadataType owner && !owner.IsValueType && !owner.IsInterface && !owner.IsCanonicalSubtype(CanonicalFormKind.Any)
            && !(owner.GetNamespace() == "System" && owner.GetName() is "Object" or "ValueType" or "Enum" or "Delegate" or "MulticastDelegate" or "Array" or "String"))
        {
            if (v.Ask(AliasedCell, s => Coarse.Contains(s, owner), AskHint.Contains(owner))) return Val.NonNull;
            var one = v.Ask(new Cell('c', owner), static s =>
            {
                // (the first two reference types that are not arrays: enough for none, one or many)
                var two = new List<object>(2);
                foreach (var t in s) if (t is MetadataType { IsValueType: false } && !((TypeDesc)t).IsArray) { two.Add(t); if (two.Count == 2) break; }
                return Coarse.Single(two);
            }, AskHint.Single);
            if (one.Count == 0) return Val.Top;
            if (one is { Count: 1, One: MetadataType { IsDelegate: false } o } && !o.IsString && !v.Ask(AliasedCell, s => Coarse.Contains(s, o), AskHint.Contains(o))) return Val.Exact(o);
            return Val.NonNull;
        }
        // (a native server's arguments are the P/Invoke calls' (MethodSource contributes them), as ProgramFacts.Close's rule with native facts)
        if (NoConstantArgs || RuntimeOwned(m) && !(m.OwningType is MetadataType nt && nt.GetNamespace() == "Il2Wasm.Runtime.Natives" && !ProgramFacts.NoNativeFactsAtAll)) return Val.Bottom;
        if (s_argsOnly != null && !m.ToString()!.Contains(s_argsOnly)) return Val.Bottom;
        return v.Arg(m, i);
    }

    /// <summary>A method of il2wasm's runtime: the generated code calls it with arguments of its own (ProgramFacts.Close's rule).</summary>
    internal static bool RuntimeOwned(MethodDesc m) => m.OwningType is MetadataType t && (t.GetNamespace().StartsWith("Il2Wasm.Runtime", StringComparison.Ordinal)
        || t.ContainingType is MetadataType ct && ct.GetNamespace().StartsWith("Il2Wasm.Runtime", StringComparison.Ordinal));

    /// <summary>A method's value at every return (IL2WASM_NO_RETURN_VALUES=1: none), or Bottom.</summary>
    public Val Return(MethodDesc m)
    {
        var v = ReturnCore(m);
        if (Verify) CheckVal('r', m, 0, v);
        CurLog?.Add(('r', m, 0, v.ToString()));
        return v;
    }

    /// <summary>A slot's implementations over the round's constructed types (null: the slot was not reached).</summary>
    public MethodDesc[]? Impls(MethodDesc slot)
    {
        var v = ImplsCore(slot);
        if (Verify) CheckSet('i', slot, v ?? []);
        if (CurLog is { } log) log.Add(('i', slot, 0, EngineMode ? EngineImplsText(slot) : Optimistic ? "" : ImplsTextOf(slot)));
        return v;
    }

    MethodDesc[]? ImplsCore(MethodDesc slot)
    {
        if (EngineMode)
        {
            var set = View.Set(new Cell('i', slot));
            if (s_noImplsMemo)
            {
                var impls = new MethodDesc[set.Count];
                int k = 0;
                foreach (var x in set) impls[k++] = (MethodDesc)x;
                return impls;
            }
            return EngineImpls(slot, set).Arr;
        }
        if (Optimistic)
        {
            if (!LiveImpls!.TryGetValue(slot, out var l)) return [];
            if (!_liveImplArrays.TryGetValue(slot, out var arr) || arr.Length != l.Count) _liveImplArrays[slot] = arr = [.. l];
            return arr;
        }
        return Implementations.TryGetValue(slot, out var i) ? i : null;
    }

    Val ReturnCore(MethodDesc m)
    {
        if (EngineMode && !NoReturnValues) { var ev = View.Return(m); return ev.State is Val.S.Const or Val.S.NonNull or Val.S.Typed or Val.S.Range or Val.S.Top ? ev : Val.Bottom; }
        if (NoReturnValues) return Val.Bottom;
        if (!Returns.TryGetValue(m, out var v)) return Optimistic ? Val.Top : Val.Bottom;
        return v.State is Val.S.Const or Val.S.NonNull or Val.S.Typed or Val.S.Range || Optimistic && v.State == Val.S.Top ? v : Val.Bottom;
    }

    /// <summary>Each class instance field's stored values met (a field whose address was taken: Bottom).</summary>
    public Dictionary<FieldDesc, Val> Fields = new();
    /// <summary>A static's value after its type's static constructor ran at compile time (Lower/Preinit), or null.</summary>
    public Func<FieldDesc, Val?>? PreinitValue;
    /// <summary>The constructed types and all their bases.</summary>
    public HashSet<TypeDesc> ConstructedClasses = [];
    /// <summary>The types Unsafe.As reinterprets to or from.</summary>
    public HashSet<TypeDesc> Aliased = [];
    public static readonly bool NoFieldValues = Environment.GetEnvironmentVariable("IL2WASM_NO_FIELD_VALUES") == "1";

    /// <summary>A class instance field's value: its default (every object starts zeroed) met with every store
    /// reached; Bottom for a field of a value type, a delegate, a string or an array (their storage is written by more
    /// than stfld), and for a field whose type is not an integer or a reference.</summary>
    public Val Field(FieldDesc f)
    {
        var v = FieldCore(f);
        if (Verify) CheckVal('f', f, 0, v);
        CurLog?.Add(('f', f, 0, v.ToString()));
        return v;
    }

    Val FieldCore(FieldDesc f)
    {
        if (NoFieldValues || f.IsStatic || !FieldTracked(f)) return Val.Bottom;
        // (only a field of a class some made object is: a class no object is made of is only ever a view of other
        // objects, Unsafe.As<RawArrayData>(array), whose memory stfld never wrote; nor of a class Unsafe.As names)
        if (EngineMode ? View.Ask(AliasedCell, s => Coarse.Contains(s, f.OwningType), AskHint.Contains(f.OwningType)) : Aliased.Contains(f.OwningType)) return Val.Bottom;
        if (EngineMode ? !View.Ask(new Cell('c', f.OwningType), s => new Coarse.YesNo(s.Count > 0), AskHint.YesStays) : !ConstructedClasses.Contains(f.OwningType)) return Optimistic ? Val.Top : Val.Bottom;
        var k = Il2Wasm.IL.Ir.Kinds.Of(f.FieldType);
        var d = k == Il2Wasm.IL.Ir.VK.Ref ? Val.Null : k is Il2Wasm.IL.Ir.VK.I32 or Il2Wasm.IL.Ir.VK.I64 or Il2Wasm.IL.Ir.VK.Ptr ? Val.Of(0) : Val.Bottom;
        if (d.State == Val.S.Bottom) return d;
        if (EngineMode) return Val.Meet(d, View.Value(new Cell('f', f)));
        return Fields.TryGetValue(f, out var v) ? Val.Meet(d, v) : d;
    }

    // (System.Delegate and System.MulticastDelegate are not IsDelegate, but their fields are a delegate's, which the compiler's
    // generated construction writes (_target, _fn) where no import sees a store: never a fact. IL2WASM_NO_DELEGATE_BASE_FIELDS=1:
    // tracked as before)
    public static bool FieldTracked(FieldDesc f) => f.OwningType is MetadataType { IsValueType: false, IsDelegate: false, IsString: false } ot && !ot.IsArray
        && !ot.GetNamespace().StartsWith("Il2Wasm.Runtime", StringComparison.Ordinal) && f.FieldType.Category is not TypeFlags.Single and not TypeFlags.Double
        && (s_noDelegateBaseFields || !IsDelegateBase(ot))
        && (s_noAttributeFields || !IsAttribute(ot));

    static readonly bool s_noDelegateBaseFields = Environment.GetEnvironmentVariable("IL2WASM_NO_DELEGATE_BASE_FIELDS") == "1";

    // (an attribute object is made by lowering's generated factory (Lower/Assemblies.cs AttributeFactory), which calls its constructor
    // with the blob's arguments and writes its named fields where no import sees a call or a store: its fields are never a fact
    // (f467: HasScriptsAttribute's ScriptTypes folded to null). IL2WASM_NO_ATTRIBUTE_FIELDS=1: tracked as before)
    static readonly bool s_noAttributeFields = Environment.GetEnvironmentVariable("IL2WASM_NO_ATTRIBUTE_FIELDS") == "1";
    static bool IsAttribute(MetadataType t)
    {
        for (var b = t.BaseType; b != null; b = b.BaseType)
            if (b is MetadataType mb && mb.GetName() == "Attribute" && mb.GetNamespace() == "System" && mb.Module == mb.Context.SystemModule) return true;
        return false;
    }
    static bool IsDelegateBase(MetadataType t) => t.GetName() is "Delegate" or "MulticastDelegate" && t.GetNamespace() == "System" && t.Module == t.Context.SystemModule;

    static readonly string? s_argsOnly = Environment.GetEnvironmentVariable("IL2WASM_IL_ARGS_ONLY") is { Length: > 0 } ao ? ao : null;

    public static readonly bool NoReturnValues = Environment.GetEnvironmentVariable("IL2WASM_NO_RETURN_VALUES") == "1";

    /// <summary>The methods the round reached (each one lowered, or inlined into one that was): a method of this round
    /// is a subset of it, so a method not in it is not reached by any later round. Idioms (Lower/ConsoleIdiom.cs) read it.</summary>
    public HashSet<MethodDesc> ReachedMethods = [];

    /// <summary>The types the round constructed that are of a class or derive from it (itself included), in a fixed order.</summary>
    public TypeDesc[] ConstructedOf(TypeDesc b)
    {
        var v = ConstructedCore(b);
        if (Verify) CheckSet('c', b, v);
        CurLog?.Add(('c', b, 0, string.Join(";", v.Select(t => t.ToString()))));
        return v;
    }

    TypeDesc[] ConstructedCore(TypeDesc b)
    {
        if (!EngineMode) return Constructed.Where(t => !t.IsArray && Derives(t, b)).OrderBy(t => t.ToString(), StringComparer.Ordinal).ToArray();
        // (the engine's cell, not arrays, by name: a stable sort, so equal names keep the cell's order as OrderBy keeps them)
        var keyed = new List<(string Name, int Pos, TypeDesc T)>();
        foreach (var x in View.Set(new Cell('c', b))) if ((TypeDesc)x is var t && !t.IsArray) keyed.Add((t.ToString()!, keyed.Count, t));
        keyed.Sort(static (p, q) => string.CompareOrdinal(p.Name, q.Name) is var c && c != 0 ? c : p.Pos.CompareTo(q.Pos));
        var types = new TypeDesc[keyed.Count];
        for (int i = 0; i < types.Length; i++) types[i] = keyed[i].T;
        return types;
    }

    /// <summary>Whether the round reached a method (by any way: a call, a dispatch, a function pointer, reflection).</summary>
    /// <summary>The method has a return fact (it was imported and returns a value).</summary>
    public bool HasReturn(MethodDesc m)
    {
        bool v = HasReturnCore(m);
        if (EngineMode) CurLog?.Add(('h', m, 0, v ? "1" : "0"));
        return v;
    }

    bool HasReturnCore(MethodDesc m) => EngineMode ? View.Value(new Cell('h', m)).State != Val.S.Top : Returns.ContainsKey(m);

    /// <summary>The slot has this implementation (the coarse read, docs/design/SHIFT-6.md 3.1: in EngineMode only the answer
    /// is recorded, so a slot's growing set does not redo the import unless the answer changes).</summary>
    public bool Implements(MethodDesc slot, MethodDesc impl)
    {
        if (!EngineMode) return Array.IndexOf(Impls(slot) ?? [], impl) >= 0;
        bool v = View.Implements(slot, impl);
        CurLog?.Add(('j', (slot, impl), 0, v ? "1" : "0"));
        return v;
    }

    public bool Reached(MethodDesc m)
    {
        bool v = ReachedCore(m);
        if (Verify) CheckFlag('x', m, v);
        CurLog?.Add(('x', m, 0, v ? "1" : "0"));
        return v;
    }

    bool ReachedCore(MethodDesc m) => EngineMode ? View.IsMarked(new MethodNode(m)) : ReachedMethods.Contains(m);

    // (IL2WASM_VERIFY_WORKLIST=1: what the live view answers must only descend, fact by fact: a value goes to one that
    // is the same or lower in the lattice, a set grows, a flag goes false to true; a change that is not one fails the
    // compile, whatever the kind, and a swap between two values of one level too)
    bool Verify => Optimistic && !EngineMode && ProgramFacts.VerifyMonotone;
    readonly Dictionary<(char, object, int), object> _verified = new();

    void CheckVal(char kind, object key, int i, Val v)
    {
        if (_verified.TryGetValue((kind, key, i), out var o) && !Val.Meet((Val)o, v).Equals(v))
            ProgramFacts.Violation($"worklist: the {kind} fact of {key}{(i != 0 ? "#" + i : "")} went from {o} to {v}, which is not a descent");
        _verified[(kind, key, i)] = v;
    }

    void CheckSet<T>(char kind, object key, IEnumerable<T> now) where T : notnull
    {
        var n = new HashSet<T>(now);
        if (_verified.TryGetValue((kind, key, 0), out var o) && ((HashSet<T>)o).Any(x => !n.Contains(x)))
            ProgramFacts.Violation($"worklist: the {kind} set of {key} lost {((HashSet<T>)o).First(x => !n.Contains(x))}");
        _verified[(kind, key, 0)] = n;
    }

    void CheckFlag(char kind, object key, bool v)
    {
        if (_verified.TryGetValue((kind, key, 0), out var o) && (bool)o && !v) ProgramFacts.Violation($"worklist: the {kind} flag of {key} went from true to false");
        _verified[(kind, key, 0)] = v;
    }

    public bool Written(FieldDesc f)
    {
        bool v = WrittenCore(f);
        if (ProgramFacts.FieldTrace != null && CurLog != null && f.ToString()!.Contains(ProgramFacts.FieldTrace)) Console.Error.WriteLine($"written? {f} = {v}: {Environment.StackTrace}");
        if (Verify) CheckFlag('w', f, v);
        CurLog?.Add(('w', f, 0, v ? "1" : "0"));
        return v;
    }

    bool WrittenCore(FieldDesc f) => NoUnwrittenStatics || EngineMode && (View.Written(f.GetTypicalFieldDefinition()) || View.Written(f)) ||
        !EngineMode && ( WrittenStatics.Contains(f.GetTypicalFieldDefinition()) || WrittenStatics.Contains(f));
}
