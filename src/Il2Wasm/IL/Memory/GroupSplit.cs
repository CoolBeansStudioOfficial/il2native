#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using Internal.TypeSystem;

namespace Il2Wasm.IL.Memory;

/// <summary>The split check (docs/design/SHIFT-5.md 3.4): do the type system's types (side A) and the compile's working types
/// (side B) sit in different cycle-capable components? Only then can the working objects be freed as a group of their own when
/// the compiler lets them go: a store from side B into side A is then a counted reference (Plain, no arena merge), and side B's
/// own cycles are a component whose last outside reference is the holder's.
/// <para>Switches: IL2WASM_GROUPS_SPLIT=1 reports on stderr; =strict also exits 3 when the sides share a component.
/// IL2WASM_GROUPS_SPLIT_SIDES="A names;B names" (comma-separated names; a type is on a side when its stable key contains a
/// name followed by the end, a generic arity, an instantiation or a nested type; a name ending in '.' takes a whole namespace) overrides the default sides of 2.6.</para>
/// <para>On failure it names, for each shared component: its size and the side types in it; the closing hubs (why the
/// component is cycle-capable, from <see cref="GroupFacts"/>); the shortest chain of keys from side A to side B and back
/// (each key with its set: exact, wide or Top, and why it is Top under IL2WASM_TYPESETS_TOPROOTS=1, and whether reflection can
/// set it); the delegate types in it with their pseudo targets (hook E unions the components of a delegate type's nodes, which can
/// undo the split); and every key a side-A type holds whose set is Top or wide and admits a side-B type (the edges typed edges
/// remove), with its cause. A delegate pseudo-type id in a set is read as its delegate type. Reads only GroupFacts and the solved type sets, so it costs nothing when the switch is off, and it
/// changes no fact: the module is the same with or without it.</para></summary>
public static class GroupSplit
{
    static readonly string? s_mode = Environment.GetEnvironmentVariable("IL2WASM_GROUPS_SPLIT") is { Length: > 0 } m ? m : null;
    static int s_solves;

    /// <summary>The type-system side and the work side of SHIFT-5.md 2.6.</summary>
    public const string DefaultSides =
        "]Internal.TypeSystem.Ecma.EcmaModule,]Internal.TypeSystem.Ecma.EcmaType,]Internal.TypeSystem.Ecma.EcmaMethod,]Internal.TypeSystem.Ecma.EcmaField,"
        + "]Il2Wasm.IL.Types.IlContext,]System.Reflection.Metadata.MetadataReader,]System.Reflection.PortableExecutable.PEReader"
        + ";]Il2Wasm.IL.Ir.Body,]Il2Wasm.IL.Ir.Node,]Il2Wasm.IL.Lower.IlCompiler,]Il2Wasm.IL.Lower.FunctionLowering,]Il2Wasm.IL.Memory.Analyzer,]Il2Wasm.IL.Memory.ProgramSolution";

    /// <summary>Most lines of a list in the report (types of a side in a component, keys, closing hubs).</summary>
    const int ListCap = 12;

    /// <summary>Called once after the components (Groups.cs, hook D). A no-op unless IL2WASM_GROUPS_SPLIT is set.</summary>
    public static void Check(ProgramSolution s, GroupFacts g)
    {
        if (s_mode == null) return;
        string spec = Environment.GetEnvironmentVariable("IL2WASM_GROUPS_SPLIT_SIDES") is { Length: > 0 } e ? e : DefaultSides;
        var r = Analyze(s, g, spec);
        // (hook D runs at every solve with type sets, once per round: each report says which)
        int n = System.Threading.Interlocked.Increment(ref s_solves);
        Console.Error.Write($"groups-split: solve {n}\n" + r.Text);
        if (!r.Split && s_mode == "strict") Environment.Exit(3);
    }

    /// <summary>The check's answer: split or not, the side sizes, the shared group numbers, the keys that join the sides (on a
    /// chain from one side to the other, or held by side A as Top or wide), and the report's text.</summary>
    public sealed record Result(bool Split, int SideA, int SideB, IReadOnlyList<int> Shared, IReadOnlyList<string> JoinKeys, IReadOnlyList<string> WideKeys, string Text);

