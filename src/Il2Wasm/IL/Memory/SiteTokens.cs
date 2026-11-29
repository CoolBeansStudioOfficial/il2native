#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using Il2Wasm.IL.Ir;
using Internal.TypeSystem;

namespace Il2Wasm.IL.Memory;

/// <summary>Allocation-site objects in the type sets (docs/MEMORY-IR.md 6.3), for the thread escape analysis of a threaded build.
/// The ordinary solve's sets hold constructed types; this solve runs the same flow with sets of tokens: a constructed type's
/// own index stands for the objects of that type the IR makes no site of (what a runtime function allocates, what generated
/// code allocates, what the solve cannot place: the "unknown token" of the type), and every allocation site of the IR
/// (NewObj, NewArr, Box, and a literal string by its value) has a token of its own, numbered from the number of
/// constructed types on, of the type it allocates. A value that came from one site holds that site's token; a set the
/// solve cannot see all the sources of is Top, read as the cone of its static type, which holds the unknown tokens and
/// every site token of the types it admits (so a read of it is as shared as the most shared of them). Everything else is the
/// ordinary solve: the same variables, the same flows, the same joins (the cap is larger, IL2WASM_SITE_TOKEN_CAP).
/// <para>The result is read by <see cref="ThreadEscape"/>: its closure runs over tokens, so that an object a worker reaches
/// shares its own site's token, not every object of its type (the main thread's strings, arrays and entities stay plain beside a
/// worker's error path and its own scenes). Sound by the ordinary solve's soundness: every flow it follows carries the tokens,
/// and what it does not follow is Top.</para>
/// <para>Bounded: more than IL2WASM_SITE_TOKEN_MAX sites (default 60000) and the solve is not made (the type-level analysis
/// answers). IL2WASM_NO_SITE_TOKENS=1: not made. IL2WASM_SITE_TOKENS_TRACE=1 reports it.</para></summary>
public sealed partial class ProgramSolution
{
    static readonly bool s_noSiteTokens = Environment.GetEnvironmentVariable("IL2WASM_NO_SITE_TOKENS") == "1";
    static readonly bool s_siteTrace = Environment.GetEnvironmentVariable("IL2WASM_SITE_TOKENS_TRACE") == "1";
    static readonly int s_tokenMax = int.TryParse(Environment.GetEnvironmentVariable("IL2WASM_SITE_TOKEN_MAX"), out int tm) ? tm : 60000;
    static readonly int s_tokCap = int.TryParse(Environment.GetEnvironmentVariable("IL2WASM_SITE_TOKEN_CAP"), out int tc) ? tc : 1024;

    /// <summary>The token solve is running, or a query is reading its sets (the ordinary state is swapped out).</summary>
    bool _tokMode;
    /// <summary>The site tokens were solved for this round's program.</summary>
    internal bool SiteTokensSolved { get; private set; }
    internal (long Ms, int Tokens, int Evaluations, int TopVars) SiteTokenTime;

    int _tokN;
    readonly List<int> _tokType = [];
    readonly Dictionary<(MethodDesc, int), int> _tokSite = new();
    readonly Dictionary<string, int> _literalTokens = new();
    List<int>?[]? _tokByType;
    readonly Dictionary<TypeDesc, int[]> _tokCones = new();
    TsStore? _tokStore;

    /// <summary>What a solve leaves: the sets of the variables and of the values, and the caches that depend on them.</summary>
    sealed class TsStore
    {
        public State? Ts;
        public Dictionary<MethodDesc, MethodTypes> MethodTypes = new();
        public Dictionary<int, AliasList> AliasesOf = new(), AliasesOfWrite = new();
        public Dictionary<long, bool> AliasById = new();
        public Dictionary<TypeDesc, IdSet?> ConeSets = new();
        public bool Solved;
    }

    void SwapStore(TsStore s)
    {
        (_ts, s.Ts) = (s.Ts, _ts);
        (_methodTypes, s.MethodTypes) = (s.MethodTypes, _methodTypes);
        (_aliasesOf, s.AliasesOf) = (s.AliasesOf, _aliasesOf);
        (_aliasesOfWrite, s.AliasesOfWrite) = (s.AliasesOfWrite, _aliasesOfWrite);
        (_aliasById, s.AliasById) = (s.AliasById, _aliasById);
        (_coneSets, s.ConeSets) = (s.ConeSets, _coneSets);
        (TypeSetsSolved, s.Solved) = (s.Solved, TypeSetsSolved);
    }

    /// <summary>Reads the token solve (its sets in place of the ordinary ones) while the scope lasts.</summary>
    readonly struct TokScope : IDisposable
    {
        readonly ProgramSolution _s;
        public TokScope(ProgramSolution s) { _s = s; s.SwapStore(s._tokStore!); s._tokMode = true; }
        public void Dispose() { _s._tokMode = false; _s.SwapStore(_s._tokStore!); }
    }

    /// <summary>The type an id of a set stands for: a constructed type's index, or a site token's (its allocation's type).</summary>
    TypeDesc TypeOfId(int i) => i < _all!.Length ? _all[i] : _all[_tokType[i - _tokN]];

