#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;

namespace Il2Native.IL.Ir;

/// <summary>A value whose address is fixed only when the program's data is laid out (statics, literals, tables): a
/// low constant's symbol (Node.X), the address plus Node.I.</summary>
public interface IAddress { int Address { get; } bool Immortal => false; }

/// <summary>An address known now.</summary>
public sealed class FixedAddress(int a) : IAddress { public int Address { get; } = a; }

/// <summary>A type id as a low constant's symbol: the compiler numbers the types the program needs only at the end
/// (IlCompiler's type ids), and a back end writes that number (<see cref="LowModule.TypeIdMap"/>).</summary>
public sealed class TypeIdRef
{
    public readonly int Id;
    TypeIdRef(int id) { Id = id; }
    static readonly System.Collections.Concurrent.ConcurrentDictionary<int, TypeIdRef> s_all = new();
    public static TypeIdRef Of(int id) => s_all.GetOrAdd(id, i => new TypeIdRef(i));
    public override string ToString() => "type#" + Id;
}

/// <summary>A source position: a file (LowModule.Files) and a line.</summary>
public readonly record struct SourcePos(int File, int Line);

/// <summary>A low function's signature: the low kinds of its parameters and results.</summary>
public sealed class LowSig : IEquatable<LowSig>
{
    public readonly VK[] Params;
    public readonly VK[] Results;
    public LowSig(VK[] p, VK[] r)
    {
        foreach (var k in p) if (k is VK.Void || !LOps.IsLowKind(k)) throw new ArgumentException("a parameter of kind " + k);
        foreach (var k in r) if (k is VK.Void || !LOps.IsLowKind(k)) throw new ArgumentException("a result of kind " + k);
        Params = p; Results = r;
    }
    public VK Result => Results.Length == 0 ? VK.Void : Results[0];
    public bool Equals(LowSig? o) => o is not null && Params.AsSpan().SequenceEqual(o.Params) && Results.AsSpan().SequenceEqual(o.Results);
    public override bool Equals(object? obj) => Equals(obj as LowSig);
    public override int GetHashCode()
    {
        var h = new HashCode();
        foreach (var p in Params) h.Add(p);
        h.Add(-1);
        foreach (var r in Results) h.Add(r);
        return h.ToHashCode();
    }
    public override string ToString() => "(" + string.Join(" ", Params.Select(LowText.KindName)) + ") -> (" + string.Join(" ", Results.Select(LowText.KindName)) + ")";
}

