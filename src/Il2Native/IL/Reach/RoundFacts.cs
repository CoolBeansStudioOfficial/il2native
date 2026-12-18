#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using Internal.TypeSystem;
using Il2Native.IL.Reach.Dataflow;

namespace Il2Native.IL.Reach;

/// <summary>The facts the reach reads while it imports a method (the dataflow engine's cells, Reach/Dataflow): every read goes
/// through the view of the node being processed on this thread (<see cref="Current"/>), which records it, and each is recorded
/// for the import cache too. Every fact only removes code:
/// <list type="bullet">
/// <item>the static fields some reached code writes (stsfld, or their address taken): every other one reads as its
/// default (IL2NATIVE_NO_UNWRITTEN_STATICS=1: none);</item>
/// <item>each method's arguments, met over all the calls the constant propagation saw, for methods reached by no other
/// way (a dispatch, ldftn, the entry, the runtime's generated code): a constant at every call is a constant in the body
/// (IL2NATIVE_NO_CONSTANT_ARGS=1: none);</item>
/// <item>each dispatch slot's implementations over the types constructed: a virtual call whose every
/// implementation has the same constant value has that value (IL2NATIVE_NO_DEVIRT_VALUES=1: none).</item>
/// </list></summary>
public sealed class RoundFacts
{
    public static readonly bool NoUnwrittenStatics = Environment.GetEnvironmentVariable("IL2NATIVE_NO_UNWRITTEN_STATICS") == "1";
    public static readonly bool NoConstantArgs = Environment.GetEnvironmentVariable("IL2NATIVE_NO_CONSTANT_ARGS") == "1";
    public static readonly bool NoDevirtValues = Environment.GetEnvironmentVariable("IL2NATIVE_NO_DEVIRT_VALUES") == "1";
    /// <summary>IL2NATIVE_FIELD_VALUES_BREAK=1 (test switch, the rule broken): an instance field's value is its stores'
    /// alone, without the default every object starts with.</summary>
    static readonly bool s_fieldValuesBreak = Environment.GetEnvironmentVariable("IL2NATIVE_FIELD_VALUES_BREAK") == "1";
    /// <summary>IL2NATIVE_EXACT_THIS_BREAK=1 (test switch, the rule broken): an instance method's this is an object of
    /// exactly its owner (a class objects are made of) even when subclasses are constructed too.</summary>
    static readonly bool s_exactThisBreak = Environment.GetEnvironmentVariable("IL2NATIVE_EXACT_THIS_BREAK") == "1";

    /// <summary>The live view of the dataflow engine (Reach/Dataflow/MethodSource.cs): the facts read as they stand while the program is still being
    /// reached, each starting from the optimistic end and only descending as more of the program is reached: an argument no
    /// call has been seen to give is Top (not yet called), a return not yet seen is Top, a field of a class no object has been
    /// made of is Top, a slot with no implementation yet is the empty set, an instance method's this with no constructed
    /// subtype is Top. Only the engine's own view is optimistic: lowering's, from the fixed point, is not.</summary>
    public bool Optimistic;

    /// <summary>This predecessor supplied receiver values for readonly primitive instance methods.</summary>
    internal bool HasPrimitiveReceiverFacts { get; init; }

    internal static RoundFacts FromScanResult(Result result, Func<FieldDesc, Val?>? preinit = null) => new()
    {
        PreinitValue = preinit,
        HasPrimitiveReceiverFacts = result.Value(DispatchFacts.PrimitiveReceiverProvider).Equals(Val.Of(1)),
    };

    internal bool CanReadPrimitiveReceiver(MethodDesc method)
    {
        CurLog?.Add(('q', method, 0, PrimitiveReceiverAnswer));
        return HasPrimitiveReceiverFacts;
    }

    string PrimitiveReceiverAnswer => HasPrimitiveReceiverFacts ? "1" : "0";