    /// <summary>The ids a static type admits: its constructed types, and in the token solve their site tokens too.</summary>
    int[] ConeIds(TypeDesc t)
    {
        var cone = ConeOf(t);
        if (!_tokMode || _tokByType == null) return cone;
        if (_tokCones.TryGetValue(t, out var known)) return known;
        var all = new List<int>(cone);
        foreach (int i in cone) if (_tokByType[i] is { } l) all.AddRange(l);
        all.Sort();
        return _tokCones[t] = [.. all];
    }

    /// <summary>The site token of an allocation node, or null (a site no token was made for: the type's own).</summary>
    int? SiteToken(MethodDesc m, Node n) => _tokSite.TryGetValue((m, n.Id), out int t) ? t : null;

    int? LiteralToken(Node n) => n.X is string s && _literalTokens.TryGetValue(s, out int t) ? t : null;

    readonly List<string> _tokDesc = [];
    string? _tokWhere;

    int NewToken(int typeIndex)
    {
        int id = _tokN + _tokType.Count;
        _tokType.Add(typeIndex);
        if (s_siteTrace) _tokDesc.Add(_tokWhere ?? "");
        (_tokByType![typeIndex] ??= []).Add(id);
        return id;
    }

    /// <summary>A token for every allocation site of the held bodies, in the bodies' order (so the numbering is the same in every
    /// build). False when there are more than the bound.</summary>
    bool RegisterTokens()
    {
        _tokN = _all!.Length;
        _tokType.Clear(); _tokSite.Clear(); _literalTokens.Clear(); _tokCones.Clear();
        _tokByType = new List<int>?[_tokN];
        _allIndex ??= BuildAllIndex();
        int IndexOf(TypeDesc? t)
        {
            if (t == null) return -1;
            if (t.IsNullable) t = t.Instantiation[0];
            return _allIndex!.TryGetValue(t, out int x) ? x : -1;
        }
        int stringIndex = IndexOf(_all[0].Context.GetWellKnownType(WellKnownType.String));
        foreach (var m in Methods.Items)
        {
            if (HeldBody(m) is not { } body) continue;
            if (s_siteTrace) _tokWhere = m.ToString();
            foreach (var bl in body.Blocks)
                foreach (var n in bl.Code)
                {
                    int ti = -1;
                    switch (n.Op)
                    {
                        case Opc.NewArr: ti = IndexOf(n.Type); break;
                        case Opc.Box: ti = IndexOf(n.X as TypeDesc ?? n.Type); break;
                        case Opc.NewObj when n.X is MethodDesc ctor && _host.ConstructorTarget(ctor) == ctor: ti = IndexOf(ctor.OwningType); break;
                        // (a string the runtime allocates: each call of string.FastAllocateString is a site of its own, its result a fresh string)
                        case Opc.Call when !s_noStringSites && stringIndex >= 0 && IsFastAllocateString(n.X as MethodDesc): ti = stringIndex; break;
                        // (and where the runtime wraps its own fresh string: Take<string>(AllocString(n)), inlined or not)
                        case Opc.Call when !s_noStringSites && stringIndex >= 0 && IsTakeOfNewString(n): ti = stringIndex; break;
                        case Opc.LdStr when n.X is string lit && stringIndex >= 0:
                            if (!_literalTokens.ContainsKey(lit)) _literalTokens[lit] = NewToken(stringIndex);
                            continue;
                    }
                    if (ti < 0) continue;
                    _tokSite[(m, n.Id)] = NewToken(ti);
                    if (_tokType.Count > s_tokenMax) return false;
                }
        }
        return _tokType.Count <= s_tokenMax;
    }

    /// <summary>Rt.Take&lt;string&gt;(Rt.AllocString(n)): the runtime's fresh string (the only way a string is made from memory).</summary>
    internal static bool IsTakeOfNewString(Node n) =>
        n.Op == Opc.Call && n.X is MethodDesc { HasInstantiation: true } t && t.GetName() == "Take" && t.OwningType is MetadataType { } o && o.GetName() == "Rt" && o.GetNamespace() == "Il2Wasm.Runtime"
        && t.Instantiation[0].IsString && n.A.Length == 1;

    static readonly bool s_noStringSites = Environment.GetEnvironmentVariable("IL2WASM_NO_STRING_SITES") == "1";

    /// <summary>string.FastAllocateString(int): the one function the library's strings come from (Rt.AllocString, then Take): its
    /// result is a new string at each call. IL2WASM_NO_STRING_SITES=1: the result is Top, as before (every string token).</summary>
    internal static bool IsFastAllocateString(MethodDesc? m) =>
        m != null && m.GetName() == "FastAllocateString" && m.OwningType.IsString && m.Signature.IsStatic;

    Dictionary<TypeDesc, int> BuildAllIndex()
    {
        var d = new Dictionary<TypeDesc, int>();
        for (int i = 0; i < _all!.Length; i++) d[_all[i]] = i;
        return d;
    }