/// <summary>A function of the low stage: a body of low operations, or an import the host provides. Its facts are the
/// middle end's, for the middle end's own passes and for a back end's names and traces; none is a target's.</summary>
public sealed class LowFunction
{
    public string Name;
    public LowSig Sig;
    /// <summary>The body (Stage.Low); null for an import and before the function is lowered.</summary>
    public FBody? Body;
    public string? ImportModule, ImportName;
    public List<string> Exports = [];
    /// <summary>Creation order, for reproducible tie-breaking.</summary>
    public int Order;
    /// <summary>(the module's walks over the call graph, Graph.Index: the function's place in the module's list when last
    /// numbered; read only after checking that place holds it)</summary>
    internal int Place = -1;
    /// <summary>The lowering's own marks, read where a table keyed by the function was (an index on the object, not a lookup): the
    /// specialization variant it is lowered for (null: its method's own entry), and its lowering job's slot (-1: none).</summary>
    public object? Variant;
    public int JobSlot = -1;
    /// <summary>In the module's function table (a delegate's, a virtual slot's or a function pointer's target): its index there.</summary>
    public bool InTable; public int TableIndex = -1;
    /// <summary>In the table because data refers to it (reflection thunks, attribute factories): always live.</summary>
    public bool TableRoot;
    /// <summary>Allocates an object as Rt.AllocObject does (size, type id): the copy of it for one kind of type.</summary>
    public bool IsObjectAlloc;
    public bool IsImport => ImportName != null;
    /// <summary>If set, every call to this function is a call to the target (pure forwarders).</summary>
    public LowFunction? ForwardTo;
    /// <summary>The frame as .NET's StackTrace prints it; null for compiler-internal functions (hidden from traces).</summary>
    public string? FrameName;
    /// <summary>Shared generic code: the generic definition this function is an instantiation of (null: not generic).</summary>
    public string? Family;
    /// <summary>Every type argument of the instantiation is a reference type.</summary>
    public bool RefFamily;
    /// <summary>Compiled from the program's own code (named in the name section; the library's frames are named apart).</summary>
    public bool ProgramCode;
    /// <summary>A body shared by methods whose frame names differ: no frame of its own, its place shown in the frame of the
    /// stub that called it.</summary>
    public bool LendsLines;
    /// <summary>The variables in the function's frame on the shadow stack (offset from the frame's base, size), for the
    /// promotion of frame slots to values; null: no frame, or one that pass must leave alone.</summary>
    public List<(int off, int size)>? FrameSlots;
    public bool NoFramePromotion;
    /// <summary>Marked AggressiveInlining.</summary>
    public bool InlineHint;
    /// <summary>Marked NoInlining: it stays a call, also into its only caller.</summary>
    public bool NoInline;
    /// <summary>The statics' slots (of references) that nothing this function runs can store, each with its type's
    /// initialization flag (null: the type has no initializer).</summary>
    public Dictionary<object, object?>? StableStatics;
    /// <summary>The fields this function's own code stores: a set of FieldHoist (0: not known, 1: none).</summary>
    public int FieldStoreSet;
    /// <summary>Code went into this function whose place among its loops is not known.</summary>
    public bool NoFieldHoist;
    /// <summary>A back end's own index for the function (its place in the output), -1 before one is given.</summary>
    public int Index = -1;
    /// <summary>The builder of the body while it is open (LowBuilder.Finish closes it).</summary>
    public LowBuilder? Builder;
    /// <summary>The low passes' scan of the body (Graph.Scan: whether it throws, whom it calls), for the body it was made of;
    /// a pass that changes the body in place lets it go (Graph.Touch). Read again only when it is gone or the body is another.</summary>
    public LowCallScan? CallScan;
    /// <summary>How many times the low passes let the body's scan go (Graph.Touch): a fact a pass made of the body holds while this and
    /// the body are what they were when it was made.</summary>
    public int Edits;
    /// <summary>What lowering the function's method took (its shape, plan and code; Stopwatch ticks, 0: not lowered from IL): IL2NATIVE_TIMES
    /// reports the share of it the functions merged as identical at the low passes' start had (LowPasses.Run).</summary>
    public long LowerTicks;
    /// <summary>No root reaches the function at the low passes' start (LowModule.MarkDead, the back end's rule for which functions
    /// are live): the optimising passes leave it as lowering made it; the back end drops it unless a pass called it since.</summary>
    public bool Dead;
    /// <summary>No pass calls it by its name (a specialization variant: lowering names it by its slot only), so its name does not make
    /// it a root of MarkDead (RuntimeRoot): it is live only when live code names it.</summary>
    public bool NotByName;
    /// <summary>What the low passes look for in a callee by its name, found once (Opt/Roles.cs); 0 before.</summary>
    public int RoleBits;
    /// <summary>The body taken away (a new one is built in its place).</summary>
    public void ResetBody() { Body = null; Builder = null; }
    /// <summary>The body given to another function of the same signature (this one gets a new body).</summary>
    public void MoveBodyTo(LowFunction to)
    {
        Builder?.Finish();
        if (!to.Sig.Equals(Sig)) throw new InvalidOperationException($"{Name}'s body to {to.Name}, of another signature");
        to.Body = Body; to.Builder = null;
        if (Body != null) Body.Function = to;
        Body = null;
    }
    public LowFunction(string name, LowSig sig) { Name = name; Sig = sig; }
    public override string ToString() => Name;
}

/// <summary>What one body holds for the whole-module facts (Graph.Scan): whether it throws itself (a throw, a rethrow, an
/// indirect call; an import), and the functions it calls directly, in the body's order. Made for one body (Body).</summary>
/// <summary>The scan is also the body's mark of being unchanged: a fact made of the body while its scan is the function's
/// (LowFunction.CallScan, this object) holds for as long as it stays so, since every pass that changes a body in place lets the scan
/// go (Graph.Touch) and a body put in another's place is not the scan's (Body). Such facts are kept on the scan below and go with it.
/// (IL2NATIVE_VALIDATE checks every kept one against the body after each step of the low passes: LowPasses.Verify.)</summary>
public sealed class LowCallScan(FBody? body, bool throws, LowFunction[] calls, LowFunction[]? others = null)
{
    public readonly FBody? Body = body;
    public readonly bool Throws = throws;
    public readonly LowFunction[] Calls = calls;
    /// <summary>The functions the body names other than by the direct calls in Calls (a function's constant, a phi's; null: none): with
    /// Calls, every function MarkDead's rule finds in the body (ME-S1: the back end's second mark reads the kept scans).</summary>
    public readonly LowFunction[]? Others = others;
    /// <summary>Graph.LoopCalls' answer for the body (null: no call in a loop), once LoopCallsMade.</summary>
    public List<LowFunction>? LoopCalls;
    public bool LoopCallsMade;
    /// <summary>Forwards.MergeIdenticalBodies' key of the body (its hash and, once made, its numbers), for one table of symbols.</summary>
    public object? MergeKey;
    /// <summary>The inliner's measures of the body as a callee (Inliner.Decide).</summary>
    public object? InlineMeasures;
}

