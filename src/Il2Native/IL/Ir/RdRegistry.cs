#nullable enable
using System.Collections.Generic;

namespace Il2Native.IL.Ir;

/// <summary>The runtime-determined form of a type or method that a node of shared canonical code names (Node.I = index + 1): the node's own X is the
/// canonical form every pass and the planner see; lowering reads this one for the lookup (Lower/CanonicalLookups.cs). NativeAOT keeps the
/// runtime-determined forms in the lookups only, as here.</summary>
public static class RdRegistry
{
    static readonly List<object> s_items = [];
    static readonly Dictionary<object, int> s_index = new();

    public static int Add(object o)
    {
        lock (s_items)
        {
            if (s_index.TryGetValue(o, out int i)) return i;
            s_items.Add(o);
            return s_index[o] = s_items.Count;
        }
    }

    public static object? Get(long index) { lock (s_items) return index >= 1 && index <= s_items.Count ? s_items[(int)index - 1] : null; }
}