    /// <summary>The solve again with site tokens (after the ordinary one, in a threaded build; ThreadEscape reads it).</summary>
    internal void SolveSiteTokens(IReadOnlyCollection<MethodDesc> externalRoots)
    {
        SiteTokensSolved = false;
        if (s_noSiteTokens || !Threaded || !TypeSetsSolved || s_noTypeSets) return;
        var clock = Stopwatch.StartNew();
        EnsureIndex();
        if (!RegisterTokens())
        {
            if (s_siteTrace) Console.Error.WriteLine($"site tokens: more than {s_tokenMax} allocation sites: not made");
            _tokStore = null; _tokByType = null; _tokType.Clear(); _tokSite.Clear(); _literalTokens.Clear();
            return;
        }
        var normalTime = TypeSetsTime;
        var store = new TsStore();
        SwapStore(store);
        _tokMode = true;
        try { SolveTypeSetsOnce(externalRoots); }
        finally { _tokMode = false; }
        SwapStore(store);
        _tokStore = store;
        SiteTokenTime = (clock.ElapsedMilliseconds, _tokType.Count, TypeSetsTime.Evaluations, TypeSetsTime.TopVars);
        TypeSetsTime = normalTime;
        SiteTokensSolved = true;
        if (s_siteTrace) Console.Error.WriteLine($"site tokens: {_tokType.Count} allocation sites ({_literalTokens.Count} literals) over {_tokN} types, {SiteTokenTime.Ms} ms, {SiteTokenTime.Evaluations} evaluations, {SiteTokenTime.TopVars} unknown variables (the type sets: {normalTime.Ms} ms, {normalTime.Evaluations} evaluations, {normalTime.TopVars} unknown)");
    }

    // ---- what ThreadEscape asks

    /// <summary>The type a token (or constructed type's index) stands for.</summary>
    internal TypeDesc TokenType(int id) => TypeOfId(id);

    /// <summary>A token for a trace: the type, and where it is allocated.</summary>
    internal string TokenName(int id) => id < _tokN ? "unknown " + _all![id] : _tokType.Count > id - _tokN && _tokDesc.Count > id - _tokN ? _all![_tokType[id - _tokN]] + " at " + _tokDesc[id - _tokN] : "?";

    /// <summary>Is the id a site's token (not a constructed type's own)?</summary>
    internal bool IsSiteToken(int id) => id >= _tokN;

    /// <summary>Every id (a type's own and its sites') of the types a static type admits.</summary>
    internal int[] TokenCone(TypeDesc t)
    {
        if (_tokByType == null) return [];
        var cone = ConeOf(t);
        if (_tokCones.TryGetValue(t, out var known)) return known;
        var all = new List<int>(cone);
        foreach (int i in cone) if (_tokByType[i] is { } l) all.AddRange(l);
        all.Sort();
        return _tokCones[t] = [.. all];
    }

    /// <summary>The ids of one constructed type: its own and its sites'.</summary>
    internal IEnumerable<int> TokensOfType(int typeIndex)
    {
        yield return typeIndex;
        if (_tokByType?[typeIndex] is { } l) foreach (int t in l) yield return t;
    }

    internal int TypeIndexOf(TypeDesc t)
    {
        _allIndex ??= BuildAllIndex();
        return _allIndex.TryGetValue(t, out int x) ? x : -1;
    }

    /// <summary>The ids a node's value can hold in its method, once the token solve is done. False: no information (not solved,
    /// not a value the solve keeps); set null: unknown (read as the static type's cone).</summary>
    internal bool TryTokensOfNode(MethodDesc m, int id, out IdSet? set)
    {
        set = null;
        if (!SiteTokensSolved || _tokStore is not { } st || !st.MethodTypes.TryGetValue(m, out var mt) || id < 0 || id >= mt.Dense.Length || mt.Dense[id] == 0) return false;
        set = mt.Types[mt.Dense[id] - 1];
        return true;
    }

    /// <summary>What a field (a static) holds, as ids; null: unknown.</summary>
    internal IdSet? TokFieldHolds(FieldDesc f)
    {
        if (!SiteTokensSolved) return null;
        using var _ = new TokScope(this);
        return HoldsSet(FKey(f));
    }

    /// <summary>What the elements of arrays of this element type hold (the exact arrays' own key and the wider views of it).</summary>
    internal IdSet? TokElementsHoldExact(TypeDesc e)
    {
        if (!SiteTokensSolved) return null;
        using var _ = new TokScope(this);
        return ElementsHoldExactSet(e);
    }

    /// <summary>What the elements of any array of this element type may hold (every view of the key).</summary>
    internal IdSet? TokElementsHold(TypeDesc e)
    {
        if (!SiteTokensSolved) return null;
        using var _ = new TokScope(this);
        return HoldsSet(MemKey.Elem(e));
    }

    /// <summary>The site tokens of a type's definition (every constructed instance of it), for the report.</summary>
    internal (int Total, int[] Ids) SiteTokensOfDefinition(TypeDesc def)
    {
        var ids = new List<int>();
        if (_tokByType != null)
            for (int i = 0; i < _all!.Length; i++)
                if (_all[i].GetTypeDefinition() == def.GetTypeDefinition() && _tokByType[i] is { } l) ids.AddRange(l);
        return (ids.Count, [.. ids]);
    }
}