/// <summary>A global variable of the low stage (the stack pointer, a flag, a thread's slot).</summary>
/// <summary>The globals the runtime's code agrees on with the target's ABI.</summary>
public enum LowGlobalRole { None, StackPointer }

public sealed class LowGlobal
{
    public string Name; public VK Kind; public bool Mutable; public long Init; public int Index = -1;
    public string? Export;
    /// <summary>What the runtime keeps in it, for the back end to give the target's form (a WASM side module finds
    /// the stack pointer by its ABI name).</summary>
    public LowGlobalRole Role;
    public LowGlobal(string name, VK kind, bool mutable, long init) { Name = name; Kind = kind; Mutable = mutable; Init = init; }
    public override string ToString() => Name;
}

/// <summary>A kind of exception the low stage throws and catches, with the values it carries (the runtime's: the
/// exception object's address).</summary>
public sealed class LowTag
{
    public LowSig Sig; public int Index = -1; public string Name;
    /// <summary>The kind's export name, or null.</summary>
    public string? Export;
    public LowTag(string name, LowSig sig) { Name = name; Sig = sig; }
    public override string ToString() => Name;
}

/// <summary>A passive data segment: bytes the program copies into memory on demand (LOp.MemoryInit) and then drops
/// (LOp.DataDrop).</summary>
public sealed class LowData
{
    public List<byte> Bytes = [];
    public int Index;
}

/// <summary>A named section of metadata the output carries (the frames' names, a version, a plugin's data).</summary>
public sealed class LowSection(string name, byte[] data)
{
    public string Name { get; } = name;
    public byte[] Data { get; } = data;
}

/// <summary>The low stage's module: every function, global, exception kind, data and section of the program, and the
/// facts of the whole program its passes read. It is what the middle end hands a back end (SPEC 2), and the only thing
/// a back end reads.</summary>
public sealed class LowModule
{
    public readonly List<LowFunction> Functions = [];
    public readonly List<LowGlobal> Globals = [];
    public readonly List<LowTag> Tags = [];
    public readonly List<LowData> Data = [];
    public readonly List<LowSection> Sections = [];
    /// <summary>The function table: the targets of indirect calls, by index.</summary>
    public readonly List<LowFunction> Table = [];
    /// <summary>The linear memory: imported from MemoryModule.MemoryName, in pages of 64 KiB, shared between threads.</summary>
    public string MemoryModule = "env", MemoryName = "memory";
    public int MemoryMinPages = 256, MemoryMaxPages = 16384;
    public bool MemoryShared = true;
    /// <summary>When set, the function table is exported under this name and has no greatest size.</summary>
    /// <summary>The host gets the function table (a module embedded by a host: the function pointers it is handed
    /// and hands back); the back end exports it under the target's name.</summary>
    public bool ExportTable;
    /// <summary>The program can start threads.</summary>
    public bool UsesThreads = true;
    /// <summary>False: no count fast paths (a checked build's counts check every object).</summary>
    public bool CountFastPaths = true;
    /// <summary>The bytes a pointer takes on the target (layouts are computed for it).</summary>
    public int PointerSize = 4;

    /// <summary>The program's source files (by index), and the source positions low nodes name (Node.Pos): a file and
    /// a line, by index. A back end writes them in its debug information and source map.</summary>
    public readonly List<string> Files = [];
    public readonly List<SourcePos> Positions = [];
    /// <summary>Inlined calls (Node.Scope): the scope around, the function inlined (a holder with its frame name) and
    /// the call's position. Entry 0 is none.</summary>
    public readonly List<(int parent, LowFunction fn, int pos)> InlineScopes = [default];
    readonly Dictionary<(int, object, int), int> _inlineScopeIds = [];
    readonly Dictionary<(string, bool), LowFunction> _scopeHolders = [];

