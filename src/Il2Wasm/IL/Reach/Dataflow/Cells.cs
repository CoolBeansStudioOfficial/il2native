#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using Internal.TypeSystem;

// The facts of the whole-program fixed point (docs/design/SHIFT-6.md 2.2, 3.2): lattice cells that start at Top (no
// contribution yet: the optimistic end) and only descend as reached code contributes.
namespace Il2Wasm.IL.Reach.Dataflow;

/// <summary>A fact's key. Kinds: 'a' a method's argument (Key a MethodDesc, Index the argument), 'r' a method's return,
/// 'f' an instance field's value, 'w' a static field written, 't' a place's value types (Key and Index as for the place:
/// an argument, a return with Index -1, a field with Index -2), 'i' a slot's implementations, 'c' the types constructed
/// under a base, 'y' the Type values of a place (Reach/TypeFlow.cs's FlowLoc), 'x' anything else a source names.</summary>
public readonly record struct Cell(char Kind, object Key, int Index = 0)
{
    public override string ToString() => Kind + " " + Key + (Index != 0 ? " " + Index : "");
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
/// against the node being processed: when the fact descends, the node is processed again (docs/design/SHIFT-6.md 2.2).
/// After the fixed point the same view answers lowering, read-only (Result.Facts).</summary>
public interface IFactView
{
    Val Value(Cell c);
    TypeSet Types(Cell c);
    /// <summary>A grow-only set: a slot's implementations ('i'), the types constructed under a base ('c'), or any set a source names.</summary>
    IReadOnlyCollection<object> Set(Cell c);
    bool IsMarked(DepNode n);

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
}

/// <summary>The dependencies of the node kinds a source handles. Static is called when the node is first marked and again
/// whenever a fact it read descends; it must be monotone: weaker facts give the same dependencies or more, and the same
/// contributions or weaker ones (checked under IL2WASM_DATAFLOW_CHECK=1).</summary>
public interface IDependencySource
{
    bool Handles(DepNode n);
    void Dependencies(DepNode n, IFactView facts, IDepSink sink);
}
