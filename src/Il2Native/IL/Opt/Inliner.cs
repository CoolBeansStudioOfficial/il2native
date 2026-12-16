#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using Il2Native.IL.Ir;

namespace Il2Native.IL.Opt;

/// <summary>
/// Inlining (section 5) of small functions on the low stage's graph: property getters and setters, field accessors,
/// small arithmetic helpers, compiler-made thunks, wrappers. A callee is inlined only if no exception can leave it (it
/// throws nothing and calls only functions that cannot throw), so it is never on the stack at a throw and stack traces
/// (which come from real frames) are unchanged; a method marked AggressiveInlining is inlined although it can throw
/// (.NET leaves its frame out too). The call's block is split after the call; a copy of the callee's blocks goes in
/// between (its regions nested in the call's), its variables appended to the caller's, each read of a parameter the
/// callee never writes the call's operand itself, the others stored from it, the variables a read may find unwritten
/// set to zero first (as a call would), and each return a branch to the rest of the call's block, its value the call's.
/// Sizes are counted in nodes, as the WASM back end's instructions were (a node is about one instruction).
/// </summary>
public static class Inliner
{
    static int Env(string name, int dflt) => int.TryParse(Environment.GetEnvironmentVariable(name), out var v) ? v : dflt;
    static readonly int SmallBody = Env("IL2NATIVE_SMALL_BODY", 12);     // nodes of the inlined copy; inlined at every call site (12: a call costs more than that in the baseline tier; hello world 34 bytes smaller than at 7, at 16 it grows by 1.6 KB)
    static readonly bool s_inlineDebug = Environment.GetEnvironmentVariable("IL2NATIVE_INLINE_DEBUG") == "1";
    static readonly int s_tinyBody = Env("IL2NATIVE_TINY_BODY", 12); // a leaf in the second round, at every call site
    const int SingleCallerBody = 120; // a function with one call site and no other use is inlined up to this size
    const int SingleCallerCalling = 100; // the same for one that calls functions
    static readonly int HintedBody = Env("IL2NATIVE_HINTED_BODY", 24);    // a method marked AggressiveInlining, at every call site (24: the runtime's word reads at every site)
    static readonly int s_loopBody = Env("IL2NATIVE_LOOP_INLINE", 24);  // a straight-line body that calls nothing, at a call site inside a loop
    // A callee an exception can leave (it checks an index, calls what may throw): inlined too when asked for, and a
    // stack trace still shows its frame, from the table of inlined calls (LowModule.InlineScopes). An engine's baseline
    // tier runs the module as it is written, every call a call: what a short run over a great many functions gets.
    static readonly int s_throwBody = Env("IL2NATIVE_INLINE_THROWING", 0);         // at every call site (0: off, the default)
    static readonly int s_throwSingle = Env("IL2NATIVE_INLINE_THROWING_SINGLE", 60); // into its one caller
    static readonly int s_throwLoop = Env("IL2NATIVE_INLINE_THROWING_LOOP", 24);   // at a call site inside a loop
    static readonly int s_fastPath = Env("IL2NATIVE_FAST_PATH", 8); // the nodes of a fast path's test and value together (0: none)
    static readonly int s_fastPathCallers = Env("IL2NATIVE_FAST_PATH_CALLERS", 3);
    static readonly bool s_familyCallers = Environment.GetEnvironmentVariable("IL2NATIVE_FAMILY_CALLERS") == "1"; // (measured: within 0.1% either way, off)

    /// <summary>The size of a function's code in nodes: what a back end writes for it, about one instruction a node (a
    /// branch from block to block and the stores of the parameters at the entry are none; a two-way branch is two, a
    /// switch one per target).</summary>
    /// <summary>(Read off the body's census, LowCensus.InlineSize: counted in its walk, by this rule.)</summary>
    public static int Size(FBody body) => LowCensus.Of(body).InlineSize;

    /// <summary>A copy of the body with the variable traffic lowering writes taken out within each block (Graph.ForwardStores),
    /// as the back end's locals pass takes it out: the size the later rounds measure, a getter's load and return. The
    /// body itself stays as it is: over the functions themselves the back end's own locals do better (the module 1% larger
    /// with the bodies forwarded, f195).</summary>
    static FBody Cleaned(LowFunction g)
    {
        var copy = new LowFunction(g.Name, g.Sig);
        var b = Graph.CloneBody(g.Body!, copy, out _, out _);
        if (Graph.ForwardStores(b)) { Graph.RemoveDead(b); Graph.CompactVars(b); }
        return b;
    }

    /// <summary>The variables of a body beyond its parameters.</summary>
    static int Locals(FBody body) => body.Vars.Count - body.Args.Count;

    /// <summary>What a copy of the callee costs where it goes: its code, the stores of its parameters and the resets of its
    /// variables, and the end of the copy.</summary>
    static int Copy(LowFunction g) => SizeOf(g) + g.Sig.Params.Length + 2 * Locals(g.Body!) + 2;

    /// <summary>A callee's measures for the decisions (Decide), made of its body once and kept on its scan while the body is
    /// unchanged (Graph.Current): each a function of the body alone.</summary>
    sealed class Measures { public int Size = -1, Leaf = -1, CleanSize = -1, CleanLocals = -1; }
    static Measures? MeasuresOf(LowFunction g) => Graph.Current(g) is { } s ? (Measures)(s.InlineMeasures ??= new Measures()) : null;
    static int SizeOf(LowFunction g) => MeasuresOf(g) is { } m ? m.Size >= 0 ? m.Size : m.Size = Size(g.Body!) : Size(g.Body!);
    static bool LeafOf(LowFunction g) => MeasuresOf(g) is { } m ? m.Leaf >= 0 ? m.Leaf == 1 : (m.Leaf = Leaf(g.Body!) ? 1 : 0) == 1 : Leaf(g.Body!);
    /// <summary>(Graph.CheckKept) Whether the measures kept on the scan are the body's now.</summary>
    internal static string? CheckMeasures(LowFunction g, LowCallScan s)
    {
        if (s.InlineMeasures is not Measures m) return null;
        if (m.Size >= 0 && m.Size != Size(g.Body!) || m.Leaf >= 0 && m.Leaf == 1 != Leaf(g.Body!)) return $"{g.Name}: its kept inline measures are not its body's";
        if (m.CleanSize >= 0) { var cb = Cleaned(g); if (Size(cb) != m.CleanSize || Locals(cb) != m.CleanLocals) return $"{g.Name}: its kept cleaned measures are not its body's"; }
        return null;
    }