    /// <summary>A scope for code of <paramref name="fn"/> inlined at <paramref name="pos"/> inside <paramref name="parent"/>.
    /// The exact instances of one generic definition share a holder by frame name, so their bodies stay alike for shared code.</summary>
    public int InlineScope(int parent, LowFunction fn, int pos)
    {
        var hk = (fn.FrameName ?? fn.Name, fn.ProgramCode);
        if (parent >= 0 && _inlineScopeIds.TryGetValue((parent, hk, pos), out int id)) return id;
        // (a function's pass on the pool: a scope of its own, negative, numbered at the join in list order: ResolveScopes)
        if (t_scopes is { } log)
        {
            if (log.Ids.TryGetValue((parent, hk, pos), out id)) return id;
            log.Made.Add((parent, fn, pos));
            return log.Ids[(parent, hk, pos)] = -log.Made.Count;
        }
        AssertNotInJob("inline scope");
        if (!_scopeHolders.TryGetValue(hk, out var holder))
            _scopeHolders[hk] = holder = new LowFunction("inline frame " + hk.Item1, new LowSig([], [])) { FrameName = hk.Item1, ProgramCode = hk.Item2 };
        InlineScopes.Add((parent, holder, pos));
        return _inlineScopeIds[(parent, hk, pos)] = InlineScopes.Count - 1;
    }

    /// <summary>The functions no root reaches, marked Dead (the back end's rule, WasmModule.Encode: roots are the exported
    /// functions and the table's roots; a live function's calls and function constants, and a forwarder's target, are live).
    /// Read right after lowering's join, before the passes: a dead function is not optimised; and again before the back end
    /// translates (a function a pass called since is live). Returns how many are dead.</summary>
    public int MarkDead(bool keepScans = false) => MarkDead(keepScans, false);

    /// <summary>MarkDead again on the final bodies (the back end's mark, ME-S1): each body's references read from its kept scan when the
    /// scan is the body's (LowFunction.CallScan: every pass that changes a body in place lets it go, Graph.Touch), so only the bodies changed
    /// since their last scan are walked, and those keep their new scan.</summary>
    public int MarkDeadAgain() => MarkDead(true, true);

    int MarkDead(bool keepScans, bool reuse)
    {
        var fns = Functions;
        var live = Reachable(keepScans, reuse);
        int dead = 0;
        for (int i = 0; i < fns.Count; i++) { fns[i].Dead = !live[i] && !fns[i].IsImport; if (fns[i].Dead) dead++; }
        DeadMarked?.Invoke();
        return dead;
    }

    /// <summary>Run each time the dead functions are marked (at the low passes' start and again before the back end translates):
    /// lowering's check that no live function is a slot whose job never ran (IlCompiler.CheckDemand).</summary>
    public Action? DeadMarked;

    /// <summary>Which functions (by index in <see cref="Functions"/>) a root reaches, MarkDead's rule, without marking them.</summary>
    /// <summary>keepScans (the low passes' start): each body's scan (Graph.Scan: whether it throws, whom it calls) made in the same
    /// walk and kept on its function (LowFunction.CallScan).</summary>
    public bool[] Reachable(bool keepScans = false) => Reachable(keepScans, false);

