#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using Internal.TypeSystem;

// The facts of the whole-program fixed point: lattice cells that start at Top (no
// contribution yet: the optimistic end) and only descend as reached code contributes.
namespace Il2Native.IL.Reach.Dataflow;

/// <summary>A fact's key. Kinds: 'a' a method's argument (Key a MethodDesc, Index the argument), 'r' a method's return,
/// 'f' an instance field's value, 'w' a static field written, 't' a place's value types (Key and Index as for the place:
/// an argument, a return with Index -1, a field with Index -2), 'i' a slot's implementations, 'c' the types constructed
/// under a base (and the types implementing an interface), 'y' the Type values of a place (Reach/TypeFlow.cs's FlowLoc),
/// 'h' a method has a return fact (its import ran and returns a value), 'm' a node is marked (IsMarked), 'u' a method is
/// reached other than by a call an import saw (Bottom: a virtual implementation, a function pointer, a root; Key a MethodDesc), 'x' anything
/// else a source names ("aliased": the types Unsafe.As reinterprets; "all": every constructed type).</summary>
public readonly record struct Cell(char Kind, object Key, int Index = 0)
{
    public override string ToString() => Kind + " " + Key + (Index != 0 ? " " + Index : "");
}

/// <summary>One read an import made, with its answer as text: a value's
/// and a type set's text, a set's members' stable names sorted, a coarse read's derived answer ("one X", "none", "many",
/// "yes", "no"). The import cache keys a kept import by its reads in order.</summary>
public readonly record struct FactRead(Cell Cell, string Answer)
{
    public override string ToString() => Cell + " = " + Answer;
}

/// <summary>The exact types a value can be: Top (none yet), up to <see cref="Max"/> types, or Bottom (any).</summary>
public readonly struct TypeSet : IEquatable<TypeSet>
{
    public const int Max = 4;
    readonly TypeDesc[]? _types;   // sorted by text; null with _bottom false: Top
    readonly bool _bottom;
    TypeSet(TypeDesc[]? types, bool bottom) { _types = types; _bottom = bottom; }

    public static readonly TypeSet Top = new(null, false), Bottom = new(null, true);
    public static TypeSet Of(TypeDesc t) => new([t], false);
    public bool IsTop => !_bottom && _types == null;
    public bool IsBottom => _bottom;
    public ReadOnlySpan<TypeDesc> Types => _types;
    public bool IsExact(out TypeDesc t) { t = _types is [var one] ? one : null!; return t != null; }

    public TypeSet Meet(TypeSet o)
    {
        if (_bottom || o._bottom) return Bottom;
        if (_types == null) return o;
        if (o._types == null) return this;
        var set = new HashSet<TypeDesc>(_types);
        var ul = new List<TypeDesc>(_types);
        foreach (var t in o._types) if (set.Add(t)) ul.Add(t);
        // (by text, ties in the order above: OrderBy's stable order)
        var keys = new string[ul.Count];
        var order = new int[ul.Count];
        for (int i = 0; i < order.Length; i++) { keys[i] = ul[i].ToString()!; order[i] = i; }
        Array.Sort(order, (a, b) => string.CompareOrdinal(keys[a], keys[b]) is var c && c != 0 ? c : a.CompareTo(b));
        var u = new TypeDesc[order.Length];
        for (int i = 0; i < u.Length; i++) u[i] = ul[order[i]];
        return u.Length > Max ? Bottom : new(u, false);
    }

    public bool Equals(TypeSet o) => _bottom == o._bottom && (_types == null ? o._types == null : o._types != null && _types.AsSpan().SequenceEqual(o._types));
    public override bool Equals(object? o) => o is TypeSet s && Equals(s);
    public override int GetHashCode()
    {
        if (_bottom) return 1;
        if (_types == null) return 0;
        int h = 17;
        foreach (var t in _types) h = h * 31 + t.GetHashCode();
        return h;
    }
    public override string ToString() => _bottom ? "Bottom" : _types == null ? "Top" : "{" + string.Join<TypeDesc>(",", _types) + "}";
}

/// <summary>What a dependency source reads of the facts while the program is still being reached. Every read is recorded
/// against the node being processed: when the fact descends, the node is processed again.
/// After the fixed point the same view answers lowering, read-only (Result.Facts).</summary>
public interface IFactView
{
    Val Value(Cell c);
    TypeSet Types(Cell c);
    /// <summary>A grow-only set: a slot's implementations ('i'), the types constructed under a base ('c'), or any set a source names.</summary>
    IReadOnlyCollection<object> Set(Cell c);
    bool IsMarked(DepNode n);