    /// <summary>Size and Locals of Cleaned(g).</summary>
    static (int Size, int Locals) CleanedOf(LowFunction g)
    {
        var m = MeasuresOf(g);
        if (m != null && m.CleanSize >= 0) return (m.CleanSize, m.CleanLocals);
        var r = CleanedMeasure(g);
        if (m != null) (m.CleanSize, m.CleanLocals) = r;
        return r;
    }

    /// <summary>Size and Locals of Cleaned(g), read off g's body with no copy of it (ME-S2b): what Graph.ForwardStores would take out (a
    /// variable's read after its store in the block, its uses then the value stored, through chains as ReplaceUses follows them), what
    /// Graph.RemoveDead would then take out (a pure node of the code no one uses, a store of a variable no read is left of, until none is
    /// left: the same set in any order), and the variables Graph.CompactVars would keep (the parameters' and those a node left names).
    /// IL2NATIVE_VALIDATE compares the kept measures with the copy's (CheckMeasures).</summary>
    static (int Size, int Locals) CleanedMeasure(LowFunction g)
    {
        var b = g.Body!;
        int nn = b.NodeCount, nv = b.VarCount, np = g.Sig.Params.Length;
        var fwd = Scratch(ref t_cmFwd, nn); var count = Scratch(ref t_cmCount, nn); var state = Scratch(ref t_cmState, nn);
        var last = Scratch(ref t_cmLast, nv); var turn = Scratch(ref t_cmTurn, nv); var loads = Scratch(ref t_cmLoads, nv);
        Dictionary<long, int>? far = null;
        try
        {
            // ForwardStores: fwd[row] = the row it stands for + 1; state 1: a read taken out
            bool any = false;
            int stamp = 0;
            foreach (var bk in b.Blocks)
            {
                stamp++; far?.Clear();
                foreach (var x in bk.Code)
                {
                    if (x.Op == Opc.VarSt)
                    {
                        if ((ulong)x.I < (ulong)nv) { last[x.I] = x.A.Ixs[0]; turn[x.I] = stamp; }
                        else (far ??= [])[x.I] = x.A.Ixs[0];
                    }
                    else if (x.Op == Opc.VarLd)
                    {
                        int to = (ulong)x.I < (ulong)nv ? turn[x.I] == stamp ? last[x.I] : -1 : far != null && far.TryGetValue(x.I, out int fv) ? fv : -1;
                        if (to >= 0) { fwd[x.Ix] = to + 1; state[x.Ix] = 1; any = true; }
                    }
                }
            }
            if (!any) return (Size(b), b.Vars.Count - np);
            int Res(int r) { for (int guard = 0; r >= 0 && fwd[r] != 0 && guard < 1 << 20; guard++) r = fwd[r] - 1; return r; }
            // RemoveDead: the uses of what is left (phis and code), its variables' loads; state 2: in the code, 3: gone
            foreach (var bk in b.Blocks)
            {
                foreach (var x in bk.Phis) { foreach (int a in x.A.Ixs) { int r = Res(a); if (r >= 0) count[r]++; } if (x.Op == Opc.VarLd && (ulong)x.I < (ulong)nv) loads[x.I]++; }
                foreach (var x in bk.Code)
                {
                    if (state[x.Ix] == 1) continue;
                    state[x.Ix] = 2;
                    foreach (int a in x.A.Ixs) { int r = Res(a); if (r >= 0) count[r]++; }
                    if (x.Op == Opc.VarLd && (ulong)x.I < (ulong)nv) loads[x.I]++;
                }
            }
            bool Dead(FNode x) => !x.IsTerminator && (Graph.IsPure(x) && x.Op != Opc.Phi && count[x.Ix] == 0 || x.Op == Opc.VarSt && (ulong)x.I < (ulong)nv && loads[x.I] == 0);
            var work = new Stack<FNode>();
            foreach (var bk in b.Blocks) foreach (var x in bk.Code) if (state[x.Ix] == 2 && Dead(x)) { state[x.Ix] = 3; work.Push(x); }
            while (work.Count > 0)
            {
                var x = work.Pop();
                foreach (int a in x.A.Ixs)
                {
                    int r = Res(a);
                    if (r >= 0 && --count[r] == 0 && state[r] == 2 && Dead(b.Node(r))) { state[r] = 3; work.Push(b.Node(r)); }
                }
                if (x.Op == Opc.VarLd && (ulong)x.I < (ulong)nv && --loads[x.I] == 0)
                    foreach (var bk in b.Blocks)
                        foreach (var y in bk.Code)
                            if (y.Op == Opc.VarSt && y.I == x.I && state[y.Ix] == 2 && !y.IsTerminator) { state[y.Ix] = 3; work.Push(y); }
            }
            // Size over the code left (Size's rule, the parameter's store read through the forwarding); the variables named by what is left
            int size = 0;
            var used = new bool[nv];
            for (int i = 0; i < np && i < nv; i++) used[i] = true;
            foreach (var bk in b.Blocks)
            {
                foreach (var x in bk.Phis) if (x.Op is Opc.VarLd or Opc.VarSt) used[x.I] = true;
                foreach (var x in bk.Code)
                {
                    if (state[x.Ix] != 2) continue;
                    if (x.Op is Opc.VarLd or Opc.VarSt) used[x.I] = true;
                    size += x.Op switch
                    {
                        Opc.Br => 0,
                        Opc.VarSt when b.Node(Res(x.A.Ixs[0])) is { Op: Opc.Arg } a0 && a0.I == x.I => 0,
                        Opc.BrIf => 2,
                        Opc.Switch => 1 + bk.Succs.Count,
                        _ => 1,
                    };
                }
            }
            int kept = 0;
            foreach (bool u in used) if (u) kept++;
            return (size, kept - np);
        }
        finally
        {
            Array.Clear(fwd, 0, nn); Array.Clear(count, 0, nn); Array.Clear(state, 0, nn);
            Array.Clear(turn, 0, nv); Array.Clear(loads, 0, nv);
        }
    }
    [ThreadStatic] static int[]? t_cmFwd, t_cmCount, t_cmState, t_cmLast, t_cmTurn, t_cmLoads;
    static int[] Scratch(ref int[]? a, int n) => a is { } x && x.Length >= n ? x : a = new int[Math.Max(n, 256)];

    static bool Leaf(FBody body) => !LowCensus.Of(body).AnyCall;

