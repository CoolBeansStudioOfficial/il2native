#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using Il2Native.IL.Ir;
using Internal.TypeSystem;

namespace Il2Native.IL.Memory;

/// <summary>Delegate targets by creation. A delegate made at `newobj D(target, ldftn f)` (or
/// ldvirtftn) whose target's set is exact holds, in place of D's own id, the pseudo-types (D, t) for each type t its target can
/// be ((D, none) for a null target): ids past the constructed types', so that the groups graph can give each its own target
/// hub instead of one hub for every delegate of D (Groups.cs, hook E).
/// <para>D's own id keeps its meaning, a D whose target is not known (a creation the sites do not show, a Top target, a clone,
/// a cone read): the join of {(D, t)} and {D} is {D}, which says "any target", so a union never loses a creation the sites do
/// not show. A set holds no (D, t) beside D (subsumed), and at most <see cref="PerDelegateCap"/> pseudo-types of one D (past
/// that, D: any target). Monotone, and the order of the solve does not matter (a lattice join).</para>
/// <para>Every reader of the type sets but Groups' hook E sees the projection <see cref="Real(IdSet)"/>, each pseudo-type
/// read as its D: the cap counts it, Filter admits a pseudo-type when it admits its D, the sites that look at a set's members
/// (a call's targets, the holder keys, a delegate's Invoke, the array models) and every result (ExactTypes, ExactTypesById,
/// KeyTypes, FieldHolds, ElementsHold) see it. So the solve's projected sets are today's, set for set: only a reader of the
/// raw sets (Groups.cs HoldsIds) sees a difference.</para>
/// <para>Groups.cs reads the raw sets, and before hook E it drops an id outside the declared type's cone, which would lose the D
/// of a pseudo-type: so the pseudo-types are made only when <see cref="DelegatePseudoOn"/> (on by default now that hook E is merged;
/// IL2NATIVE_DELEGATE_PSEUDO=0 off). Never in the site-token solve.</para></summary>
public sealed partial class ProgramSolution
{
    /// <summary>Whether delegate sets hold pseudo ids in place of D's own id (D's own id keeps meaning "a D whose target is
    /// not known"). On: hook E (Groups.cs reads the raw sets and projects pseudo ids to their nodes, 6ef3079f) is in, merged
    /// earlier, which was to turn this on and did not; this is that step. IL2NATIVE_DELEGATE_PSEUDO=0
    /// turns it off (D's own id at every creation, as before).</summary>
    public static bool DelegatePseudoOn => s_delegatePseudo;
    static readonly bool s_delegatePseudo = Environment.GetEnvironmentVariable("IL2NATIVE_DELEGATE_PSEUDO") != "0";
    /// <summary>The most pseudo-types of one delegate type one set holds; past it, the set holds D (any target).</summary>
    internal const int PerDelegateCap = 32;

    // the pseudo-types of this solve: (D's id, the target's id or -1), by pseudo id - _pseudoBase; first creation order
    int _pseudoBase = int.MaxValue;
    readonly List<(int D, int T)> _pseudo = [];
    readonly Dictionary<(int D, int T), int> _pseudoIds = new();
    readonly Dictionary<IdSet, IdSet> _realOf = new();
    IReadOnlyList<(int Pseudo, TypeDesc Delegate, TypeDesc? Target)>? _pseudoList;

    /// <summary>The pseudo-types of the program's delegates: (pseudo id, delegate type D, target type or null for a delegate
    /// with no target), sorted by (D's id, the target's id; none first). Ids come after the constructed types' ids, in the
    /// order of the solve's first creation of each (the same on every run). Empty when the type sets make none.</summary>
    public IReadOnlyList<(int Pseudo, TypeDesc Delegate, TypeDesc? Target)> DelegatePseudoTypes =>
        _pseudoList ??= _pseudo.Select((p, i) => (Pseudo: _pseudoBase + i, p.D, p.T)).OrderBy(x => x.D).ThenBy(x => x.T)
            .Select(x => (x.Pseudo, _all![x.D], x.T < 0 ? null : _all[x.T])).ToArray();

