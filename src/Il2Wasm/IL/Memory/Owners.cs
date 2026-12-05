#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using Il2Wasm.IL.Ir;
using Internal.TypeSystem;

namespace Il2Wasm.IL.Memory;

// Shift 2's ownership, uniqueness and acyclicity inference (docs/design/SHIFT-2.md sections 2 and 3.1).
//
// THIS IS THE STUB the design lead pushed so pieces 2-4 can code against the frozen API from the start: every query
// answers Top (every key Shared, every provenance Unknown, no access paths, every write a possible conflict), and
// IsTop is true, so a consumer that checks IsTop keeps today's behaviour and the modules stay byte-identical to main.
// Piece 1 (shift-2-core) replaces the bodies, not the signatures; a signature changes only by an answer in
// docs/design/SHIFT-2.md.
//
// Switches: IL2WASM_NO_OWNERS=1 (Top, as this stub), IL2WASM_OWNERS_BREAK=1 (every key Unique: the negative tests),
// IL2WASM_OWNERS_DUMP=file, IL2WASM_OWNERS_TRACE=1.

/// <summary>A may-set of the places an object may be held by a heap slot (2.1): <c>Key(k)</c> atoms, <c>Arg(i)</c> atoms
/// (bit i: whatever the caller passed for parameter i) and Unknown. Empty: detached (fresh, or taken out of its slot).</summary>
public readonly record struct Prov(IdSet Keys, uint Args, bool Unknown)
{
    public static readonly Prov Detached = new(IdSet.Empty, 0, false);
    public static readonly Prov Top = new(IdSet.Empty, 0, true);
    public bool IsDetached => Keys.IsEmpty && Args == 0 && !Unknown;
    public Prov Join(Prov o, SetPool pool) => new(pool.Join(Keys, o.Keys), Args | o.Args, Unknown | o.Unknown);
    public override string ToString() => IsDetached ? "detached" : (Unknown ? "?" : "") + (Keys.IsEmpty ? "" : Keys.ToString()) + (Args == 0 ? "" : $" args:{Args:x}");
}

/// <summary>An access path's root (2.1). Any: an unknown prefix (a path longer than <see cref="AccessPath.MaxSteps"/>, or a
/// callee's root the caller cannot name).</summary>
public enum PathRoot : byte { Arg, Val, Static, Var, Any }

/// <summary>An access path: a root and its last <see cref="MaxSteps"/> steps (2.1). Immutable; compared by value.</summary>
public sealed class AccessPath : IEquatable<AccessPath>
{
    public const int MaxSteps = 6;
    public readonly PathRoot Root;
    /// <summary>Arg: the parameter index; Val: the node's id; Static: the static's key id; Var: the slot; Any: 0.</summary>
    public readonly int Index;
    public readonly PathStep[] Steps;

    public AccessPath(PathRoot root, int index, PathStep[] steps)
    {
        if (steps.Length > MaxSteps) { steps = steps[^MaxSteps..]; root = PathRoot.Any; index = 0; }
        Root = root; Index = root == PathRoot.Any ? 0 : index; Steps = steps;
    }

    public AccessPath Append(PathStep s) => new(Root, Index, [.. Steps, s]);

    /// <summary>A callee's path in the caller's terms: an Arg(i) root replaced by the caller's path for argument i (null:
    /// the caller cannot name it, root Any).</summary>
    public AccessPath Substitute(Func<int, AccessPath?> argPath)
    {
        if (Root != PathRoot.Arg) return Root is PathRoot.Val or PathRoot.Var ? new(PathRoot.Any, 0, Steps) : this;
        var p = argPath(Index);
        return p == null ? new(PathRoot.Any, 0, Steps) : new(p.Root, p.Index, [.. p.Steps, .. Steps]);
    }

    public bool Equals(AccessPath? o) => o != null && Root == o.Root && Index == o.Index && Steps.AsSpan().SequenceEqual(o.Steps);
    public override bool Equals(object? o) => Equals(o as AccessPath);
    public override int GetHashCode()
    {
        var h = new HashCode(); h.Add(Root); h.Add(Index);
        foreach (var s in Steps) h.Add(s);
        return h.ToHashCode();
    }
    public override string ToString() => (Root == PathRoot.Any ? "*" : Root + "(" + Index + ")") + string.Concat(Steps.Select(s => (s.Elem ? "[" : ".") + s.Key + (s.Elem ? "]" : "")));
}