    /// <summary>The check on the solution's groups for the given sides ("A names;B names").</summary>
    public static Result Analyze(ProgramSolution s, GroupFacts g, string sides)
    {
        var parts = sides.Split(';');
        if (parts.Length != 2)
            return new Result(false, 0, 0, [], [], [], "groups-split: IL2WASM_GROUPS_SPLIT_SIDES needs two sides separated by ';'\n");
        var all = s.SplitTypes();
        var keys = new string[all.Length];
        for (int i = 0; i < all.Length; i++) keys[i] = StableKey.Of(all[i]);
        List<int> Side(string names)
        {
            var ns = names.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            return Enumerable.Range(0, all.Length).Where(i => ns.Any(x => NameMatches(keys[i], x))).OrderBy(i => keys[i], StringComparer.Ordinal).ToList();
        }
        var a = Side(parts[0]); var b = Side(parts[1]);
        var inA = new HashSet<int>(a); var inB = new HashSet<int>(b);
        var compsA = a.GroupBy(i => g.SccOf(all[i])).ToDictionary(x => x.Key, x => x.ToList());
        var compsB = b.GroupBy(i => g.SccOf(all[i])).ToDictionary(x => x.Key, x => x.ToList());
        var shared = compsA.Keys.Where(c => c > 0 && compsB.ContainsKey(c)).OrderBy(c => c).ToList();
        string Comps(Dictionary<int, List<int>> cs) => cs.Count == 0 ? "none" : string.Join(", ", cs.OrderBy(x => x.Key).Select(x => (x.Key == 0 ? "acyclic" : "#" + x.Key) + " (" + x.Value.Count + ")"));
        var sb = new StringBuilder();
        var joinKeys = new SortedSet<string>(StringComparer.Ordinal);
        var edges = new EdgeReader(s, all);
        if (a.Count == 0 || b.Count == 0)
            sb.Append($"groups-split: note: side {(a.Count == 0 ? "A" : "B")} matches no constructed type (sides: {sides})\n");
        if (shared.Count == 0)
            sb.Append($"groups-split: ok: side A ({a.Count} types) in {Comps(compsA)}; side B ({b.Count} types) in {Comps(compsB)}\n");
        else
        {
            sb.Append($"groups-split: FAIL: {shared.Count} component(s) hold both sides: side A ({a.Count} types) in {Comps(compsA)}; side B ({b.Count} types) in {Comps(compsB)}\n");
            foreach (int c in shared)
            {
                var members = Enumerable.Range(0, all.Length).Where(i => g.SccOf(all[i]) == c).ToList();
                var inC = new HashSet<int>(members);
                sb.Append($"  #{c}: {members.Count} types; A {List(compsA[c].Select(i => keys[i]))}; B {List(compsB[c].Select(i => keys[i]))}\n");
                // (why the component is cycle-capable: its closing hubs, as the groups found them)
                var closing = ClosingHubs(g, c);
                if (closing != null)
                {
                    sb.Append($"  #{c}: {closing.Count} closing hubs by why: {string.Join(", ", closing.GroupBy(h => WhyClass(h.Why)).OrderByDescending(x => x.Count()).ThenBy(x => x.Key, StringComparer.Ordinal).Select(x => x.Key + " " + x.Count()))}\n");
                    foreach (var h in closing.OrderBy(h => h.Hub, StringComparer.Ordinal).Take(ListCap)) sb.Append($"    closing {h.Hub}: {h.Why} ({h.Proven}/{h.Stores} stores proven)\n");
                    if (closing.Count > ListCap) sb.Append($"    ... {closing.Count - ListCap} more\n");
                }
                // (the delegate types in it: hook E unions every capable component that holds a delegate type's node or one of its
                // pseudo nodes, so a delegate whose targets are on both sides joins them; SHIFT-5.md 8)
                var pseudo = s.DelegatePseudoTypes;
                var delegates = members.Where(i => all[i].IsDelegate).ToList();
                if (delegates.Count > 0)
                {
                    string Targets(int d) { var ts = pseudo.Where(p => p.Delegate == all[d]).Select(p => p.Target is { } t ? StableKey.Of(t) : "no target").OrderBy(x => x, StringComparer.Ordinal).ToList(); return ts.Count == 0 ? "" : $" (pseudo targets: {List(ts, 4)})"; }
                    sb.Append($"  #{c}: {delegates.Count} delegate types: {List(delegates.Select(d => keys[d] + Targets(d)))}\n");
                }
                // (the edges that join the sides: the shortest chain of keys from A to B and from B to A inside the component)
                foreach (var (from, to, dir) in new[] { (compsA[c], inB, "A -> B"), (compsB[c], inA, "B -> A") })
                {
                    var path = edges.Path(from, to, inC);
                    if (path == null) { sb.Append($"  #{c}: {dir}: no chain of keys inside the component (the component is joined through a hub the type sets do not show)\n"); continue; }
                    sb.Append($"  #{c}: {dir}: {keys[path[0].From]}");
                    foreach (var e in path) { sb.Append($"\n      --[{e.Label}: {edges.Describe(e)}]--> {keys[e.To]}"); joinKeys.Add(e.Label); }
                    sb.Append('\n');
                }
            }
        }
        // (the keys typed edges remove: a side-A type's key whose set is Top or wide and admits a side-B type)
        var wide = new List<string>();
        if (b.Count > 0)
            foreach (int t in a)
                foreach (var e in edges.Of(t).Where(e => e.Exact == null && e.Targets.Any(inB.Contains)).GroupBy(e => e.Label).Select(x => x.First()))
                    wide.Add($"{keys[t]} {e.Label}: {edges.Describe(e)}, admits {e.Targets.Count(inB.Contains)} side-B types ({List(e.Targets.Where(inB.Contains).Select(i => keys[i]).OrderBy(k => k, StringComparer.Ordinal), 3)})");
        if (wide.Count > 0)
        {
            sb.Append($"groups-split: {wide.Count} keys of side A are Top or wide and admit side B:\n");
            foreach (var w in wide.Take(ListCap * 4)) sb.Append("  ").Append(w).Append('\n');
            if (wide.Count > ListCap * 4) sb.Append($"  ... {wide.Count - ListCap * 4} more\n");
        }
        return new Result(shared.Count == 0, a.Count, b.Count, shared, [.. joinKeys], wide, sb.ToString());
    }