    /// <summary>A body that does nothing: it stores its parameters and returns no value.</summary>
    static bool Empty(LowFunction g) => g.Sig.Results.Length == 0 && g.Body is { } b && b.Regions.Count == 1 && SizeOf(g) <= 1
        && b.Blocks.All(x => x.Code.All(n => n.Op is Opc.Br or Opc.Ret || n.Op == Opc.VarSt && n.A[0].Op == Opc.Arg));

    static bool Atomic(FNode n) => n.Op == Opc.Lo && n.L is >= LOp.I32AtomicLoad and <= LOp.AtomicFence;
    static bool StackPointer(FNode n) => n.Op == Opc.Lo && n.L is LOp.GlobalGet or LOp.GlobalSet && n.X is LowGlobal { Role: LowGlobalRole.StackPointer };

    /// <summary>No calls of functions that can throw, no throws, no exception handling, no frame (stack pointer), no
    /// atomics, no imports.</summary>
    public static bool Inlinable(LowFunction g, HashSet<LowFunction> mayThrow)
    {
        if (g.IsImport || g.ForwardTo != null || g.Body == null || g.Body.Regions.Count != 1 || g.Sig.Results.Length > 1) return false;
        // (read off the body's census: the operations it has, and its calls, every call the walk of the nodes looked at)
        var c = LowCensus.Of(g.Body);
        if (c.Has(Opc.CallI) || c.Has(Opc.Throw) || c.Has(Opc.Rethrow) || c.Has(Opc.CatchVal) || c.OpaqueCall || c.StackPointer || c.Atomic) return false;
        foreach (var h in c.Calls) if (h.IsImport || mayThrow.Contains(h) || h == g) return false;
        return true;
    }

    /// <summary>A method marked AggressiveInlining (or one an exception can leave): no exception handling of its own, no
    /// frame, no atomics, not calling itself.</summary>
    public static bool InlinableHinted(LowFunction g)
    {
        if (g.IsImport || g.ForwardTo != null || g.Body == null || g.Body.Regions.Count != 1 || g.Sig.Results.Length > 1) return false;
        // (read off the body's census, as Inlinable)
        var c = LowCensus.Of(g.Body);
        return !(c.Has(Opc.CatchVal) || c.StackPointer || c.Atomic || Array.IndexOf(c.Calls, g) >= 0);
    }

    /// <summary>A program's or the library's method that an exception can leave: not one of the runtime's own functions
    /// (the passes after this one know them by their calls: the counts, the allocations, a type's initialization), nor a
    /// dispatch stub.</summary>
    static bool InlinableThrowing(LowFunction g)
    {
        if (g.Name.StartsWith("rt.", StringComparison.Ordinal) || RuntimeNamed(g.Name, "Il2Native.Runtime.")
            || g.Name.StartsWith("static init", StringComparison.Ordinal) || g.Name.StartsWith("destroy ", StringComparison.Ordinal)
            || g.Name.StartsWith("virtual ", StringComparison.Ordinal) || g.Name.StartsWith("interface ", StringComparison.Ordinal)
            || g.Name.StartsWith("arena.", StringComparison.Ordinal) || g.Name.StartsWith("borrow?", StringComparison.Ordinal) || g.Name.StartsWith("frameobj.", StringComparison.Ordinal)) return false;
        if (g.Exports.Count > 0) return false;
        return InlinableHinted(g);
    }

    /// <summary>A function's name, past the assembly tag a method's name starts with ("[S.P.CoreLib]"), starts with prefix
    /// (names gained the tag in the SPEC 2 restructure; tests of the bare name had silently stopped matching).</summary>
    internal static bool RuntimeNamed(string name, string prefix)
    {
        int at = name.Length > 0 && name[0] == '[' ? name.IndexOf(']') + 1 : 0;
        return string.CompareOrdinal(name, at, prefix, 0, prefix.Length) == 0;
    }

    /// <summary>A method of the program or the library, not one of the runtime's helpers or a dispatch stub.</summary>
    static bool ProgramCode(LowFunction g) => !(g.Name.StartsWith("rt.", StringComparison.Ordinal) || RuntimeNamed(g.Name, "Il2Native.Runtime.")
        || g.Name.StartsWith("virtual ", StringComparison.Ordinal) || g.Name.StartsWith("interface ", StringComparison.Ordinal)
        || g.Name.StartsWith("arena.", StringComparison.Ordinal) || g.Name.StartsWith("destroy ", StringComparison.Ordinal) || g.Name.StartsWith("static init", StringComparison.Ordinal));

    /// <summary>No loop, one return, no switch and no dead end: the copy runs straight from its start to its end.</summary>
    static bool StraightLine(FBody body)
    {
        int rets = 0;
        foreach (var b in body.Blocks)
        {
            var t = b.Term;
            if (t is { Op: Opc.Ret }) rets++;
            else if (t is not { Op: Opc.Br or Opc.BrIf }) return false;
        }
        return rets == 1 && Graph.Loops(body).Count == 0;
    }