/// <summary>A slot: a container as an access path and a key id (-1: every key, a wild write).</summary>
public readonly record struct SlotRef(AccessPath Container, int Key)
{
    public bool Wild => Key < 0;
}

/// <summary>What a key's slots are (2.1): counted owning references, a part's back reference, or frozen (init-only or
/// persistent).</summary>
public enum KeyEdge : byte { Owning, Back, Frozen }

/// <summary>Why a write may break a borrowed path (Borrows' statistics).</summary>
public enum ConflictReason : byte { None, TypeAndPath, SharedStep, RootAlias, Wild, Finalizer, Thread, Top }

/// <summary>A method's ownership summary (2.1), closed over its callees. Arg(i) atoms and roots stay symbolic: a caller
/// substitutes its own arguments.</summary>
public sealed class MethodOwners
{
    public static readonly MethodOwners Top = new() { ResultProv = Prov.Top, Writes = [new SlotRef(new AccessPath(PathRoot.Any, 0, []), -1)] };
    public Prov[] ParamProv = [];
    public Prov ResultProv = Prov.Top;
    public AccessPath? ResultPath;
    /// <summary>Sorted, at most 64 entries; past the cap one wild entry per key (today's Mods).</summary>
    public IReadOnlyList<SlotRef> Writes = [];
    /// <summary>The slots the method leaves cleared after reading them (2.4).</summary>
    public IReadOnlyList<SlotRef> Takes = [];
}

/// <summary>A body's values (2.1, 2.4), for one plan.</summary>
public sealed class BodyOwners
{
    internal static readonly BodyOwners Top = new();
    public Prov Prov(Node v) => Memory.Prov.Top;
    public AccessPath? Path(Node v) => null;
    public bool DetachedAt(Node v, Node use) => false;
    /// <summary>The store that makes <paramref name="load"/> a take (2.4), or null.</summary>
    public Node? TakeOverwrite(Node load) => null;
    public IEnumerable<(Node Call, SlotRef Slot)> CallTakes(Node load) => [];
}

/// <summary>The program's ownership facts (docs/design/SHIFT-2.md 2, 3.1), solved once per round on first use.</summary>
public sealed class OwnerFacts
{
    public static readonly bool Off = Environment.GetEnvironmentVariable("IL2WASM_NO_OWNERS") == "1";
    public static readonly bool Break = Environment.GetEnvironmentVariable("IL2WASM_OWNERS_BREAK") == "1";

    static readonly ConditionalWeakTable<ProgramSolution, OwnerFacts> s_of = new();
    readonly ProgramSolution _sol;

    OwnerFacts(ProgramSolution sol) { _sol = sol; }

    public static OwnerFacts Of(ProgramSolution sol) => s_of.GetValue(sol, s => new OwnerFacts(s));

    /// <summary>True while every answer is the top (the stub, IL2WASM_NO_OWNERS=1, an unsolved round): a consumer keeps
    /// its old rule.</summary>
    public bool IsTop => true;

    public bool Unique(int key) => false;
    public KeyEdge Edge(int key) => KeyEdge.Owning;
    public MethodOwners Method(MethodDesc m) => MethodOwners.Top;
    public BodyOwners Body(PlanContext ctx) => BodyOwners.Top;

    /// <summary>May the two paths denote the same object (2.2)?</summary>
    public bool MayAlias(AccessPath a, AccessPath b, BodyOwners where) => true;

    /// <summary>Does a write to <paramref name="write"/> break a borrow of <paramref name="path"/> (2.2)?</summary>
    public bool Conflicts(SlotRef write, AccessPath path, BodyOwners where, out ConflictReason why)
    {
        why = ConflictReason.Top;
        return true;
    }

    public string Dump(MethodDesc? m = null) => "owners: top (stub)";
}