    /// <summary>A side name matches a stable key where the key contains it and the next character ends the type's name (the end,
    /// a generic arity, an instantiation, a nested type): "]P.Node" names P.Node and P.Node`1 and P.Node+Kind, not P.NodeList;
    /// "]P." names every type of namespace P.</summary>
    public static bool NameMatches(string key, string name)
    {
        // (a name ending in '.' is a namespace: every type in it and below)
        if (name.EndsWith('.')) return key.Contains(name, StringComparison.Ordinal);
        for (int at = key.IndexOf(name, StringComparison.Ordinal); at >= 0; at = key.IndexOf(name, at + 1, StringComparison.Ordinal))
        {
            int end = at + name.Length;
            if (end == key.Length || key[end] is '`' or '<' or '+' or '/' or '[' or ' ' or ',' or '>') return true;
        }
        return false;
    }

    static string List(IEnumerable<string> xs, int cap = 8)
    {
        var l = xs.Take(cap + 1).ToList();
        return string.Join(", ", l.Take(cap)) + (l.Count > cap ? ", ..." : "");
    }

    static string WhyClass(string? why) => why == null ? "?" : why.StartsWith("an unproven store") ? "unproven store" : why.StartsWith("a struct stored") ? "struct through an address" : why.StartsWith("a block move") ? "block move" : why;

    /// <summary>The closing hubs of group c, as GroupFacts keeps them (shift 2's accessor; null until it exists).</summary>
    static List<(string Hub, string? Why, int Proven, int Stores)>? ClosingHubs(GroupFacts g, int c) => null;

    /// <summary>One edge of the type graph as the type sets give it: a type's key and the types its set (filtered by the slot's
    /// declared type) admits.</summary>
    internal sealed record Edge(int From, string Label, MemKey Key, FieldDesc? Field, IdSet? Exact, WideSet? Wide, int[] Targets, int To = -1);

