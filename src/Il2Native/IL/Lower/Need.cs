#nullable enable
using System.Collections.Generic;
using System.Linq;
using Internal.TypeSystem;

namespace Il2Native.IL.Lower;

/// <summary>The one record of what lowering asks for that the IR's summaries do not show: a type made (Constructed) and a
/// method imported late, each with every method being lowered when it was asked (null: asked by generated code, with no
/// method). The worklist ties a seed to its requesters (it counts while one is reached); the thread escape analysis reads
/// the late requests too, so a late-imported function's statics are seen by the threads that reach its requesters.</summary>
internal sealed class NeedLog
{
    readonly object _lock = new();
    readonly Dictionary<TypeDesc, HashSet<MethodDesc?>> _types = new();
    readonly Dictionary<MethodDesc, HashSet<MethodDesc?>> _methods = new();

    public void Type(TypeDesc t, MethodDesc? by) { lock (_lock) { if (!_types.TryGetValue(t, out var s)) _types[t] = s = []; s.Add(by); } }
    public void Method(MethodDesc m, MethodDesc? by) { lock (_lock) { if (!_methods.TryGetValue(m, out var s)) _methods[m] = s = []; s.Add(by); } }

    /// <summary>Who asked: null when some request came from no method (the seed then always counts).</summary>
    public MethodDesc[]? TypeRequesters(TypeDesc t) => Of(_types, t);
    public MethodDesc[]? MethodRequesters(MethodDesc m) => Of(_methods, m);

    static MethodDesc[]? Of<K>(Dictionary<K, HashSet<MethodDesc?>> d, K k) where K : notnull
    {
        lock (d) { if (!d.TryGetValue(k, out var s) || s.Contains(null)) return null; return s.Select(x => x!).ToArray(); }
    }

    /// <summary>The methods lowering imported late (the thread escape analysis counts them reached by their requesters' threads).</summary>
    public IEnumerable<MethodDesc> LateMethods() { lock (_methods) return _methods.Keys.ToArray(); }
}