    /// <summary>The view of the node the engine is processing on this thread. The answers are the live
    /// view's (Optimistic: Top is the optimistic end). Nothing is written on read: no memo, no shared log (the import cache's log is
    /// per thread), so imports can run on several threads at once.</summary>
    [ThreadStatic] internal static IFactView? Current;
    [ThreadStatic] static List<(char Kind, object Key, int Index, string Answer)>? t_log;

    static IFactView View => Current ?? throw new InvalidOperationException("dataflow: a fact read outside the engine's processing");
    /// <summary>The types Unsafe.As reinterprets (a set cell of the engine).</summary>
    internal static readonly Cell AliasedCell = new('x', "aliased");

    /// <summary>The log the import cache records reads into: this thread's.</summary>
    internal List<(char Kind, object Key, int Index, string Answer)>? CurLog => t_log;

    /// <summary>Starts (a list) or stops (null) recording the reads of an import for the import cache.</summary>
    internal void SetLog(List<(char, object, int, string)>? log) => t_log = log;

    /// <summary>A read recorded for the import cache (one ProgramFacts makes itself: a preinitialized static's value).</summary>
    internal void LogRead(char kind, object key, int index, string answer) => CurLog?.Add((kind, key, index, answer));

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
        'i' => EngineImplsText((MethodDesc)key),
        'j' => View.Implements((((MethodDesc, MethodDesc))key).Item1, (((MethodDesc, MethodDesc))key).Item2) ? "1" : "0",
        'h' => HasReturnCore((MethodDesc)key) ? "1" : "0",
        'o' => Optimistic ? "1" : "0",
        'q' => PrimitiveReceiverAnswer,
        _ => throw new InvalidOperationException("read " + kind),
    };

    /// <summary>The engine's implementations of a slot, as an array and as the import cache's text, made once per size of the
    /// slot's set: the engine's sets only grow, in order (Engine.SetOf, an append-only list; its own reads record the count),
    /// so a set of the same list and count is the same set, and a larger one extends the text of a smaller one. Before
    /// (IL2NATIVE_NO_IMPLS_MEMO=1) every read made a new array, and every recorded read the whole text: a third of the
    /// self-compile's reach went to joining the names of a large slot's implementations.</summary>
    sealed class EngineImplsMemo { public IReadOnlyCollection<object>? List; public int N; public MethodDesc[] Arr = []; public string? Text; public int TextN; }
    readonly Dictionary<MethodDesc, EngineImplsMemo> _engineImpls = new();
    static readonly bool s_noImplsMemo = Environment.GetEnvironmentVariable("IL2NATIVE_NO_IMPLS_MEMO") == "1";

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

    /// <summary>Per slot, an implementation whose value under this view is Bottom for any arguments (ProgramFacts.Call).</summary>
    internal readonly System.Collections.Concurrent.ConcurrentDictionary<MethodDesc, MethodDesc> BottomImpls = new();
    public static readonly bool NoExactThis = Environment.GetEnvironmentVariable("IL2NATIVE_NO_EXACT_THIS") == "1";

    /// <summary>The value of a method's argument at every call, or Bottom.</summary>
    public Val Arg(MethodDesc m, int i)
    {
        var v = ArgCore(m, i);
        CurLog?.Add(('a', m, i, v.ToString()));
        return v;
    }

    /// <summary>A call argument. For an instance receiver, scan can use call-site evidence, but only a closed
    /// constructed-class inventory can supply an exact receiver by exclusion.</summary>
    Val ArgCore(MethodDesc m, int i)
    {
        var v = View;
        if (i == 0 && !NoExactThis && !m.Signature.IsStatic && m.OwningType is MetadataType owner && !owner.IsValueType && !owner.IsInterface && !owner.IsCanonicalSubtype(CanonicalFormKind.Any)
            && !(owner.GetNamespace() == "System" && owner.GetName() is "Object" or "ValueType" or "Enum" or "Delegate" or "MulticastDelegate" or "Array" or "String"))
        {
            // (the receiver's own cell, the meet of every way in (a direct call's receiver, the constructed types a slot resolves to this
            // implementation on: DispatchFacts.Arguments), when it holds one exact class under the owner (null-or-that-class is that
            // class: a receiver is never null): TextWriter.WriteLine(int), which only the console's writer inherits, then calls
            // Write(int) on it directly. Its types are the objects' own, so Unsafe.As's views (the aliased types, which make the
            // reading from the constructed classes below unsound) do not weaken it. IL2NATIVE_NO_IMPL_RECEIVERS=1: not)
            if (!DispatchFacts.NoImplReceivers && v.Arg(m, 0) is { State: Val.S.NonNull or Val.S.Typed, Type: MetadataType { IsValueType: false, IsDelegate: false } x } && !x.IsString
                && x.CanCastTo(owner)) return Val.Exact(x);
            if (v.Ask(AliasedCell, s => Coarse.Contains(s, owner), AskHint.Contains(owner))) return Val.NonNull;
            var cell = new Cell('c', owner);
            // An open inventory going empty -> singleton must not erase an already
            // declared general dispatch. During scan only its existence matters.
            if (Optimistic)
                return v.Ask(cell, static s => new Coarse.YesNo(s.Any(IsReceiverClass)), AskHint.YesStays) ? Val.NonNull : Val.Top;

            var one = v.Ask(cell, static s =>
            {
                // (the first two reference types that are not arrays: enough for none, one or many)
                var two = new List<object>(2);
                foreach (var t in s) if (IsReceiverClass(t)) { two.Add(t); if (two.Count == 2) break; }
                return Coarse.Single(two);
            }, AskHint.Single);
            if (one.Count == 0) return Val.Top;
            if (s_exactThisBreak && !owner.IsAbstract && !v.Ask(AliasedCell, s => Coarse.Contains(s, owner), AskHint.Contains(owner))) return Val.Exact(owner);
            if (one is { Count: 1, One: MetadataType { IsDelegate: false } o } && !o.IsString && !v.Ask(AliasedCell, s => Coarse.Contains(s, o), AskHint.Contains(o))) return Val.Exact(o);
            return Val.NonNull;
        }
        // (a native server's arguments are the P/Invoke calls' (MethodSource contributes them), as ProgramFacts.Close's rule with native facts)
        if (NoConstantArgs || RuntimeOwned(m) && !(m.OwningType is MetadataType nt && nt.GetNamespace() == "Il2Native.Runtime.Natives" && !ProgramFacts.NoNativeFactsAtAll)) return Val.Bottom;
        if (s_argsOnly != null && !m.ToString()!.Contains(s_argsOnly)) return Val.Bottom;
        return v.Arg(m, i);
    }

    static bool IsReceiverClass(object type) => type is MetadataType { IsValueType: false, IsArray: false };

    /// <summary>A method of il2native's runtime: the generated code calls it with arguments of its own (ProgramFacts.Close's rule).</summary>
    internal static bool RuntimeOwned(MethodDesc m) => m.OwningType is MetadataType t && (t.GetNamespace().StartsWith("Il2Native.Runtime", StringComparison.Ordinal)
        || t.ContainingType is MetadataType ct && ct.GetNamespace().StartsWith("Il2Native.Runtime", StringComparison.Ordinal));

    /// <summary>A method's value at every return (IL2NATIVE_NO_RETURN_VALUES=1: none), or Bottom.</summary>
    public Val Return(MethodDesc m)
    {
        var v = ReturnCore(m);
        CurLog?.Add(('r', m, 0, v.ToString()));
        return v;
    }

    /// <summary>A slot's implementations (the engine's set of the slot).</summary>
    public MethodDesc[]? Impls(MethodDesc slot)
    {
        var v = ImplsCore(slot);
        if (CurLog is { } log) log.Add(('i', slot, 0, EngineImplsText(slot)));
        return v;
    }

    MethodDesc[]? ImplsCore(MethodDesc slot)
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

    Val ReturnCore(MethodDesc m)
    {
        if (NoReturnValues) return Val.Bottom;
        var ev = View.Return(m);
        return ev.State is Val.S.Const or Val.S.NonNull or Val.S.Typed or Val.S.Range or Val.S.Top ? ev : Val.Bottom;
    }

    /// <summary>A static's value after its type's static constructor ran at compile time (Lower/Preinit), or null.</summary>
    public Func<FieldDesc, Val?>? PreinitValue;
    static readonly bool s_noUnmadeFieldsTop = Environment.GetEnvironmentVariable("IL2NATIVE_NO_UNMADE_FIELDS_TOP") == "1";
    public static readonly bool NoFieldValues = Environment.GetEnvironmentVariable("IL2NATIVE_NO_FIELD_VALUES") == "1";

    /// <summary>A class instance field's value: its default (every object starts zeroed) met with every store
    /// reached; Bottom for a field of a value type, a delegate, a string or an array (their storage is written by more
    /// than stfld), and for a field whose type is not an integer or a reference.</summary>
    public Val Field(FieldDesc f)
    {
        var v = FieldCore(f);
        CurLog?.Add(('f', f, 0, v.ToString()));
        return v;
    }

    Val FieldCore(FieldDesc f)
    {
        if (NoFieldValues || f.IsStatic || !FieldTracked(f)) return Val.Bottom;
        // (only a field of a class some made object is: a class no object is made of is only ever a view of other
        // objects, Unsafe.As<RawArrayData>(array), whose memory stfld never wrote; nor of a class Unsafe.As names)
        if (View.Ask(AliasedCell, s => Coarse.Contains(s, f.OwningType), AskHint.Contains(f.OwningType))) return Val.Bottom;
        // (lowering's final view too: code that reads a field of a class no object is made of cannot run, as the engine read it when it
        // left that code's calls unmarked; a canonical template's fields are not (made types' objects run its code). Constructions outside
        // the engine's are lowering's misses, which resume it. IL2NATIVE_NO_UNMADE_FIELDS_TOP=1: Bottom for lowering)
        if (!View.Ask(new Cell('c', f.OwningType), s => new Coarse.YesNo(s.Count > 0), AskHint.YesStays))
            return Optimistic || !s_noUnmadeFieldsTop && !f.OwningType.IsCanonicalSubtype(CanonicalFormKind.Any) ? Val.Top : Val.Bottom;
        var k = Il2Native.IL.Ir.Kinds.Of(f.FieldType);
        var d = k == Il2Native.IL.Ir.VK.Ref ? Val.Null : k is Il2Native.IL.Ir.VK.I32 or Il2Native.IL.Ir.VK.I64 or Il2Native.IL.Ir.VK.Ptr ? Val.Of(0) : Val.Bottom;
        if (d.State == Val.S.Bottom) return d;
        return s_fieldValuesBreak && View.Value(new Cell('f', f)) is { State: Val.S.Const } stored ? stored : Val.Meet(d, View.Value(new Cell('f', f)));
    }

    // (System.Delegate and System.MulticastDelegate are not IsDelegate, but their fields are a delegate's, which the compiler's
    // generated construction writes (_target, _fn) where no import sees a store: never a fact. IL2NATIVE_NO_DELEGATE_BASE_FIELDS=1:
    // tracked as before)
    public static bool FieldTracked(FieldDesc f) => f.OwningType is MetadataType { IsValueType: false, IsDelegate: false, IsString: false } ot && !ot.IsArray
        && !ot.GetNamespace().StartsWith("Il2Native.Runtime", StringComparison.Ordinal) && f.FieldType.Category is not TypeFlags.Single and not TypeFlags.Double
        && (s_noDelegateBaseFields || !IsDelegateBase(ot))
        && (s_noAttributeFields || !IsAttribute(ot));

    static readonly bool s_noDelegateBaseFields = Environment.GetEnvironmentVariable("IL2NATIVE_NO_DELEGATE_BASE_FIELDS") == "1";

    // (an attribute object is made by lowering's generated factory (Lower/Assemblies.cs AttributeFactory), which calls its constructor
    // with the blob's arguments and writes its named fields where no import sees a call or a store: its fields are never a fact
    // (f467: HasScriptsAttribute's ScriptTypes folded to null). IL2NATIVE_NO_ATTRIBUTE_FIELDS=1: tracked as before)
    static readonly bool s_noAttributeFields = Environment.GetEnvironmentVariable("IL2NATIVE_NO_ATTRIBUTE_FIELDS") == "1";
    static bool IsAttribute(MetadataType t)
    {
        for (var b = t.BaseType; b != null; b = b.BaseType)
            if (b is MetadataType mb && mb.GetName() == "Attribute" && mb.GetNamespace() == "System" && mb.Module == mb.Context.SystemModule) return true;
        return false;
    }
    static bool IsDelegateBase(MetadataType t) => t.GetName() is "Delegate" or "MulticastDelegate" && t.GetNamespace() == "System" && t.Module == t.Context.SystemModule;

    static readonly string? s_argsOnly = Environment.GetEnvironmentVariable("IL2NATIVE_IL_ARGS_ONLY") is { Length: > 0 } ao ? ao : null;

    public static readonly bool NoReturnValues = Environment.GetEnvironmentVariable("IL2NATIVE_NO_RETURN_VALUES") == "1";

    /// <summary>The types constructed that are of a class or derive from it (itself included), in a fixed order.</summary>
    public TypeDesc[] ConstructedOf(TypeDesc b)
    {
        var v = ConstructedCore(b);
        CurLog?.Add(('c', b, 0, string.Join(";", v.Select(t => t.ToString()))));
        return v;
    }

    TypeDesc[] ConstructedCore(TypeDesc b)
    {
        // (the engine's cell, not arrays, by name: a stable sort, so equal names keep the cell's order as OrderBy keeps them)
        var keyed = new List<(string Name, int Pos, TypeDesc T)>();
        foreach (var x in View.Set(new Cell('c', b))) if ((TypeDesc)x is var t && !t.IsArray) keyed.Add((t.ToString()!, keyed.Count, t));
        keyed.Sort(static (p, q) => string.CompareOrdinal(p.Name, q.Name) is var c && c != 0 ? c : p.Pos.CompareTo(q.Pos));
        var types = new TypeDesc[keyed.Count];
        for (int i = 0; i < types.Length; i++) types[i] = keyed[i].T;
        return types;
    }

    /// <summary>The method has a return fact (it was imported and returns a value).</summary>
    public bool HasReturn(MethodDesc m)
    {
        bool v = HasReturnCore(m);
        CurLog?.Add(('h', m, 0, v ? "1" : "0"));
        return v;
    }

    bool HasReturnCore(MethodDesc m) => View.Value(new Cell('h', m)).State != Val.S.Top;

    /// <summary>The slot has this implementation (the coarse read: only the answer is recorded, so a
    /// slot's growing set does not redo the import unless the answer changes).</summary>
    public bool Implements(MethodDesc slot, MethodDesc impl)
    {
        bool v = View.Implements(slot, impl);
        CurLog?.Add(('j', (slot, impl), 0, v ? "1" : "0"));
        return v;
    }

    public bool Reached(MethodDesc m)
    {
        bool v = ReachedCore(m);
        CurLog?.Add(('x', m, 0, v ? "1" : "0"));
        return v;
    }

    bool ReachedCore(MethodDesc m) => View.IsMarked(new MethodNode(m));

    public bool Written(FieldDesc f)
    {
        bool v = WrittenCore(f);
        if (ProgramFacts.FieldTrace != null && CurLog != null && f.ToString()!.Contains(ProgramFacts.FieldTrace)) Console.Error.WriteLine($"written? {f} = {v}: {Environment.StackTrace}");
        CurLog?.Add(('w', f, 0, v ? "1" : "0"));
        return v;
    }

    bool WrittenCore(FieldDesc f) => NoUnwrittenStatics || View.Written(f.GetTypicalFieldDefinition()) || View.Written(f);
}