    /// <summary>The type graph's edges for the report: per constructed type its counted slots (instance reference fields up the
    /// base chain, a struct's references inside them, an array's elements, a box's contents), each with the key the groups read
    /// (the holder key of an init-pattern field, joined with its wild key; a delegate's target set) and its targets.</summary>
    sealed class EdgeReader(ProgramSolution s, TypeDesc[] all)
    {
        readonly Dictionary<int, List<Edge>> _of = new();

        public List<Edge> Of(int t)
        {
            if (_of.TryGetValue(t, out var r)) return r;
            r = [];
            _of[t] = r;
            var type = all[t];
            if (s.IsImmortalType(type)) return r;
            if (type is ArrayType at)
            {
                var e = at.ElementType;
                if (!Counted(e)) return r;
                if (Il2Wasm.IL.Ir.Kinds.IsStruct(e)) StructEdges(t, e, "elements of " + StableKey.Of(at), r, 0);
                else r.Add(Make(t, "elements of " + StableKey.Of(at), MemKey.Elem(e), null, s.HoldsTyped(MemKey.Elem(e)), e));
                return r;
            }
            if (type.IsValueType) { if (Counted(type)) StructEdges(t, type, "box of " + StableKey.Of(type), r, 0); return r; }
            for (var b = type; b != null; b = b.BaseType)
                foreach (var f in b.GetFields())
                {
                    if (f.IsStatic || f.IsLiteral || !Counted(f.FieldType)) continue;
                    if (Il2Wasm.IL.Ir.Kinds.IsStruct(f.FieldType)) { StructEdges(t, f.FieldType, StableKey.Of(f), r, 0); continue; }
                    if (type.IsDelegate && f.GetName() == "_target" && s.DelegateTargetSet(type) is { } dts)
                    { r.Add(Make(t, "delegate target of " + StableKey.Of(type), new MemKey(KeyKind.Field, f), f, (dts, null), f.FieldType)); continue; }
                    if (s.InitPatternField(f))
                    {
                        var hk = ProgramSolution.HolderKey(f, t);
                        var (hx, hw) = s.HoldsTyped(hk);
                        var (wx, ww) = s.HoldsTyped(ProgramSolution.HolderKey(f, int.MaxValue));
                        (IdSet?, WideSet?) joined = hx is { } x1 && wx is { } x2 ? (s.Pool.Join(x1, x2), null) : (null, hw ?? ww);
                        r.Add(Make(t, StableKey.Of(f) + "@" + StableKey.Of(type), hk, f, joined, f.FieldType));
                        continue;
                    }
                    var k = new MemKey(KeyKind.Field, f);
                    r.Add(Make(t, StableKey.Of(f), k, f, s.HoldsTyped(k), f.FieldType));
                }
            return r;
        }

        void StructEdges(int t, TypeDesc st, string via, List<Edge> r, int depth)
        {
            if (depth > 8) return;
            foreach (var f in st.GetFields())
            {
                if (f.IsStatic || f.IsLiteral || !Il2Wasm.IL.Ir.Kinds.Counted(f.FieldType)) continue;
                if (Il2Wasm.IL.Ir.Kinds.IsStruct(f.FieldType)) { StructEdges(t, f.FieldType, via + "." + f.GetName(), r, depth + 1); continue; }
                var k = MemKey.Field(f) with { Target = f };
                r.Add(Make(t, via + "." + f.GetName(), k, f, s.HoldsTyped(k), f.FieldType));
            }
        }

        Edge Make(int from, string label, MemKey k, FieldDesc? f, (IdSet? Exact, WideSet? Wide) set, TypeDesc declared)
        {
            var cone = s.SplitCone(declared);
            int[] targets;
            if (set.Exact is { } ex) { var cs = new HashSet<int>(cone); targets = ex.Items.ToArray().Select(Project).Where(cs.Contains).Distinct().ToArray(); }
            else if (set.Wide is { } w) targets = s.ExpandWide(w, declared).Items.ToArray();
            else targets = cone;
            return new Edge(from, label, k, f, set.Exact, set.Wide, targets);
        }

        static bool Counted(TypeDesc t) => !t.IsGenericParameter && !t.ContainsSignatureVariables(true) && Il2Wasm.IL.Ir.Kinds.Counted(t);