    /// <summary>One round over the module. tiny (the later rounds): only bodies of a few nodes that call nothing and have
    /// no variables (a getter), and the ones marked AggressiveInlining that are small now; fastPaths (once): the fast paths
    /// of FastPathIf go in too. Returns the functions it changed.</summary>
    public static HashSet<LowFunction> Run(LowModule m, HashSet<LowFunction> mayThrow, bool tiny = false, bool fastPaths = false)
    {
        var changed = new HashSet<LowFunction>();
        var callers = Graph.CallCounts(m);
        // (a generic family's members are counted alike, by the most called of them: the rules that look at the
        // number of callers then decide the same for each)
        if (s_familyCallers)
        {
            var famMax = new Dictionary<string, int>();
            foreach (var (g, c) in callers) if (g.Family != null) famMax[g.Family] = Math.Max(famMax.GetValueOrDefault(g.Family), c);
            foreach (var g in m.Functions) if (g.Family != null && famMax.TryGetValue(g.Family, out var mc)) callers[g] = mc;
        }
        // (each callee decided alone, on every core, from the bodies as the round starts: nothing is rewritten before every
        // decision is made, so no decision depends on the order)
        var fns = m.Functions;
        var dec = new int[fns.Count];
        var fps = new FastPath?[fns.Count];
        var notes = s_inlineDebug ? new string?[fns.Count] : null;
        BodyKey.Each(fns.Count, i =>
        {
            var g = fns[i];
            int d = Decide(g, mayThrow, callers, tiny, notes, i);
            dec[i] = d;
            if (d == 0 && !g.Dead && tiny && fastPaths && s_fastPath > 0 && callers.GetValueOrDefault(g) >= s_fastPathCallers) fps[i] = FastPathIf(g);
        });
        var candidates = new HashSet<LowFunction>();
        // (in a loop the call is paid for every time round: a larger body goes in there, and only there)
        var inLoops = new HashSet<LowFunction>();
        // (the callees whose frame a trace shows where they are inlined: those an exception can leave, inlined by the
        // rule for them. The others never were on the stack at a throw, or are marked AggressiveInlining, whose frames
        // .NET leaves out too)
        var framed = new HashSet<LowFunction>();
        // (the second round: a function whose result is ready without a call most of the time, a getter that makes its
        // value once, `_x ?? Make()`: that test goes in, and the call stays for the other case; where it is called from
        // more than a couple of places: a getter used once or twice, at a start, is left a call)
        var fast = new Dictionary<LowFunction, FastPath>();
        for (int i = 0; i < fns.Count; i++)
        {
            if (notes?[i] is { } note) Console.Error.WriteLine(note);
            if ((dec[i] & 1) != 0) candidates.Add(fns[i]);
            if ((dec[i] & 2) != 0) inLoops.Add(fns[i]);
            if ((dec[i] & 4) != 0) framed.Add(fns[i]);
            if (fps[i] is { } fp) { fast[fns[i]] = fp; if (s_inlineDebug) Console.Error.WriteLine($"fast path {fns[i].Name}"); }
        }
        if (candidates.Count == 0 && inLoops.Count == 0 && fast.Count == 0) return changed;
        // the call sites of each caller, on every core (a body's own: what is inlined into it changes only it)
        var fs = new List<LowFunction>(fns.Count);
        foreach (var f in fns) if (!(f.IsImport || f.Body == null || f.ForwardTo != null || f.Dead)) fs.Add(f);
        var sites = new List<FNode>?[fs.Count];
        BodyKey.Each(fs.Count, i =>
        {
            var f = fs[i];
            // (a body whose scan names none of them has no site: the scan's calls are these, Graph.Scan; current here, CallCounts)
            if (Graph.Current(f) is { } scan)
            {
                bool any = false;
                foreach (var g in scan.Calls) if (g != f && (candidates.Contains(g) || inLoops.Contains(g) || fast.ContainsKey(g))) { any = true; break; }
                if (!any) return;
            }
            List<FNode>? l = null;
            foreach (var b in f.Body!.Blocks)
                foreach (var x in b.Code)
                    if (x.Op == Opc.Call && x.X is LowFunction g && g != f && (candidates.Contains(g) || inLoops.Contains(g) || fast.ContainsKey(g))) (l ??= []).Add(x);
            sites[i] = l;
        });
        var jobs = new List<int>();
        for (int i = 0; i < fs.Count; i++) if (sites[i] != null) jobs.Add(i);
        // (a copy is of the callee as this round leaves it: a caller is rewritten after every callee it inlines that is
        // rewritten too, by levels of the call graph, callees first; Graph.Levels)
        var job = new Dictionary<LowFunction, int>(jobs.Count);
        for (int k = 0; k < jobs.Count; k++) job[fs[jobs[k]]] = k;
        var deps = new List<int>[jobs.Count];
        for (int k = 0; k < jobs.Count; k++)
        {
            var l = new List<int>();
            foreach (var x in sites[jobs[k]]!) if (job.TryGetValue((LowFunction)x.X!, out int c) && !l.Contains(c)) l.Add(c);
            deps[k] = l;
        }
        var did = ByLevels(m, jobs.Count, i => fs[jobs[i]], Graph.Levels(jobs.Count, k => deps[k]), k =>
        {
            var f = fs[jobs[k]];
            var body = f.Body!;
            var calls = sites[jobs[k]]!;
            HandlerUses.Clear();
            bool anyLoop = false;
            foreach (var x in calls) anyLoop |= !candidates.Contains((LowFunction)x.X!) && inLoops.Contains((LowFunction)x.X!);
            // (which sites are in a loop, before the first copy splits their blocks)
            var loopBlocks = anyLoop ? Graph.LoopBlocks(body) : null;
            var inLoop = loopBlocks == null ? null : calls.Where(x => loopBlocks.Contains(x.Block)).ToHashSet();
            // (each call's uses take its value at the end, in one pass: a call's operand may be an earlier call, copied
            // as it is into later copies)
            using var repl = FNodeMap.Rent(body);
            bool any = false;
            foreach (var x in calls)
            {
                var g = (LowFunction)x.X!;
                if (candidates.Contains(g) || inLoops.Contains(g) && inLoop!.Contains(x))
                {
                    if (Expand(m, f, x, g, framed.Contains(g), repl)) any = true;
                }
                else if (fast.TryGetValue(g, out var fp) && ExpandFastPath(f, x, g, fp, repl)) any = true;
            }
            HandlerUses.Clear();
            if (!any) return false;
            Graph.ReplaceUses(body, repl);
            Tidy(body);
            return true;
        });
        for (int k = 0; k < jobs.Count; k++) if (did[k]) changed.Add(fs[jobs[k]]);
        return changed;
    }