    /// <summary>The delegate type of a pseudo-type id; null for an ordinary type id.</summary>
    public TypeDesc? DelegateOfPseudo(int id) => IsPseudo(id) ? _all![_pseudo[id - _pseudoBase].D] : null;

    /// <summary>The target type of a pseudo-type id (null: a delegate with no target, or not a pseudo-type id).</summary>
    public TypeDesc? TargetOfPseudo(int id) => IsPseudo(id) && _pseudo[id - _pseudoBase].T is int t and >= 0 ? _all![t] : null;

    // ------------------------------------------------------------------ the calls TypeSets.cs makes

    /// <summary>A solve starts: a new table of pseudo-types past the constructed types (type mode only).</summary>
    void PseudoBegin()
    {
        if (_tokMode) return;
        _pseudo.Clear(); _pseudoIds.Clear(); _realOf.Clear(); _pseudoList = null;
        _pseudoBase = DelegatePseudoOn ? _all!.Length : int.MaxValue;
    }

    bool IsPseudo(int id) => id >= _pseudoBase && id - _pseudoBase < _pseudo.Count && !_tokMode;

    /// <summary>The id a set member stands for as a type: a pseudo-type's D, else itself.</summary>
    int PseudoD(int id) => id < _pseudoBase || _tokMode ? id : _pseudo[id - _pseudoBase].D;

    /// <summary>A set holds pseudo-types (they sort last).</summary>
    bool HasPseudo(IdSet s) => s.Count > 0 && s.Items[^1] >= _pseudoBase && !_tokMode;

    /// <summary>The set every reader but the groups' hook E sees: each pseudo-type as its delegate type.</summary>
    IdSet Real(IdSet s)
    {
        if (!HasPseudo(s)) return s;
        if (_realOf.TryGet(s, out var r)) return r;
        var ids = new List<int>(s.Count);
        foreach (int i in s.Items) ids.Add(PseudoD(i));
        return _realOf.Put(s, Pool.Of(ids)); // (a function of the set: in a job its own entry, JobLayer)
    }

    IdSet? Real(IdSet? s) => s is { } x ? Real(x) : null;

    /// <summary>The method results as the readers see them (ExactTypes, ExactTypesById, the targets).</summary>
    IdSet?[] RealAll(IdSet?[] values)
    {
        if (_pseudo.Count == 0) return values;
        for (int i = 0; i < values.Length; i++) if (values[i] is { } x && HasPseudo(x)) values[i] = Real(x);
        return values;
    }

    /// <summary>The size the cap is checked against: the set's types, pseudo-types as their delegate types.</summary>
    int CapCount(IdSet u) => HasPseudo(u) ? Real(u).Count : u.Count;

    /// <summary>A union with pseudo-types made canonical: no (D, t) beside D, at most PerDelegateCap of one D (else D).</summary>
    IdSet NormalizePseudo(IdSet u)
    {
        if (!HasPseudo(u)) return u;
        var items = u.Items;
        int firstPseudo = items.Length;
        while (firstPseudo > 0 && items[firstPseudo - 1] >= _pseudoBase) firstPseudo--;
        Dictionary<int, int>? perD = null;
        for (int k = firstPseudo; k < items.Length; k++) { int d = PseudoD(items[k]); perD ??= new(); perD[d] = perD.TryGetValue(d, out int c) ? c + 1 : 1; }
        bool drop = false;
        var real = items[..firstPseudo];
        foreach (var (d, c) in perD!) if (c > PerDelegateCap || real.BinarySearch(d) >= 0) { drop = true; break; }
        if (!drop) return u;
        var keep = new List<int>(items.Length);
        foreach (int i in real) keep.Add(i);
        foreach (var (d, c) in perD) if (c > PerDelegateCap && real.BinarySearch(d) < 0) keep.Add(d);
        for (int k = firstPseudo; k < items.Length; k++) { int d = PseudoD(items[k]); if (perD[d] <= PerDelegateCap && real.BinarySearch(d) < 0) keep.Add(items[k]); }
        return Pool.Of(keep);
    }

