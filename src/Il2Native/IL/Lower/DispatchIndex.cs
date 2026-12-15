#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using Internal.TypeSystem;

namespace Il2Native.IL.Lower;

/// <summary>The constructed types that can implement a dispatch slot, without asking every (type, slot) pair: a type
/// can be cast to the slot's owner only when the owner's type definition is one of its base types' definitions or one
/// of its interfaces' (variance changes the instantiation, never the definition; a generic delegate is in its own base
/// chain). The pairs a slot is resolved over are then those of its owner's definition, in the order the types were
/// constructed, which is the order the full scan over every constructed type found them in (the rest answered "not
/// related" and no implementation). Arrays, pointers and the like, and slots owned by object or Nullable (which anything
/// can be cast to), are candidates of every slot; an array of the slots whose owner's definition is one of its own base types' or
/// interfaces' definitions. IL2NATIVE_VERIFY_DISPATCH=1 checks each answer against the full
/// scan.</summary>
public sealed class DispatchIndex
{
    /// <summary>A type's owner definitions (shared by the rounds of one compilation: a function of the type alone).</summary>
    public sealed class Defs
    {
        readonly Dictionary<TypeDesc, TypeDesc[]?> _of = new();
        readonly System.Collections.Concurrent.ConcurrentDictionary<(TypeDesc, TypeDesc), bool> _casts = new();

        /// <summary>a.CanCastTo(b), kept for the rounds of the compilation (a function of the two types).</summary>
        public bool CanCast(TypeDesc a, TypeDesc b)
        {
            var key = (a, b);
            if (_casts.TryGetValue(key, out var r)) return r;
            bool v = a.CanCastTo(b);
            _casts[key] = v;
            return v;
        }

        /// <summary>The definitions the type can be cast to, or null when the type is a candidate of every slot.</summary>
        public TypeDesc[]? Of(TypeDesc x)
        {
            TypeDesc[]? r;
            lock (_of)
            {
                if (_of.TryGetValue(x, out r)) return r;
            }
            r = Compute(x);
            lock (_of) _of[x] = r;
            return r;
        }

        /// <summary>An array's definitions: its base chain's and its interfaces' (IList`1, IEnumerable`1...), each by definition
        /// alone, since array covariance casts string[] to IList&lt;object&gt; (the owner is looked up by its definition), or null
        /// when it is a candidate of every slot (not an array).</summary>
        public TypeDesc[]? ArrayDefs(TypeDesc x)
        {
            if (x is not ArrayType) return null;
            lock (_arrays) if (_arrays.TryGetValue(x, out var r)) return r;
            var set = new HashSet<TypeDesc>();
            for (var c = x.BaseType; c != null; c = c.BaseType) set.Add(c.GetTypeDefinition());
            foreach (var i in x.RuntimeInterfaces) set.Add(i.GetTypeDefinition());
            var a = new TypeDesc[set.Count];
            set.CopyTo(a);
            lock (_arrays) _arrays[x] = a;
            return a;
        }
        readonly Dictionary<TypeDesc, TypeDesc[]> _arrays = new();

        static TypeDesc[]? Compute(TypeDesc x)
        {
            if (!x.IsDefType || x.IsArray || x.IsInterface) return null;
            var set = new HashSet<TypeDesc>();
            // (an owner without variance is matched by the very type, so that the instantiations of a generic interface are
            // not each other's candidates; one with variance by its definition)
            for (var c = x; c != null; c = c.BaseType) { set.Add(c); set.Add(c.GetTypeDefinition()); }
            foreach (var i in x.RuntimeInterfaces) { set.Add(i); set.Add(i.GetTypeDefinition()); }
            var r = new TypeDesc[set.Count];
            set.CopyTo(r);
            return r;
        }
    }

    readonly Defs _defs;
    readonly Dictionary<TypeDesc, List<int>> _byDef = new();
    /// <summary>The arrays by each definition they can be cast to (Defs.ArrayDefs).</summary>
    readonly Dictionary<TypeDesc, List<int>> _arraysByDef = new();
    readonly List<int> _always = [];
    int _synced;
    static readonly List<int> s_none = [];
    public static readonly bool Verify = Environment.GetEnvironmentVariable("IL2NATIVE_VERIFY_DISPATCH") == "1";

    public DispatchIndex(Defs defs) { _defs = defs; }

    void Sync(List<TypeDesc> constructed)
    {
        for (; _synced < constructed.Count; _synced++)
        {
            var ds = _defs.Of(constructed[_synced]);
            if (ds == null)
            {
                if (_defs.ArrayDefs(constructed[_synced]) is { } ads)
                    foreach (var d in ads)
                    {
                        if (!_arraysByDef.TryGetValue(d, out var al)) _arraysByDef[d] = al = [];
                        al.Add(_synced);
                    }
                else _always.Add(_synced);
                continue;
            }
            foreach (var d in ds)
            {
                if (!_byDef.TryGetValue(d, out var l)) _byDef[d] = l = [];
                l.Add(_synced);
            }
        }
    }

    static bool EverythingCasts(TypeDesc owner) => owner.IsObject || owner.IsNullable || !owner.IsDefType;