    /// <summary>One callee's decision for the round (Run): 1 inlined at every call site, 2 in loops only, 4 too: its frame is
    /// shown where it goes; 0 none. Reads the callee's body and the round's frozen facts only.</summary>
    static int Decide(LowFunction g, HashSet<LowFunction> mayThrow, Dictionary<LowFunction, int> callers, bool tiny, string?[]? notes, int at)
    {
        if (g.IsImport || g.ForwardTo != null || g.Body == null || g.Dead) return 0;
        // (the null check stays a call here: the back end's NullChecks takes out the ones a dominating check makes
        // needless and writes out in place those left in code that runs often; inlined here first, it would find none)
        if (g.Name == "rt.nonnull") return 0;
        // (the free of a known size written where an object dies: at each of its calls, which are only those)
        if (tiny && RuntimeNamed(g.Name, "Il2Native.Runtime.Rt.FreeFixed(") && InlinableHinted(g)) return 1;
        // (a function that does nothing, a lock's in a program without threads: its calls go)
        if (Empty(g) && g.Exports.Count == 0) return 1;
        if (mayThrow.Contains(g) || !Inlinable(g, mayThrow))
        {
            // (marked AggressiveInlining: in although it can throw, when it is small; larger in a loop)
            if (g.InlineHint && InlinableHinted(g))
            {
                int hc = Copy(g);
                if (hc <= HintedBody) return 1;
                if (hc <= 2 * s_loopBody) return 2;
            }
            if (tiny || s_throwBody <= 0 || g.NoInline || !InlinableThrowing(g)) return 0;
            int tc = Copy(g);
            bool one = callers.GetValueOrDefault(g) == 1 && g.Exports.Count == 0 && !g.InTable && !g.TableRoot;
            if (tc <= s_throwBody || one && SizeOf(g) <= s_throwSingle) return 1 | 4;
            if (tc <= s_throwLoop) return 2 | 4;
            return 0;
        }
        int n = SizeOf(g);
        bool single = callers.GetValueOrDefault(g) == 1 && g.Exports.Count == 0 && !g.InTable;
        // at many sites only when the copy is about as small as the call (parameter moves, local resets)
        int copy = Copy(g);
        // (a function that calls others, inlined into its one caller up to a smaller size: measured on the module)
        bool leaf = LeafOf(g);
        if (tiny)
        {
            int locals = Locals(g.Body);
            // (the size once the variable traffic is out, as the back end's locals pass made it before this round ran
            // there: a getter is a load and a return, Hash.Combine a few operations)
            if (n <= 64) { (n, locals) = CleanedOf(g); copy = n + g.Sig.Params.Length + 2 * locals + 2; }
            if (leaf && n <= 4 && locals == 0 && g.Sig.Params.Length <= 2) return 1;
            // (a leaf the first round found too large for the variable traffic it had then: Hash.Combine)
            if (leaf && copy <= s_tinyBody && ProgramCode(g)) { if (notes != null) notes[at] = $"tiny inline {copy} {callers.GetValueOrDefault(g)} {g.Name}"; return 1; }
            // (marked AggressiveInlining, and small now that what it called went into it)
            if (g.InlineHint && copy <= HintedBody) return 1;
            if (leaf && copy <= s_loopBody && StraightLine(g.Body)) return 2;
            return 0;
        }
        if (copy <= SmallBody || single && n <= (leaf ? SingleCallerBody : SingleCallerCalling)) return 1;
        // (marked AggressiveInlining: as for one that can throw, above)
        if (g.InlineHint && copy <= HintedBody) return 1;
        if (g.InlineHint && copy <= 2 * s_loopBody) return 2;
        if (leaf && copy <= s_loopBody && StraightLine(g.Body)) return 2;
        return 0;
    }

    /// <summary>A pass that reads its callees' bodies as it leaves them (this round's rewrite, FrameSlots), by the schedule of
    /// Graph.Levels: the units of a level on every core, each function's new inline scopes kept apart and made the module's
    /// in list order after the level (LowModule.ResolveScopes); a unit of several functions (a recursion) after them, one
    /// function after the other in list order, on this thread. job(i) returns whether function i changed.</summary>
    public static bool[] ByLevels(LowModule m, int count, Func<int, LowFunction> fn, List<List<int[]>> levels, Func<int, bool> job)
    {
        var did = new bool[count];
        var logs = new LowModule.ScopeLog?[count];
        var singles = new List<int>();
        foreach (var level in levels)
        {
            singles.Clear();
            foreach (var u in level) if (u.Length == 1) singles.Add(u[0]);
            if (singles.Count > 1) Work.Each(singles.Count, k => { int i = singles[k]; logs[i] = LowModule.WithLocalScopes(() => did[i] = job(i)); }, 1);
            else foreach (int i in singles) did[i] = job(i);
            foreach (int i in singles)
                if (logs[i] is { } log) { m.ResolveScopes(fn(i).Body!, log); logs[i] = null; }
            foreach (var u in level)
                if (u.Length > 1) foreach (int i in u) did[i] = job(i);
        }
        return did;
    }

    /// <summary>What inlining leaves to tidy: the copies' branches from block to block merged, what no one reads taken out.</summary>
    public static void Tidy(FBody body)
    {
        Graph.Simplify(body);
        Graph.RemoveDead(body);
        Graph.CompactVars(body);
    }

    /// <summary>A call whose block is in a try, where a handler of that try reads a value the block makes after the
    /// call (or the call's own): split after the call, the handler would no longer be dominated by that value's block
    /// (an exception edge leaves every block of a try).</summary>
    static bool HandlerReadsAfter(FBody body, FBlock b, int at)
    {
        bool inTry = false;
        for (var r = b.Region; !r.IsNull; r = r.Parent) if (r.Kind == RegionKind.Try) { inTry = true; break; }
        if (!inTry) return false;
        // (the values the handlers read, once per body: a copy brings no handler, and the nodes keep their identity)
        if (!HandlerUses.TryGetValue(body, out var used))
        {
            used = [];
            foreach (var x in body.Blocks)
            {
                bool handler = false;
                for (var r = x.Region; !r.IsNull && !handler; r = r.Parent) handler = r.IsHandler;
                if (handler) foreach (var n in x.PhisThenCode()) foreach (var a in n.A) used.Add(a);
            }
            HandlerUses[body] = used;
        }
        for (int i = at; i < b.Code.Count; i++) if (used.Contains(b.Code[i])) return true;
        return false;
    }
    /// <summary>(Per thread, cleared for each function a pass rewrites: a round's replaced uses may name other values.)</summary>
    [ThreadStatic] static Dictionary<FBody, HashSet<FNode>>? t_handlerUses;
    internal static Dictionary<FBody, HashSet<FNode>> HandlerUses => t_handlerUses ??= [];

    /// <summary>The call site: its block split after the call (the rest, the continuation, gets the call's uses). Returns
    /// the continuation; the call is taken out of its block, which ends with a branch the caller sets.</summary>
    static FBlock SplitAt(FBody body, FNode call)
    {
        var b = call.Block;
        int at = b.Code.IndexOf(call);
        var cont = Graph.SplitAfter(body, b, at);
        b.Code.RemoveAt(at);
        return cont;
    }

    /// <summary>Every variable of the callee a read may find unwritten (no store of it comes first on every path): those
    /// a copy sets to zero before it runs, as a call starts its locals.</summary>
    static HashSet<long>? ReadUnwritten(FBody g)
    {
        // (a callee's answer kept on its census, made from its version by whichever copy asks first: read only)
        var c = LowCensus.Of(g);
        if (c.ReadUnwrittenMade) return (HashSet<long>?)c.ReadUnwritten;
        var r = ReadUnwrittenOf(g);
        c.ReadUnwritten = r; c.ReadUnwrittenMade = true;
        return r;
    }