    /// <summary>reuse: a body whose kept scan is its own (CallScan.Body) is not walked: its references are the scan's Calls and Others.</summary>
    bool[] Reachable(bool keepScans, bool reuse)
    {
        var fns = Functions;
        var refs = new List<LowFunction>?[fns.Count];
        var kept = reuse ? new LowCallScan?[fns.Count] : null;
        Work.Each(fns.Count, i =>
        {
            if (fns[i].Body is not { } body) return;
            if (kept != null && fns[i].CallScan is { } cs && cs.Body == body) { kept[i] = cs; return; }
            List<LowFunction>? l = null, calls = null, others = null;
            bool throws = fns[i].IsImport;
            foreach (var b in body.Blocks)
            {
                foreach (var n in b.Phis) if (n.X is LowFunction g) { (l ??= []).Add(g); (others ??= []).Add(g); }
                foreach (var n in b.Code)
                {
                    if (n.X is LowFunction g) (l ??= []).Add(g);
                    // (Graph.Scan's rule)
                    if (n.Op is Opc.Throw or Opc.Rethrow or Opc.CallI) { throws = true; if (n.X is LowFunction o) (others ??= []).Add(o); }
                    else if (n.Op == Opc.Call && n.X is LowFunction c) (calls ??= []).Add(c);
                    else if (n.X is LowFunction o) (others ??= []).Add(o);
                }
            }
            refs[i] = l;
            if (keepScans) fns[i].CallScan = new LowCallScan(body, throws, calls == null ? [] : calls.ToArray(), others?.ToArray());
        });
        var index = new Dictionary<LowFunction, int>(fns.Count);
        for (int i = 0; i < fns.Count; i++) index[fns[i]] = i;
        var live = new bool[fns.Count];
        var work = new Stack<int>();
        void Reach(LowFunction g) { if (index.TryGetValue(g, out int k) && !live[k]) { live[k] = true; work.Push(k); } }
        // (the functions the module's own facts name are roots too, and the runtime's and the destructions, which a pass may
        // call later by name or by a type's id (LeafReleases, RcFastPaths, NullChecks.ExpandAll, Fresh): one called then is
        // optimised as before)
        for (int i = 0; i < fns.Count; i++)
            if (fns[i].Exports.Count > 0 || fns[i].TableRoot || !fns[i].NotByName && RuntimeRoot(fns[i].Name)) Reach(fns[i]);
        foreach (var g in new[] { ReleaseFn, FreeFn, FreeFixedFn }) if (g != null) Reach(g);
        while (work.Count > 0)
        {
            int i = work.Pop();
            if (fns[i].ForwardTo is { } to) Reach(to);
            if (refs[i] is { } l) foreach (var g in l) Reach(g);
            else if (kept?[i] is { } s)
            {
                foreach (var g in s.Calls) Reach(g);
                if (s.Others is { } os) foreach (var g in os) Reach(g);
            }
        }
        return live;
    }

    /// <summary>A function the low passes may call by name (the runtime's, a destruction, a count): a root of MarkDead.</summary>
    public static bool RuntimeRoot(string name)
    {
        int at = name.Length > 0 && name[0] == '[' ? name.IndexOf(']') + 1 : 0;
        return string.CompareOrdinal(name, at, "Il2Native.Runtime.", 0, 18) == 0 || name.StartsWith("rt.", StringComparison.Ordinal)
            || name.StartsWith("destroy ", StringComparison.Ordinal) || name.StartsWith("count ", StringComparison.Ordinal);
    }

    /// <summary>The inline scopes one function's pass made on a worker (the module's table is not written there): local ids -1,
    /// -2, ... in the order asked; a parent below 0 is one of them.</summary>
    public sealed class ScopeLog
    {
        internal readonly List<(int parent, LowFunction fn, int pos)> Made = [];
        internal readonly Dictionary<(int, object, int), int> Ids = [];
        public bool Any => Made.Count > 0;
    }
    [ThreadStatic] static ScopeLog? t_scopes;

    /// <summary>Runs <paramref name="pass"/> with this thread's new inline scopes kept apart; returns them (null: none).</summary>
    public static ScopeLog? WithLocalScopes(Action pass)
    {
        var log = new ScopeLog();
        var outer = t_scopes;
        t_scopes = log;
        try { pass(); }
        finally { t_scopes = outer; }
        return log.Any ? log : null;
    }

    /// <summary>A function's local scopes made the module's (one thread, the functions in list order, so the numbers do not
    /// depend on which worker ran first), and its nodes renumbered.</summary>
    public void ResolveScopes(FBody body, ScopeLog log)
    {
        var map = new int[log.Made.Count];
        for (int i = 0; i < map.Length; i++)
        {
            var (parent, fn, pos) = log.Made[i];
            map[i] = InlineScope(parent < 0 ? map[-parent - 1] : parent, fn, pos);
        }
        foreach (var b in body.Blocks)
        {
            foreach (var n in b.Phis) if (n.Scope < 0) n.Scope = map[-n.Scope - 1];
            foreach (var n in b.Code) if (n.Scope < 0) n.Scope = map[-n.Scope - 1];
        }
        foreach (var a in body.Args) if (a.Scope < 0) a.Scope = map[-a.Scope - 1];
    }

    /// <summary>The module's number for each internal type id.</summary>
    public Func<int, int>? TypeIdMap;
    /// <summary>Whether a trace shows the line of a source position (the program's own files). Null: every one.</summary>
    public Func<int, bool>? PosShown;
    public LowGlobal? StackPointer;
    public LowGlobal? StackLo;
    /// <summary>The release function, and for a type's id the destruction of its objects when that only frees them.</summary>
    public LowFunction? ReleaseFn;
    public Func<int, LowFunction?>? LeafDestroy;
    public Func<int, LowFunction?>? FlatDestroy;
    public LowFunction? FreeFn, FreeFixedFn;
    /// <summary>Shared generic code's canonical forms (the constant-sharing pass).</summary>
    public Func<bool, LowFunction>? Canon;
    /// <summary>Called with the functions once the middle end's module passes are done.</summary>
    public Action<IEnumerable<LowFunction>>? AfterOptimize;
    /// <summary>Check every body with the verifier between the passes (a checked build, IL2NATIVE_VALIDATE=1).</summary>
    public bool ValidateAlways;
    public readonly List<string> ValidationProblems = [];