    /// <summary>The positions in <paramref name="constructed"/>, from <paramref name="from"/> up to (not including)
    /// <paramref name="to"/>, of the types that may be cast to the slot's owner, in order.</summary>
    public IEnumerable<int> Candidates(List<TypeDesc> constructed, TypeDesc owner, int from, int to)
    {
        if (!Verify) return EverythingCasts(owner) ? Find(constructed, owner, from, to) : Related(constructed, owner, from, to);
        var got = Related(constructed, owner, from, to).ToList();
        var set = new HashSet<int>(got);
        for (int i = from; i < to; i++)
            if (!set.Contains(i) && constructed[i].CanCastTo(owner))
                throw new InvalidOperationException($"dispatch index: {constructed[i]} casts to {owner} but is not a candidate of it");
        return got;
    }

    /// <summary><see cref="Candidates"/> over a list <see cref="Complete"/> indexed up to <paramref name="to"/> at least: the same positions in
    /// the same order (Related's per-owner list is the candidates Find gives that cast), made without writing anything, so that any number of
    /// threads may ask at once while nothing indexes more (the engine's slot processings of one batch, ME-R4.19).</summary>
    public List<int> Synced(List<TypeDesc> constructed, TypeDesc owner, int from, int to)
    {
        if (_synced < to) throw new InvalidOperationException("dispatch index: Synced over a list not indexed that far (Complete)");
        var r = new List<int>();
        bool all = EverythingCasts(owner);
        foreach (int i in Find(constructed, owner, from, to))
            if (all || _defs.CanCast(constructed[i], owner)) r.Add(i);
        if (Verify && !all)
        {
            var set = new HashSet<int>(r);
            for (int i = from; i < to; i++)
                if (!set.Contains(i) && constructed[i].CanCastTo(owner))
                    throw new InvalidOperationException($"dispatch index: {constructed[i]} casts to {owner} but is not a candidate of it");
        }
        return r;
    }

    /// <summary>Every type of the list indexed now: <see cref="CastsAmong"/> then only reads the index (a list that no longer grows, the solve's
    /// constructed types, asked from the lowering jobs at once).</summary>
    public void Complete(List<TypeDesc> constructed) => Sync(constructed);

    /// <summary>The positions of the types of a list <see cref="Complete"/> indexed in full that may be cast to the owner, in order: the same
    /// as <see cref="Candidates"/> over the whole list, made without writing anything (no per-owner memo), so that any number of threads may
    /// ask at once.</summary>
    public IEnumerable<int> CastsAmong(List<TypeDesc> constructed, TypeDesc owner)
    {
        if (_synced != constructed.Count) throw new InvalidOperationException("dispatch index: CastsAmong over a list not indexed in full (Complete)");
        foreach (int i in Find(constructed, owner, 0, constructed.Count))
            if (EverythingCasts(owner) || _defs.CanCast(constructed[i], owner)) yield return i;
    }

    sealed class OwnerList { public readonly List<int> Pos = []; public int Scanned; }
    readonly Dictionary<TypeDesc, OwnerList> _owners = new();

    /// <summary>The candidates that really cast to the owner, kept per owner (the slots of one owner share them, and a
    /// variant owner's definition has many instantiations that do not): each type is asked the cast once per owner.</summary>
    IEnumerable<int> Related(List<TypeDesc> constructed, TypeDesc owner, int from, int to)
    {
        if (!_owners.TryGetValue(owner, out var ol)) _owners[owner] = ol = new OwnerList();
        if (ol.Scanned < to)
        {
            foreach (int i in Find(constructed, owner, ol.Scanned, to)) if (_defs.CanCast(constructed[i], owner)) ol.Pos.Add(i);
            ol.Scanned = to;
        }
        for (int k = Lower(ol.Pos, from); k < ol.Pos.Count && ol.Pos[k] < to; k++) yield return ol.Pos[k];
    }

    IEnumerable<int> Find(List<TypeDesc> constructed, TypeDesc owner, int from, int to)
    {
        if (EverythingCasts(owner)) { for (int i = from; i < to; i++) yield return i; yield break; }
        Sync(constructed);
        var a = _byDef.GetValueOrDefault(owner.HasVariance ? owner.GetTypeDefinition() : owner) ?? s_none;
        var b = _always;
        var c = _arraysByDef.GetValueOrDefault(owner.GetTypeDefinition()) ?? s_none;
        int ia = Lower(a, from), ib = Lower(b, from), ic = Lower(c, from);
        for (; ; )
        {
            int va = ia < a.Count ? a[ia] : int.MaxValue, vb = ib < b.Count ? b[ib] : int.MaxValue, vc = ic < c.Count ? c[ic] : int.MaxValue;
            int v = Math.Min(va, Math.Min(vb, vc));
            if (v >= to) yield break;
            if (va == v) ia++; else if (vb == v) ib++; else ic++;
            yield return v;
        }
    }

    static int Lower(List<int> l, int v)
    {
        int lo = 0, hi = l.Count;
        while (lo < hi) { int mid = (lo + hi) >> 1; if (l[mid] < v) lo = mid + 1; else hi = mid; }
        return lo;
    }
}