    static HashSet<long>? ReadUnwrittenOf(FBody g)
    {
        var stores = new Dictionary<long, List<FNode>>();
        var loads = new List<FNode>();
        foreach (var b in g.Blocks)
            foreach (var n in b.Code)
                if (n.Op == Opc.VarSt) { if (!stores.TryGetValue(n.I, out var l)) stores[n.I] = l = []; l.Add(n); }
                else if (n.Op == Opc.VarLd && n.I >= g.Args.Count) loads.Add(n);
        var r = new HashSet<long>();
        if (loads.Count == 0) return r;
        var idom = Graph.Dominators(g);
        foreach (var l in loads)
        {
            if (r.Contains(l.I)) continue;
            if (!idom.ContainsKey(l.Block)) continue;
            if (!stores.TryGetValue(l.I, out var ss) || !ss.Any(s => Graph.NodeDominates(idom, s, l))) r.Add(l.I);
        }
        // (a variable no constant can start: a vector, an exception's handle; such a callee stays a call)
        foreach (var v in r) if (g.Vars[(int)v].Kind is not (VK.I32 or VK.I64 or VK.F32 or VK.F64)) return null;
        return r;
    }

    /// <summary>The parameters the callee stores other than at its entry: those keep a variable of their own in the
    /// copy; the reads of the others are the call's operands.</summary>
    static bool[] Written(FBody g)
    {
        // (kept on the callee's census, as ReadUnwritten: read only)
        var c = LowCensus.Of(g);
        if (c.Written is bool[] kept) return kept;
        var w = WrittenOf(g);
        c.Written = w;
        return w;
    }

    static bool[] WrittenOf(FBody g)
    {
        var w = new bool[g.Args.Count];
        foreach (var n in g.Nodes())
            if (n.Op == Opc.VarSt && n.I < w.Length && !(n.A[0].Op == Opc.Arg && n.A[0].I == n.I)) w[n.I] = true;
        return w;
    }

    /// <summary>The call of g in f becomes a copy of g's body (see the class). Returns false when the call stays.</summary>
    public static bool Expand(LowModule m, LowFunction f, FNode call, LowFunction g, bool framed = false, FNodeMap? repl = null)
    {
        var body = f.Body!;
        var gb = g.Body!;
        var site = call.Block;
        // (an entry that is a loop's head: the copy's entry would need the call's block among its predecessors)
        if (gb.Blocks[0].Preds.Count > 0) return false;
        if (HandlerReadsAfter(body, site, site.Code.IndexOf(call))) return false;
        var unwritten = ReadUnwritten(gb);
        if (unwritten == null) return false;
        // The scope of the copy: the call's own, and inside it the callee's when the callee is a frame of a trace. What
        // the callee had inlined in itself keeps its scopes, inside that one.
        int siteScope = call.Scope, pos = call.Pos;
        int scope = framed && g.FrameName != null ? m.InlineScope(siteScope, g, pos) : siteScope;
        Dictionary<int, int>? inner = null;
        int Scoped(int own)
        {
            if (own == 0) return scope;
            if ((inner ??= []).TryGetValue(own, out int s)) return s;
            var (parent, fn, at) = m.InlineScopes[own];
            return inner[own] = m.InlineScope(Scoped(parent), fn, at);
        }
        var written = Written(gb);
        int varBase = body.Vars.Count;
        foreach (var v in gb.Vars) body.NewVar(v.Kind);

        var cont = SplitAt(body, call);
        // the callee's regions, nested in the call's
        var regions = new Dictionary<FRegion, FRegion> { [gb.Root] = site.Region };
        foreach (var r in gb.Regions)
        {
            if (r.Kind == RegionKind.Root) continue;
            var nr = body.LowRegion(r.Kind, tag: r.Tag, catchRef: r.CatchRef);
            nr.Start = r.Start; nr.End = r.End;
            regions[r] = nr;
            body.Regions.Add(nr);
        }
        foreach (var r in gb.Regions)
        {
            if (r.Kind == RegionKind.Root) continue;
            var nr = regions[r];
            nr.Parent = r.Parent.IsNull ? site.Region : regions[r.Parent];
            nr.Parent.Children.Add(nr);
            if (!r.Try.IsNull) nr.Try = regions[r.Try];
            foreach (var h in r.Handlers) nr.Handlers.Add(regions[h]);
        }
        // the blocks (the callee's blocks and nodes to the copy's by the callee's rows: the thread's tables, FRowTable)
        using var blockTo = FRowTable.Rent();
        using var nodeTo = FRowTable.Rent();
        FBlock BlockOf(FBlock b) => body.Block(blockTo.Get(b.Ix));
        foreach (var b in gb.Blocks) blockTo.Set(b.Ix, Graph.NewBlock(body, regions[b.Region]).Ix);
        foreach (var (r, nr) in regions) if (r.Kind != RegionKind.Root) nr.Entry = BlockOf(r.Entry);
        for (int i = 0; i < gb.Args.Count; i++) nodeTo.Set(gb.Args[i].Ix, call.A[i].Ix);
        FNode Clone(FNode x, FBlock into)
        {
            var c = body.Low(x.Op, x.Kind, l: x.L, x: x.X, i: x.I, d: x.D, sub: x.Sub, small: x.Small, unsigned: x.Unsigned, ovf: x.Ovf, @volatile: x.Volatile,
                pos: x.Pos, scope: Scoped(x.Scope), cause: x.Cause, probes: x.Probes, moves: x.Moves, block: into, id: body.NextId());
            if (x.Op is Opc.VarLd or Opc.VarSt) c.I = x.I + varBase;
            CountRc.StampInlined(c, g);
            nodeTo.Set(x.Ix, c.Ix);
            return c;
        }
        // (a node's operands may come from a block later in the list, a loop's: the operands are mapped once all are made)
        var made = new List<(FNode from, FNode to)>();
        FNode? retValue = null;
        var rets = new List<FBlock>();
        foreach (var b in gb.Blocks)
        {
            var nb = BlockOf(b);
            foreach (var p in b.Phis) { var c = Clone(p, nb); nb.Phis.Add(c); made.Add((p, c)); }
            foreach (var x in b.Code)
            {
                // (a parameter's store at the entry: a parameter written later keeps a variable, stored from the call's operand)
                if (x.Op == Opc.VarSt && x.I < gb.Args.Count && x.A[0].Op == Opc.Arg && x.A[0].I == x.I && !written[x.I]) continue;
                if (x.Op == Opc.VarLd && x.I < gb.Args.Count && !written[x.I]) { nodeTo.Set(x.Ix, call.A[(int)x.I].Ix); continue; }
                if (x.Op == Opc.Ret)
                {
                    rets.Add(nb);
                    if (x.A.Count == 1) made.Add((x, Clone(x, nb)));
                    var br = body.Low(Opc.Br, VK.Void, block: nb, id: body.NextId(), pos: x.Pos, scope: Scoped(x.Scope));
                    nb.Code.Add(br);
                    continue;
                }
                var c = Clone(x, nb);
                nb.Code.Add(c);
                made.Add((x, c));
            }
        }
        foreach (var (from, to) in made)
        {
            // (the callee's operand rows read one at a time: the copy's list grows in the caller's pool, not the callee's)
            var fa = from.A; var ta = to.A;
            ta.Clear();
            for (int k = 0; k < fa.Count; k++)
            {
                int t = nodeTo.Get(fa.Ixs[k]);
                if (t < 0) throw new KeyNotFoundException($"inlining {g.Name}: an operand made by no node of the copy");
                ta.Add(body.Node(t));
            }
        }
        foreach (var b in gb.Blocks)
        {
            var nb = BlockOf(b);
            foreach (var s in b.Succs) nb.Succs.Add(BlockOf(s));
            foreach (var p in b.Preds) nb.Preds.Add(BlockOf(p));
        }
        // the returns: branches to the continuation, the value through a variable when there are several
        int resultVar = -1;
        if (g.Sig.Results.Length == 1 && rets.Count > 1) { resultVar = body.Vars.Count; body.NewVar(g.Sig.Result); }
        foreach (var rb in rets)
        {
            var ret = made.FirstOrDefault(p => p.to.Op == Opc.Ret && p.to.Block == rb).to;
            if (!ret.IsNull)
            {
                rb.Code.Remove(ret);
                if (resultVar >= 0) rb.Code.Insert(rb.Code.Count - 1, body.Low(Opc.VarSt, VK.Void, i: resultVar, a: [ret.A[0]], block: rb, id: body.NextId(), pos: ret.Pos, scope: ret.Scope));
                else retValue = ret.A[0];
            }
            Graph.Link(rb, cont);
        }
        if (call.HasValue)
        {
            FNode result;
            if (resultVar >= 0)
            {
                result = body.Low(Opc.VarLd, call.Kind, i: resultVar, block: cont, id: body.NextId(), pos: pos, scope: siteScope);
                cont.Code.Insert(0, result);
            }
            else if (retValue is { } rv) result = rv;
            else
            {
                // (no return reached: the call's value is never used where the copy goes on)
                result = Graph.Zero(body, call.Kind, cont, pos, siteScope) ?? throw new InvalidOperationException($"inlining {g.Name}: a value of kind {call.Kind} and no return");
                cont.Code.Insert(0, result);
            }
            if (repl != null) repl[call] = result; else Graph.ReplaceUses(body, call, result);
        }
        // the call's block: the zeros the callee's variables start with, then the copy's entry
        foreach (var v in unwritten.OrderBy(v => v))
        {
            var z = Graph.Zero(body, gb.Vars[(int)v].Kind, site, pos, siteScope)!.Value;
            site.Code.Insert(site.Code.Count - 1, z);
            site.Code.Insert(site.Code.Count - 1, body.Low(Opc.VarSt, VK.Void, i: v + varBase, a: [z], block: site, id: body.NextId(), pos: pos, scope: siteScope));
        }
        Graph.SetTerminator(site, body.Low(Opc.Br, VK.Void, id: body.NextId(), pos: pos, scope: siteScope), BlockOf(gb.Blocks[0]));
        return true;
    }