        Dictionary<TypeDesc, int>? _index;

        /// <summary>A set's id as a type of the graph: a delegate pseudo-type (D, target) is read as D (SHIFT-5.md 8: every instance
        /// of D is in D's one component, hook E's union).</summary>
        int Project(int id)
        {
            if (id < all.Length) return id;
            if (s.DelegateOfPseudo(id) is not { } d) return -1;
            if (_index == null) { _index = new(all.Length); for (int i = 0; i < all.Length; i++) _index.TryAdd(all[i], i); }
            return _index.TryGetValue(d, out int di) ? di : -1;
        }

        /// <summary>The shortest chain of edges from a type of `from` to a type of `to`, through types of the component only.</summary>
        public List<Edge>? Path(List<int> from, HashSet<int> to, HashSet<int> component)
        {
            var prev = new Dictionary<int, Edge?>();
            var queue = new Queue<int>();
            foreach (int f in from) { prev[f] = null; queue.Enqueue(f); }
            while (queue.Count > 0)
            {
                int t = queue.Dequeue();
                if (to.Contains(t) && prev[t] != null)
                {
                    var path = new List<Edge>();
                    for (var e = prev[t]; e != null; e = prev[e.From]) path.Add(e);
                    path.Reverse();
                    return path;
                }
                foreach (var e in Of(t))
                    foreach (int u in e.Targets)
                        if (component.Contains(u) && !prev.ContainsKey(u)) { prev[u] = e with { To = u }; queue.Enqueue(u); }
            }
            return null;
        }

        /// <summary>A key's set in words: exact (n types), wide (its cone roots) or Top (with its cause where the diagnosis
        /// recorded one), and whether reflection can set the field.</summary>
        public string Describe(Edge e)
        {
            string set = e.Exact is { } x ? $"exact {x.Count} types"
                : e.Wide is { } w ? $"wide {w.Roots.Length} cones ({string.Join(", ", w.Roots.Select(i => StableKey.Of(all[i])))})"
                : "Top: " + (s.SplitTopCause(e.Key) ?? "set IL2WASM_TYPESETS_TOPROOTS=1 for the cause");
            if (e.Field != null && s.ReflectionSettable(e.Field)) set += "; reflection can set it";
            return set;
        }
    }
}

// What the split check reads of the solution (the constructed types, the cones, a Top key's recorded cause), kept here so that it
// reads the type sets' state without adding to it: no new variable is made for a key the solve never named.
public sealed partial class ProgramSolution
{
    /// <summary>The constructed types, indexed as the type sets' ids are.</summary>
    internal TypeDesc[] SplitTypes() { EnsureIndex(); return _all!; }

    /// <summary>The constructed types (ids) a static type admits; none for a generic parameter, a pointer or a byref.</summary>
    internal int[] SplitCone(TypeDesc t) => t.IsGenericParameter || t.IsPointer || t.IsByRef || t.IsFunctionPointer ? [] : ConeOf(t);

    /// <summary>Why a key's set is Top, under IL2WASM_TYPESETS_TOPROOTS=1: the root causes behind the key's variable (at most
    /// three, in a stable order); null when the diagnosis is off, the key is not Top, or the solve never named it.</summary>
    internal string? SplitTopCause(MemKey k)
    {
        if (_ts is not { } st || !st.Ids.TryGetValue(new Var(VarKind.Key, null, 0, k), out int id) || !_varTop.TryGetValue(id, out var c)) return null;
        var roots = new SortedSet<string>(StringComparer.Ordinal);
        var seen = new HashSet<Cause>();
        var work = new Stack<Cause>();
        work.Push(c);
        while (work.Count > 0 && seen.Count < 100_000)
        {
            var x = work.Pop();
            if (!seen.Add(x)) continue;
            if (x.From == null) roots.Add("[" + x.Kind + "] " + x.Desc);
            else foreach (var f in x.From) work.Push(f);
        }
        return roots.Count == 0 ? "a cycle of causes" : string.Join("; ", roots.Take(3)) + (roots.Count > 3 ? $"; +{roots.Count - 3} more" : "");
    }
}
