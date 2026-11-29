#nullable enable
using System.Collections.Generic;
using Internal.TypeSystem;

namespace Il2Wasm.IL.Memory;

/// <summary>Which constructed types a dispatch slot can resolve on, without trying every (type, slot) pair: the reach
/// phase's dispatch (Solver.Dispatch) and lowering's (IlCompiler.ResolveDispatch) visited each pair of the program's
/// constructed types and called slots once, keeping every pair in a set. That is quadratic in time and memory: the
/// compiler's own program (thousands of each) filled 12 GB before its reach ended. A slot resolves on a type only when
/// the type can be cast to the slot's owner (IlCompiler.Implementation's first test), and for a type that is not an
/// array that needs the owner's definition among the definitions of the type, its bases and its interfaces (variance
/// keeps the definition). So each type is listed under those definitions, arrays under all, and a slot visits only
/// its owner's list, in the order the types were constructed: the same pairs that can resolve, in the same order, so
/// the same methods are reached in the same order. Each slot keeps how far into the constructed list it has been
/// visited (the set of visited pairs, which the lists only ever grow from the end).</summary>
public sealed class DispatchIndex
{
    readonly IReadOnlyList<TypeDesc> _types;
    int _synced;
    readonly Dictionary<TypeDesc, List<int>> _byDefinition = new();
    readonly List<int> _arrays = [];
    readonly Dictionary<MethodDesc, int> _visited = new();
    readonly HashSet<TypeDesc> _scratch = [];

    /// <summary>An index over a list of constructed types that only grows at its end.</summary>
    public DispatchIndex(IReadOnlyList<TypeDesc> types) { _types = types; }

    void Sync()
    {
        for (; _synced < _types.Count; _synced++)
        {
            var x = _types[_synced];
            if (x.IsArray) { _arrays.Add(_synced); continue; }
            _scratch.Clear();
            for (var b = x; b != null; b = b.BaseType)
            {
                _scratch.Add(b.GetTypeDefinition());
                foreach (var i in b.RuntimeInterfaces) _scratch.Add(i.GetTypeDefinition());
            }
            foreach (var d in _scratch)
            {
                if (!_byDefinition.TryGetValue(d, out var l)) _byDefinition[d] = l = [];
                l.Add(_synced);
            }
        }
    }

    /// <summary>The types the slot has not been visited with yet, among the first <paramref name="count"/>, that it
    /// can resolve on (a superset: those castable to its owner), in constructed order; they count as visited.</summary>
    public IEnumerable<TypeDesc> Unvisited(MethodDesc slot, int count)
    {
        Sync();
        _visited.TryGetValue(slot, out int from);
        if (from >= count) yield break;
        _visited[slot] = count;
        _byDefinition.TryGetValue(slot.OwningType.GetTypeDefinition(), out var listed);
        int a = listed == null ? 0 : Start(listed, from), b = Start(_arrays, from);
        while (true)
        {
            int ia = listed != null && a < listed.Count && listed[a] < count ? listed[a] : int.MaxValue;
            int ib = b < _arrays.Count && _arrays[b] < count ? _arrays[b] : int.MaxValue;
            if (ia == int.MaxValue && ib == int.MaxValue) yield break;
            if (ia < ib) { a++; yield return _types[ia]; }
            else { b++; yield return _types[ib]; }
        }
    }

    /// <summary>Every type of the first <paramref name="count"/> the slot can resolve on (a superset), in constructed
    /// order, visited or not.</summary>
    public IEnumerable<TypeDesc> All(MethodDesc slot, int count)
    {
        Sync();
        _byDefinition.TryGetValue(slot.OwningType.GetTypeDefinition(), out var listed);
        int a = 0, b = 0;
        while (true)
        {
            int ia = listed != null && a < listed.Count && listed[a] < count ? listed[a] : int.MaxValue;
            int ib = b < _arrays.Count && _arrays[b] < count ? _arrays[b] : int.MaxValue;
            if (ia == int.MaxValue && ib == int.MaxValue) yield break;
            if (ia < ib) { a++; yield return _types[ia]; }
            else { b++; yield return _types[ib]; }
        }
    }

    static int Start(List<int> l, int from)
    {
        int lo = 0, hi = l.Count;
        while (lo < hi) { int mid = (lo + hi) >> 1; if (l[mid] < from) lo = mid + 1; else hi = mid; }
        return lo;
    }
}