    /// <summary>A function's fast path: its entry block, whose test is whether a value read from memory is made yet,
    /// and the block that returns the value when it is.</summary>
    public sealed record FastPath(FBlock Entry, FBlock Value);

    /// <summary>A function of the shape `test; if (made yet is false) { anything } value; return`, where the test and the
    /// value are pure and short (no call, no store to memory, no division), and the test is whether a value read from
    /// memory is made yet: a field that is null (`_x ?? Make()`), or a type's initializer that has not run (a test of
    /// anything else may well hold most of the time, Append's `value != null`, and then the copy is only more work before
    /// the same call). At a call site the test and the value go in, and the other way calls the function itself (which
    /// runs its test again, as nothing was changed meanwhile): what is left out of the caller runs in the function's own
    /// frame, so a trace is the same. Program and library methods only, not marked NoInlining.</summary>
    public static FastPath? FastPathIf(LowFunction g)
    {
        if (g.IsImport || g.ForwardTo != null || g.Body == null || g.NoInline || g.Sig.Results.Length != 1 || !ProgramCode(g) || g.Name.StartsWith("borrow?", StringComparison.Ordinal)) return null;
        var body = g.Body;
        if (body.Regions.Count != 1) return null;
        var e = body.Blocks[0];
        if (e.TermOrNull is not { Op: Opc.BrIf } t || e.Succs[0] == e.Succs[1]) return null;
        var v = e.Succs[1];
        if (v == e || v.Phis.Count > 0 || v.TermOrNull is not { Op: Opc.Ret }) return null;
        int n = 0;
        foreach (var x in e.Code) { if (x == t) break; if (!Pure(x)) return null; if (!(x.Op == Opc.VarSt && x.A[0].Op == Opc.Arg)) n++; }
        foreach (var x in v.Code) { if (x.IsTerminator) break; if (!Pure(x)) return null; n++; }
        // (the value is made in the block: at least one node, as a fast path of nothing but the test is no path)
        if (n > s_fastPath || v.Code.Count < 2) return null;
        foreach (var x in v.Code) foreach (var a in x.A) if (a.Block != v && a.Block != e && a.Op != Opc.Arg) return null;
        // the test: a load that is zero, or a load that is not -1
        var c = Through(t.A[0]);
        static bool IsLoadNode(FNode x) => x.Op == Opc.Lo && x.L is >= LOp.I32Load and <= LOp.I64Load32U;
        bool lazy = c.Op == Opc.Lo && (c.L == LOp.I32Eqz && IsLoadNode(Through(c.A[0]))
            || c.L == LOp.I32Ne && (c.A[1] is { Op: Opc.Const, I: -1, X: null } && IsLoadNode(Through(c.A[0])) || c.A[0] is { Op: Opc.Const, I: -1, X: null } && IsLoadNode(Through(c.A[1]))));
        return lazy ? new FastPath(e, v) : null;
    }