    /// <summary>A coarse read: the question a reader asks of a set cell, of
    /// which only the answer is recorded; the reader is processed again only when the answer changes (an early cutoff).
    /// The question must be a function of the set's members alone, and its answer compared by Equals.</summary>
    T Ask<T>(Cell c, Func<IReadOnlyCollection<object>, T> question) => question(Set(c));

    /// <summary>Ask, with what the engine may know of the question (AskHint): the answer is the same.</summary>
    T Ask<T>(Cell c, Func<IReadOnlyCollection<object>, T> question, AskHint hint) => Ask(c, question);

    /// <summary>The slot's one implementation so far, or null (none, or more than one): answer "one X", "none", "many".</summary>
    MethodDesc? SingleImplementation(MethodDesc slot) => Ask(new Cell('i', slot), Coarse.Single, AskHint.Single) is { One: MethodDesc m } ? m : null;
    /// <summary>The slot has this implementation: "yes" / "no".</summary>
    bool Implements(MethodDesc slot, MethodDesc impl) => Ask(new Cell('i', slot), s => Coarse.Contains(s, impl), AskHint.Contains(impl));
    /// <summary>The one type constructed under a base so far, or null (none, or more than one): "one X", "none", "many".</summary>
    TypeDesc? SingleConstructed(TypeDesc baseType) => Ask(new Cell('c', baseType), Coarse.Single, AskHint.Single) is { One: TypeDesc t } ? t : null;
    /// <summary>Objects of the type exist: "yes" / "no".</summary>
    bool IsConstructed(TypeDesc t) => Ask(new Cell('c', t), s => Coarse.Contains(s, t), AskHint.Contains(t));

    // (the facts RoundFacts answers today, by name; each is one of the reads above)
    Val Arg(MethodDesc m, int i) => Value(new Cell('a', m, i));
    Val Return(MethodDesc m) => Value(new Cell('r', m));
    Val Field(FieldDesc f) => Value(new Cell('f', f));
    bool Written(FieldDesc f) => Value(new Cell('w', f)).State != Val.S.Top;
    bool Reached(MethodDesc m) => IsMarked(new MethodNode(m));
}

/// <summary>What a dependency source adds while it processes a node.</summary>
public interface IDepSink
{
    /// <summary>The node needs target.</summary>
    void Static(DepNode target, string reason);
    /// <summary>The node needs target once condition is marked too (NativeAOT's CombinedDependencyListEntry).</summary>
    void Conditional(DepNode condition, DepNode target, string reason);
    /// <summary>A meet into a value cell.</summary>
    void Contribute(Cell c, Val v);
    void ContributeTypes(Cell c, TypeSet t);
    /// <summary>A member added to a grow-only set cell.</summary>
    void Add(Cell c, object member);
    /// <summary>The node needs target as a fact-guarded replacement (a helper put in place of a call while a guard on the
    /// facts holds): Static, and the check accepts losing it once a cell the node read has changed (the
    /// second allowed loss). The guard must be monotone: true at Top, never true again once false.</summary>
    void Replacement(DepNode target, string reason) => Static(target, reason);
}

/// <summary>What another piece adds to a method's processing, from its import: called by MethodSource after
/// the import, on the import's thread, before the body is dropped; its sink is the method node's.</summary>
public interface IImportFacet
{
    void Imported(MethodDesc m, Il2Native.IL.Memory.ImportedMethod u, Il2Native.IL.Memory.MethodSummary s, IFactView facts, IDepSink sink);
}