    /// <summary>The value of `newobj D(target, ldftn f)` (or ldvirtftn) when its target's set is exact: the pseudo-types (D, t)
    /// for each type of the target ((D, none) for a null target). Null: not such a creation, the target unknown, the
    /// pseudo-types off: the caller's Exact(D), as before.</summary>
    IdSet? DelegateCreated(FNode n, Func<FNode, IdSet?> of)
    {
        if (_pseudoBase == int.MaxValue || _tokMode || n.Op != Opc.NewObj || n.X is not MethodDesc ctor || !ctor.OwningType.IsDelegate) return null;
        if (ctor.Signature.Length != 2 || n.ArgCount != 2 || n.A[1].Op is not (Opc.LdFtn or Opc.LdVirtFtn)) return null;
        if (Exact(ctor.OwningType) is not { } de || de.Count != 1) return null;
        int d = de.Items[0];
        if (n.A[0].Op == Opc.LdNull) return Pool.Of(PseudoId(d, -1));
        if (n.A[0].Kind != VK.Ref || of(n.A[0]) is not { } targets) return null;
        var t = Real(targets);
        if (t.IsEmpty) return Pool.Of(PseudoId(d, -1));
        if (t.Count > PerDelegateCap) return null;
        var ids = new List<int>(t.Count);
        foreach (int x in t.Items) ids.Add(PseudoId(d, x));
        return Pool.Of(ids);
    }

    /// <summary>The value of a direct call of Delegate.Combine, Remove or RemoveAll (two delegates) refined by its operands: the
    /// result is one of them, or a new delegate of the first's type whose target is the first's first delegate's and whose list
    /// holds theirs, so each delegate type d of today's value v takes the operands' entries for d (their pseudo-types, or d).
    /// The projection is v itself. Null v (Top), an operand unknown, not such a call, or no pseudo-types: v.</summary>
    IdSet? DelegateCombined(MethodDesc cm, FNode n, Func<FNode, IdSet?> of, IdSet? v)
    {
        if (v is not { } vs || _pseudo.Count == 0 || _tokMode || !cm.Signature.IsStatic || cm.Signature.Length != 2 || n.ArgCount != 2) return v;
        if (cm.GetName() is not ("Combine" or "Remove" or "RemoveAll") || cm.OwningType is not MetadataType ot || ot.GetName() != "Delegate" || ot.GetNamespace() != "System") return v;
        if (of(n.A[0]) is not { } a || of(n.A[1]) is not { } b) return v;
        var ops = Pool.Join(a, b);
        if (!HasPseudo(ops)) return v;
        var keep = new List<int>(vs.Count + ops.Count);
        foreach (int d in vs.Items)
        {
            if (d >= _pseudoBase) { keep.Add(d); continue; }
            bool any = false;
            foreach (int x in ops.Items) if (PseudoD(x) == d) { keep.Add(x); any = true; }
            if (!any) keep.Add(d);
        }
        return NormalizePseudo(Pool.Of(keep));
    }

    /// <summary>(WriteAddr) the join of two address sets: key ids, not types, so no pseudo-types to project; the type sets'
    /// cap as before.</summary>
    IdSet? JoinKeys(IdSet? a, IdSet? b)
    {
        if (a is not { } x || b is not { } y) return null;
        var u = Pool.Join(x, y);
        if (u.Count > (_tokMode ? s_tokCap : s_cap)) { _capped = true; return null; }
        return u;
    }

    int PseudoId(int d, int t)
    {
        if (_pseudoIds.TryGetValue((d, t), out int id)) return id;
        if (InRoundEval) throw new SerialOnly();
        id = _pseudoBase + _pseudo.Count;
        _pseudo.Add((d, t));
        _pseudoIds[(d, t)] = id;
        _pseudoList = null;
        return id;
    }

    /// <summary>(TypeSetsDump) a member of a set by its stable name: a pseudo-type as "D @ target".</summary>
    string PseudoName(int i) => IsPseudo(i)
        ? StableKey.Of(_all![_pseudo[i - _pseudoBase].D]) + " @ " + (_pseudo[i - _pseudoBase].T is int t and >= 0 ? StableKey.Of(_all[t]) : "none")
        : i >= 0 && i < _all!.Length ? StableKey.Of(_all![i]) : "#" + i;
}