    /// <summary>A value read from a variable: the value the last store before it in its block put there (else itself).</summary>
    static FNode Through(FNode x)
    {
        if (x.Op != Opc.VarLd) return x;
        var code = x.Block.Code;
        for (int i = code.IndexOf(x) - 1; i >= 0; i--)
            if (code[i].Op == Opc.VarSt && code[i].I == x.I) return code[i].A[0];
        return x;
    }

    /// <summary>A node that computes without an effect but on variables (and cannot trap but by a load): a variable's
    /// read or write, a load, a constant, a global's read, arithmetic but division and the conversions that trap.</summary>
    static bool Pure(FNode x) => x.Op switch
    {
        Opc.Const or Opc.VarLd or Opc.VarSt or Opc.Select => true,
        Opc.Lo => x.L == LOp.GlobalGet || x.L is >= LOp.I32Load and <= LOp.I64Load32U || LOps.Info(x.L).Effect == LOpEffect.None,
        _ => false,
    };

    /// <summary>The call of a function with a fast path becomes the path: its test (the parameters' reads the call's
    /// operands); when the value is not made yet, the call itself, its result the value; else the value as the function
    /// returns it.</summary>
    static bool ExpandFastPath(LowFunction f, FNode call, LowFunction g, FastPath fp, FNodeMap repl)
    {
        var body = f.Body!;
        var gb = g.Body!;
        var site = call.Block;
        if (HandlerReadsAfter(body, site, site.Code.IndexOf(call))) return false;
        var unwritten = ReadUnwritten(gb);
        if (unwritten == null) return false;
        int pos = call.Pos, scope = call.Scope;
        int varBase = body.Vars.Count;
        foreach (var v in gb.Vars) body.NewVar(v.Kind);
        var written = Written(gb);
        var cont = SplitAt(body, call);
        var nodes = new Dictionary<FNode, FNode>();
        for (int i = 0; i < gb.Args.Count; i++) nodes[gb.Args[i]] = call.A[i];
        var at = site.Code.Count - 1; // (before the branch SplitAt left)
        void Put(FBlock into, FNode n) { n.Block = into; if (into == site) site.Code.Insert(at++, n); else into.Code.Add(n); }
        foreach (var v in unwritten.OrderBy(v => v))
        {
            var z = Graph.Zero(body, gb.Vars[(int)v].Kind, site, pos, scope)!.Value;
            Put(site, z);
            Put(site, body.Low(Opc.VarSt, VK.Void, i: v + varBase, a: [z], id: body.NextId(), pos: pos, scope: scope));
        }
        void CopyCode(FBlock from, FBlock into)
        {
            foreach (var x in from.Code)
            {
                if (x.IsTerminator) break;
                if (x.Op == Opc.VarSt && x.I < gb.Args.Count && x.A[0].Op == Opc.Arg && x.A[0].I == x.I && !written[x.I]) continue;
                if (x.Op == Opc.VarLd && x.I < gb.Args.Count && !written[x.I]) { nodes[x] = call.A[(int)x.I]; continue; }
                var c = body.Low(x.Op, x.Kind, l: x.L, x: x.X, i: x.Op is Opc.VarLd or Opc.VarSt ? x.I + varBase : x.I, d: x.D, sub: x.Sub, pos: pos, scope: scope, id: body.NextId(), a: [.. x.A.Select(a => nodes[a])]);
                nodes[x] = c;
                Put(into, c);
            }
        }
        CopyCode(fp.Entry, site);
        var test = nodes[fp.Entry.Term.A[0]];
        // the way where the value is not made: the call; the other: the value
        var slow = Graph.NewBlock(body, site.Region);
        var made = Graph.NewBlock(body, site.Region);
        int resultVar = body.Vars.Count;
        body.NewVar(call.Kind);
        call.Block = slow;
        slow.Code.Add(call);
        slow.Code.Add(body.Low(Opc.VarSt, VK.Void, i: resultVar, a: [call], block: slow, id: body.NextId(), pos: pos, scope: scope));
        slow.Code.Add(body.Low(Opc.Br, VK.Void, block: slow, id: body.NextId(), pos: pos, scope: scope));
        Graph.Link(slow, cont);
        CopyCode(fp.Value, made);
        made.Code.Add(body.Low(Opc.VarSt, VK.Void, i: resultVar, a: [nodes[fp.Value.Term.A[0]]], block: made, id: body.NextId(), pos: pos, scope: scope));
        made.Code.Add(body.Low(Opc.Br, VK.Void, block: made, id: body.NextId(), pos: pos, scope: scope));
        Graph.Link(made, cont);
        var result = body.Low(Opc.VarLd, call.Kind, i: resultVar, block: cont, id: body.NextId(), pos: pos, scope: scope);
        cont.Code.Insert(0, result);
        // (the call's uses read the variable; the store of the call's value keeps the call, as a new node in its place)
        var keep = body.Low(Opc.Call, call.Kind, x: call.X, a: [.. call.A], block: slow, id: body.NextId(), pos: call.Pos, scope: call.Scope, cause: call.Cause, probes: call.Probes);
        slow.Code.Set(0, keep);
        slow.Code[1].A.Set(0, keep);
        repl[call] = result;
        Graph.SetTerminator(site, body.Low(Opc.BrIf, VK.Void, a: [test], id: body.NextId(), pos: pos, scope: scope), slow, made);
        return true;
    }

    /// <summary>The functions called from loops: those called in a loop's blocks, and those they call, to the depth
    /// given (1: only the first).</summary>
    public static HashSet<LowFunction> CalledFromLoops(LowModule m, int depth)
    {
        var hot = new HashSet<LowFunction>();
        var frontier = new List<LowFunction>();
        foreach (var l in Graph.LoopCalls(m.Functions))
            if (l != null) foreach (var g in l) if (!g.IsImport && hot.Add(g)) frontier.Add(g);
        for (int d = 1; d < depth && frontier.Count > 0; d++)
        {
            var next = new List<LowFunction>();
            foreach (var f in frontier)
                if (f.Body != null)
                    foreach (var n in f.Body.Nodes())
                        if (n.Op == Opc.Call && n.X is LowFunction g && !g.IsImport && hot.Add(g)) next.Add(g);
            frontier = next;
        }
        return hot;
    }
}