/// <summary>The helpers the fact-guarded rules of one import put in place of calls (the idioms fill it):
/// per thread, collected only between Begin and End, so the rounds collect nothing. MethodSource declares each through
/// IDepSink.Replacement.</summary>
public static class FactGuarded
{
    [ThreadStatic] static HashSet<MethodDesc>? t_introduced;
    [ThreadStatic] static List<(MethodDesc Call, bool Slot)>? t_replaced;
    public static void Begin() { t_introduced = []; t_replaced = []; }
    public static IReadOnlyCollection<MethodDesc> End() { var l = t_introduced ?? []; t_introduced = null; return l; }
    /// <summary>The calls the rules replaced since Begin, in order (taken after End).</summary>
    public static IReadOnlyList<(MethodDesc Call, bool Slot)> EndReplaced() { var l = t_replaced ?? []; t_replaced = null; return l; }
    /// <summary>The calls replaced so far, without ending (ProgramFacts.Import, before the import is kept: the cache's entry must
    /// hold them, and IL2NATIVE_CACHE=verify or _EAGER encodes it at once).</summary>
    public static IReadOnlyList<(MethodDesc Call, bool Slot)> Replaced() => t_replaced ?? (IReadOnlyList<(MethodDesc, bool)>)[];
    /// <summary>Records the replaced calls on a summary, each once (MethodSummary.ReplacedCalls/ReplacedSlots).</summary>
    public static void AddTo(Il2Native.IL.Memory.MethodSummary s, IReadOnlyList<(MethodDesc Call, bool Slot)> replaced)
    {
        foreach (var (x, slot) in replaced)
        {
            if (!s.ReplacedCalls.Contains(x)) s.ReplacedCalls.Add(x);
            if (slot && !s.ReplacedSlots.Contains(x)) s.ReplacedSlots.Add(x);
        }
    }
    /// <summary>A helper a fact-guarded rule put in place of a call (nothing outside Begin and End).</summary>
    public static void Add(MethodDesc helper) => t_introduced?.Add(helper);
    /// <summary>The call a fact-guarded rule put a helper in place of (nothing outside Begin and End); slot: it was a virtual call.</summary>
    public static void Replaced(MethodDesc call, bool slot) => t_replaced?.Add((call, slot));
}

/// <summary>The dependencies of the node kinds a source handles. Static is called when the node is first marked and again
/// whenever a fact it read descends; it must be monotone: weaker facts give the same dependencies or more, and the same
/// contributions or weaker ones (checked under IL2NATIVE_DATAFLOW_CHECK=1).</summary>
public interface IDependencySource
{
    bool Handles(DepNode n);
    void Dependencies(DepNode n, IFactView facts, IDepSink sink);
}

/// <summary>The answers of the coarse reads (IFactView.Ask): small values compared by Equals, whose text is the read's answer.</summary>
/// <summary>What a question of a set cell is, for the engine (sets only grow): Key, the question is Coarse.Contains of that
/// member, whose answer can change only when the member is added; Final, an answer no growth of the set can change. The engine
/// then wakes only the askers an addition can concern (IL2NATIVE_NO_ASK_HINTS=1: every asker of the cell is asked again at each
/// addition, as before); the answer and when a reader is processed again are the same.</summary>
public sealed record AskHint(object? Key, Func<object?, bool>? Final)
{
    public static AskHint Contains(object member) => new(member, null);
    /// <summary>Coarse.Single's shape (none, one, many): "many" stays many.</summary>
    public static readonly AskHint Single = new(null, a => a is Coarse.SingleAnswer { Count: 2 });
    /// <summary>A yes/no question whose yes stays yes as members are added (the set is not empty, some member is of a kind).</summary>
    public static readonly AskHint YesStays = new(null, a => a is Coarse.YesNo { Value: true });
}

public static class Coarse
{
    /// <summary>A set's one member: Count 0 (none), 1 (One), 2 (many).</summary>
    public readonly record struct SingleAnswer(int Count, object? One)
    {
        public override string ToString() => Count == 0 ? "none" : Count == 1 ? "one " + One : "many";
    }

    /// <summary>A yes/no answer whose text is "yes"/"no".</summary>
    public readonly record struct YesNo(bool Value)
    {
        public override string ToString() => Value ? "yes" : "no";
        public static implicit operator bool(YesNo y) => y.Value;
    }

    public static SingleAnswer Single(IReadOnlyCollection<object> s)
    {
        if (s.Count != 1) return new(s.Count == 0 ? 0 : 2, null);
        foreach (var m in s) return new(1, m);
        return new(0, null);
    }

    public static YesNo Contains(IReadOnlyCollection<object> s, object x)
    {
        if (s is Engine.MemberList ml) return new(ml.Has(x));
        foreach (var m in s) if (Equals(m, x)) return new(true);
        return new(false);
    }

    /// <summary>A set's members as the stable text a FactRead records: their names, sorted.</summary>
    public static string SetText(IReadOnlyCollection<object> s)
    {
        // (equal strings are the same text, so an unstable sort gives what a stable one does)
        var names = new List<string?>(s.Count);
        foreach (var m in s) names.Add(m.ToString());
        names.Sort(StringComparer.Ordinal);
        return string.Join(";", names);
    }
}