    /// <summary>Set on a thread while it runs a lowering job (IL/Lower/LowerJobs.cs): the module is not written there; a debug
    /// build checks it (the job's functions, slots and scopes are made at the join).</summary>
    [ThreadStatic] public static bool JobThread;

    /// <summary>The check, in every build: the module is not written in a lowering job.</summary>
    static void AssertNotInJob(string what, string? detail = null)
    {
        if (JobThread) throw new InvalidOperationException($"the module written in a lowering job ({what}{detail}): it is written at the join");
    }

    public LowFunction AddFunction(string name, LowSig sig) => AddFunction(new LowFunction(name, sig));

    /// <summary>A function made beforehand (its declaration made on another thread) added to the module now, in this order.</summary>
    public LowFunction AddFunction(LowFunction f)
    {
        AssertNotInJob("function ", f.Name);
        f.Order = Functions.Count;
        Functions.Add(f);
        return f;
    }

    public LowFunction AddImport(string module, string name, string debugName, LowSig sig)
    {
        var f = AddFunction(debugName, sig);
        f.ImportModule = module; f.ImportName = name;
        return f;
    }

    public int TableSlot(LowFunction f)
    {
        if (!f.InTable) AssertNotInJob("table slot of ", f.Name);
        if (!f.InTable) { f.InTable = true; f.TableIndex = Table.Count; Table.Add(f); }
        return f.TableIndex;
    }

    /// <summary>Every body still open finished (LowBuilder.Finish): what lowering built is complete.</summary>
    public void FinishBodies()
    {
        // (a function made and never given code is empty: it returns at once, as a body with no operations does)
        // (each body closed and its unreachable blocks pruned alone on the pool: a builder writes its own function and body only. The
        // nodes it makes take their hashes from the function's own seed (BodySeed), not from a thread's running sequence, so they are
        // the same whichever worker closes the body)
        var fns = Functions;
        Work.Each(fns.Count, i =>
        {
            var f = fns[i];
            if (f.Builder == null && (f.Body != null || f.IsImport || f.ForwardTo != null)) return;
            int old = HashSeq.Seed(BodySeed(i, 0));
            try
            {
                if (f.Builder == null) new LowBuilder(f);
                if (f.Builder is { } b && b.FinishCode()) LowBuilder.Prune(b.Body);
            }
            finally { HashSeq.Restore(old); }
        }, per: 64);
    }

    /// <summary>The node-hash seed (HashSeq.Seed) of a step that makes nodes in the body of the function at <paramref name="index"/> on
    /// any worker (FinishBodies, lowering's try exits' spill): a function of the function's place and the step alone, 2^15 nodes apart.</summary>
    public static int BodySeed(int index, int step) => unchecked(((index + 1) << 16) + (step << 15) + 0x5bd1);

    /// <summary>Checks every body against the low stage's rules (Low/Verifier.cs); the problems are the build's errors.</summary>
    public void Verify(string when)
    {
        // (each function alone, on every core; the problems in the functions' order)
        var found = new string?[Functions.Count];
        Work.Each(found.Length, i =>
        {
            var f = Functions[i];
            if (!f.IsImport && f.ForwardTo == null && f.Body != null) found[i] = LowVerifier.Check(f, this);
        });
        int n = 0;
        foreach (var problem in found) if (problem != null && n++ < 60) ValidationProblems.Add($"invalid low code ({when}): {problem}");
    }

    public static string EscapeLoneSurrogates(string s)
    {
        System.Text.StringBuilder? b = null;
        for (int i = 0; i < s.Length; i++)
        {
            char c = s[i];
            bool lone = char.IsHighSurrogate(c) ? !(i + 1 < s.Length && char.IsLowSurrogate(s[i + 1])) : char.IsLowSurrogate(c) && !(i > 0 && char.IsHighSurrogate(s[i - 1]));
            if (lone) { b ??= new System.Text.StringBuilder(s, 0, i, s.Length + 8); b.Append("\\u").Append(((int)c).ToString("x4")); }
            else b?.Append(c);
        }
        return b?.ToString() ?? s;
    }
}

