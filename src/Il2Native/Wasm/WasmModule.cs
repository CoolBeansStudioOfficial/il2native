using System.Text;

namespace Il2Native.Wasm;

internal sealed class WasmModule
{
    public readonly List<WasmFunction> Functions = [];
    public readonly List<WasmGlobal> Globals = [];
    public readonly List<WasmTag> Tags = [];
    public readonly List<DataSegment> Data = [];
    public readonly List<CustomSection> CustomSections = [];
    public readonly List<WasmFunction> Table = [];
    public string MemoryModule = "env", MemoryName = "memory";
    public int MemoryMinPages = 256, MemoryMaxPages = 16384;
    public bool MemoryShared = true;
    /// <summary>When set, the function table is exported under this name and has no greatest size: a host that embeds the
    /// module calls the program's function pointers through it and puts its own functions in it (an engine's callback
    /// table handed to the program as function pointers).</summary>
    public string? TableExport;
    /// <summary>The program can start threads (another thread may drop a reference this one reads).</summary>
    public bool UsesThreads = true;
    /// <summary>False: no count fast paths (IL/Opt/RcFastPaths.cs): a checked build's counts check for a poisoned object, a watched address's count is logged, in rt.retain and rt.release.</summary>
    public bool CountFastPaths = true;

    public WasmFunction AddFunction(string name, FuncType type)
    {
        var f = new WasmFunction(name, type) { Order = Functions.Count };
        Functions.Add(f);
        return f;
    }

    public WasmFunction AddImport(string module, string name, string debugName, FuncType type)
    {
        var f = AddFunction(debugName, type);
        f.ImportModule = module; f.ImportName = name;
        return f;
    }

    /// <summary>For an internal error's message: the shortest chain of calls from a root to the function.</summary>
    string WhyLive(WasmFunction target)
    {
        var parent = new Dictionary<WasmFunction, WasmFunction?>();
        var q = new Queue<WasmFunction>();
        foreach (var f in Functions) if (f.Exports.Count > 0 || f.TableRoot) { parent[f] = null; q.Enqueue(f); }
        while (q.Count > 0)
        {
            var f = q.Dequeue();
            if (f == target) break;
            if (f.ForwardTo != null && parent.TryAdd(f.ForwardTo, f)) q.Enqueue(f.ForwardTo);
            foreach (var ins in f.Body)
                if (ins.Ref is WasmFunction g && parent.TryAdd(g, f)) q.Enqueue(g);
        }
        var sb = new System.Text.StringBuilder();
        for (var f = parent.GetValueOrDefault(target); f != null; f = parent.GetValueOrDefault(f)) sb.Append(", called by ").Append(f.Name);
        return sb.ToString();
    }

    static readonly List<(int, string)>? s_sizes = Environment.GetEnvironmentVariable("IL2NATIVE_SIZES") == "1" ? [] : null;
    /// <summary>IL2NATIVE_SIZES_FILE=path: every function's encoded body size and name, one per line (a size report).</summary>
    /// <summary>A report line with each lone surrogate (a name can hold one) written as \uXXXX, so that the report files encode.</summary>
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

    static readonly List<string>? s_sizesFile = Environment.GetEnvironmentVariable("IL2NATIVE_SIZES_FILE") is { Length: > 0 } ? [] : null;
    static readonly string? s_dump = Environment.GetEnvironmentVariable("IL2NATIVE_DUMP") is { Length: > 0 } d ? d : null;
    /// <summary>The module's number for each internal type id (Driver.AssignTypeIds).</summary>
    public Func<int, int>? TypeIdMap;
    readonly HashSet<int> _deadTable = [];
    WasmFunction? _tableTrap;

    public int TableSlot(WasmFunction f)
    {
        if (!f.InTable) { f.InTable = true; f.TableIndex = Table.Count; Table.Add(f); }
        return f.TableIndex;
    }

    /// <summary>One emitted instruction that has a source position: absolute byte offset in the module.</summary>
    public readonly record struct LineEntry(int Offset, int Pos);

    /// <summary>Type-check every function (Validator) in Encode: a checked build (CompileOptions.Checked) and
    /// IL2NATIVE_VALIDATE=1. The problems found are the build's errors (ValidationProblems).</summary>
    public bool ValidateAlways;
    /// <summary>Whether a trace shows the line of a source position (the program's own files; .NET shows none for the
    /// library's frames). Null: every position counts.</summary>
    public Func<int, bool>? PosShown;
    public readonly List<string> ValidationProblems = [];

    void Validate(string when)
    {
        // (each function alone, on every core; the problems in the functions' order)
        var found = new string?[Functions.Count];
        Il2Native.IL.Ir.Work.Each(found.Length, k => { var g = Functions[k]; if (!g.IsImport && g.ForwardTo == null) found[k] = Validator.Check(g, Globals); });
        int n = 0;
        for (int k = 0; k < found.Length; k++)
        {
            var f = Functions[k];
            if (found[k] is { } problem && n++ < 60)
            {
                ValidationProblems.Add($"invalid code ({when}): {problem}");
                // (IL2NATIVE_DUMP_INVALID=name: the body of such a function, to see what was made)
                if (Environment.GetEnvironmentVariable("IL2NATIVE_DUMP_INVALID") is { } di && (f.FrameName ?? f.Name).Contains(di))
                    for (int i = 0; i < f.Body.Count; i++) Console.Error.WriteLine($"  {i}: {f.Body[i]}");
            }
        }
    }

    public sealed class Encoded
    {
        public byte[] Bytes = [];
        public List<LineEntry> Lines = [];
        /// <summary>Where an instruction that can be a frame's position in a trace (a call, a throw) lies in inlined
        /// code: its absolute byte offset in the module, and its inline scope.</summary>
        public List<(int Offset, int Scope)> Inlines = [];
        public List<WasmFunction> FunctionOrder = [];
    }

    /// <summary>One body's own may-throw facts (ComputeMayThrow's rule), kept on the function: made right after the peephole pass, in the
    /// same trip through the pool, so the whole module is not walked again for them (ME-S1).</summary>
    /// <summary>A body's peephole pass and the facts the may-throw summary reads off it after (ScanThrows): each body's own, one after the
    /// other in the same trip (on the pool right after a translated body is made, LowTranslation.Run; in Encode for the others).</summary>
    internal static void Tidy(WasmFunction f)
    {
        Peephole.Run(f);
        ScanThrows(f);
        f.Tidied = true;
    }

    static void ScanThrows(WasmFunction f)
    {
        bool t = f.IsImport, copies = false;
        List<WasmFunction>? calls = null;
        foreach (var ins in f.Body)
        {
            if (ins.Op is Op.Throw or Op.ThrowRef or Op.CallIndirect) t = true;
            else if (ins.Op == Op.Call && ins.Ref is WasmFunction g) (calls ??= []).Add(g);
            else if (ins.Op == Op.MemoryCopy) copies = true;
        }
        f.ThrowsHere = t;
        f.CallsHere = calls?.ToArray();
        f.CopiesHere = copies;
    }

    /// <summary>The functions an exception can leave: those that throw (or rethrow), call indirectly, are imports
    /// (the host may throw), or call one that can. Each body's own facts are the ones ScanThrows kept after the peephole pass (the bodies
    /// have not changed since); an import's are its being one.</summary>
    HashSet<WasmFunction> ComputeMayThrow()
    {
        var may = new HashSet<WasmFunction>();
        var callers = new Dictionary<WasmFunction, List<WasmFunction>>();
        var work = new Stack<WasmFunction>();
        foreach (var f in Functions)
        {
            bool t = f.IsImport || f.ThrowsHere;
            if (f.CallsHere is { } cs0)
                foreach (var g in cs0)
                {
                    if (!callers.TryGetValue(g, out var l)) callers[g] = l = [];
                    l.Add(f);
                }
            if (f.ForwardTo != null) { if (!callers.TryGetValue(f.ForwardTo, out var l)) callers[f.ForwardTo] = l = []; l.Add(f); }
            if (t && may.Add(f)) work.Push(f);
        }
        while (work.Count > 0)
            if (callers.TryGetValue(work.Pop(), out var cs))
                foreach (var c in cs) if (may.Add(c)) work.Push(c);
        return may;
    }

    /// <summary>Runs on the optimized bodies before they are encoded (measurement: IL2NATIVE_COUNT_RC's site counters).</summary>
    public Action<IEnumerable<WasmFunction>>? AfterOptimize;
    public WasmGlobal? StackPointer;
    /// <summary>The lowest address of the running thread's stack (Frames.cs).</summary>
    public WasmGlobal? StackLo;

    /// <summary>The calls the compiler inlined whose method is a frame of a stack trace (IL/Opt/Inliner.cs): the scope the call
    /// was in (0: the function's own code), the method, and the call's source position. An instruction's Inl names
    /// the innermost; the engine rebuilds the frames from the table Encode makes of them (il2native.inline).
    /// A scope is what a trace shows of it, the frame name (taken when the scope is made, on a holder of its own: a
    /// function made a stub later loses its name) at a position: the exact instances of one generic definition inline
    /// their siblings under one name (.NET prints `List`1.Grow`, not the type arguments), so their bodies carry the same
    /// scopes and stay alike for ShareConstants.</summary>
    public readonly List<(int parent, WasmFunction fn, int pos)> InlineScopes = [default];
    readonly Dictionary<(int, (string, bool), int), int> _inlineScopeIds = [];
    readonly Dictionary<(string, bool), WasmFunction> _scopeHolders = [];
    public int InlineScope(int parent, WasmFunction fn, int pos)
    {
        // (a frame name and whether it is the program's: one method name in the program and in a library, two holders)
        var key = (fn.FrameName ?? fn.Name, fn.ProgramCode);
        if (_inlineScopeIds.TryGetValue((parent, key, pos), out int id)) return id;
        if (!_scopeHolders.TryGetValue(key, out var holder))
            _scopeHolders[key] = holder = new WasmFunction("inline frame " + key.Item1, new FuncType([], [])) { FrameName = key.Item1, ProgramCode = key.Item2 };
        fn = holder;
        InlineScopes.Add((parent, fn, pos));
        return _inlineScopeIds[(parent, key, pos)] = InlineScopes.Count - 1;
    }


    static readonly bool s_times = Environment.GetEnvironmentVariable("IL2NATIVE_TIMES") == "1";
    readonly System.Diagnostics.Stopwatch _encClock = new();
    /// <summary>IL2NATIVE_TIMES=1: the encoder's own steps, milliseconds since the last.</summary>
    void Step(string what) { if (!s_times) return; var now = Environment.CpuUsage.TotalTime; Console.Error.WriteLine($"      {_encClock.ElapsedMilliseconds,6} ms  encode: {what}  (cpu {(now - _encCpu).TotalMilliseconds:F0} ms)"); _encCpu = now; _encClock.Restart(); }
    TimeSpan _encCpu;

    /// <summary>From how many functions such a pass runs on several threads (IL2NATIVE_PARALLEL_FROM; 1 to check that a
    /// small program's module is the same either way).</summary>
    static readonly int s_parallelFrom = int.TryParse(Environment.GetEnvironmentVariable("IL2NATIVE_PARALLEL_FROM"), out var pf) && pf > 0 ? pf : 256;

    /// <summary>Runs a pass over every function that is not an import, on several threads. Only for a pass that reads
    /// and writes the one function it is given (its body and locals), and of the others no more than what no pass
    /// changes (their names, types, whether they are imports): then each function ends the same whatever order the
    /// functions are done in, and the module is the one a loop over them in order makes. Locals' per-thread settings
    /// (Locals.MayThrow, Threads) are this thread's on each. An exception is the one the loop in order
    /// would have met first.</summary>
    static readonly Il2Native.IL.Ir.Work.PerWorker<Writer> s_bodyWriter = new(() => new Writer());
    static readonly Il2Native.IL.Ir.Work.PerWorker<List<(int n, ValType t)>> s_runs = new(() => []);

    internal void EachFunction(Action<WasmFunction> pass)
    {
        var fns = Functions;
        int n = fns.Count;
        if (n < s_parallelFrom)
        {
            foreach (var f in fns) if (!f.IsImport) pass(f);
            return;
        }
        var mayThrow = Locals.MayThrow; bool threads = Locals.Threads;
        // (the large bodies first: Work.HeavyFirst)
        var heavy = Il2Native.IL.Ir.Work.HeavyFirst(n, i => fns[i].IsImport ? 0 : fns[i].Body.Count, WasmBackEnd.HeavyBody);
        // (the compile's pool, ME-C.1; the per-thread settings set on the worker for each function)
        Il2Native.IL.Ir.Work.Each(n, k =>
        {
            var f = fns[heavy?[k] ?? k];
            if (f.IsImport) return;
            var (m0, t0) = (Locals.MayThrow, Locals.Threads);
            Locals.MayThrow = mayThrow; Locals.Threads = threads;
            try { pass(f); }
            finally { Locals.MayThrow = m0; Locals.Threads = t0; }
        });
    }

    public Encoded Encode(bool optimize)
    {
        _encClock.Restart();
        if (s_times) _encCpu = Environment.CpuUsage.TotalTime;
        bool validate = ValidateAlways || Environment.GetEnvironmentVariable("IL2NATIVE_VALIDATE") == "1";
        if (validate) Validate("before optimization");
        if (optimize)
        {
            // (the forwarders, the merge of identical bodies, the inlining and the frame promotion are the middle end's:
            // IL/Opt, before the module is translated)
            // (the branches on constants are the middle end's too: IL/Opt/ConstBranches.cs)
            // (each body's may-throw facts made right after its peephole, in the same trip: ComputeMayThrow reads them, ScanThrows)
            // (a body translated from the low form had both on the pool right after its translation, Tidied: LowTranslation.Run)
            EachFunction(f => { if (!f.Tidied) Tidy(f); });
            Step("peephole");
            // (the checks of a type's initialization and the null checks that follow another are the middle end's:
            // IL/Opt/InitChecks.cs, NullChecks.cs)
            Locals.MayThrow = ComputeMayThrow();
            Locals.Threads = UsesThreads;
            // (the copies of a size known only when running go through a helper of this back end's: made here, after the may-throw
            // summary (it calls nothing), when a body has one; each body's copies are its calls in the trip below, SmallBlocks.Variable)
            var copy = SmallBlocks.Helper(this);
            // (one trip through the pool for what is each function's own from here: its locals (not the helper's, made after the
            // summary), its copies, its cold exits, the last tidy and the locals' final coalescing, in that order for each)
            try
            {
                EachFunction(f =>
                {
                    if (f != copy)
                        try { Locals.Run(f); }
                        catch (Exception e) when (e is not InvalidOperationException) { throw new InvalidOperationException($"locals of {f.Name}: {e.Message}", e); }
                    // (the variables that hold one constant, and the branches on them, are the middle end's:
                    // Graph.ConstLocals, IL/Opt/ConstBranches.cs)
                    // (the index checks a loop's own condition has made are the middle end's: IL/Ir/BoundsFacts.cs, on
                    // the high stage, which proves an access in range before lowering writes its check)
                    // (the copies and fills of constant size are loads and stores in the middle end: IL/Opt/SmallBlocks.cs)
                    if (copy != null && f.CopiesHere) SmallBlocks.Variable(f, copy);
                    // (the calls of a count's other path, outside the loop that counts: ColdExits.cs)
                    ColdExits.Run(f);
                    // (the last tidy, then the locals that are never live at once share one, Locals.Coalesce)
                    // (the coalescing reads the may-throw summary as Locals.Run does: a call of a function no exception leaves is no edge to a
                    // handler. Its own trip came after the summary was let go before, every call then an edge: hello one local fewer)
                    if (f.ForwardTo == null) { Peephole.FinalTidy(f); Locals.Final(f); }
                });
            }
            finally { Locals.MayThrow = null; }
            Step("locals, copies, cold exits, final tidy, locals final");
            // (the inliner's later rounds, the releases written out, the stores into fresh objects, the frames' second round,
            // the loads a loop repeats, the null checks once more, a conditional step without a branch, the float stores' NaN,
            // the calls that never come back and the bodies that differ only in constants are the middle end's, IL/Opt)
            // (the measuring hook reads the final bodies: the last tidy and the coalescing change no call)
            AfterOptimize?.Invoke(Functions.Where(f => !f.IsImport));
            if (validate) Validate("after optimization");
        }
        // (a frame is taken, checked against the stack's end and cleared by one function: Frames.cs)
        if (StackPointer != null && StackLo != null) Frames.Run(this, StackPointer, StackLo);
        Step("frames");
        // (threads: each access the engine checks against the memory's size, after the thread has learnt that size)
        if (UsesThreads) MemSync.Run(this);
        Step("memory size");
        // Which functions are live: exported, in the table, or called from a live function.
        var live = new HashSet<WasmFunction>();
        var work = new Stack<WasmFunction>();
        // (a table entry is live when live code loads its index, or data refers to it)
        foreach (var f in Functions) if (f.Exports.Count > 0 || f.TableRoot) { live.Add(f); work.Push(f); }
        var callCounts = new Dictionary<WasmFunction, int>();
        while (work.Count > 0)
        {
            var f = work.Pop();
            foreach (var ins in f.Body)
                if (ins.Op == Op.Call && ins.Ref is WasmFunction g)
                {
                    callCounts[g] = callCounts.GetValueOrDefault(g) + 1;
                    if (live.Add(g)) work.Push(g);
                }
                else if (ins.Op == Op.I32Const && ins.Ref is WasmFunction t && live.Add(t)) work.Push(t);
        }
        // table entries no live code can load: one trap in their place (indices stay as they are)
        if (Table.Any(f => !live.Contains(f)))
        {
            var t0 = Table.First(f => !live.Contains(f));
            var trap = new WasmFunction("table trap", t0.Type) { Order = int.MaxValue };
            trap.Body.Add(new Instr { Op = Op.Unreachable, Pos = -1 });
            Functions.Add(trap);
            live.Add(trap);
            for (int i = 0; i < Table.Count; i++)
                if (!live.Contains(Table[i])) { _deadTable.Add(i); }
            _tableTrap = trap;
        }

        var imports = Functions.Where(f => f.IsImport && live.Contains(f)).ToList();
        var defined = Functions.Where(f => !f.IsImport && live.Contains(f))
            .OrderByDescending(f => callCounts.GetValueOrDefault(f)).ThenBy(f => f.Order).ToList();
        int idx = 0;
        foreach (var f in imports) f.Index = idx++;
        foreach (var f in defined) f.Index = idx++;

        // Globals: most used first (all are defined, none imported).
        var gUse = new Dictionary<WasmGlobal, int>();
        foreach (var f in defined) foreach (var ins in f.Body)
            if (ins.Ref is WasmGlobal g) gUse[g] = gUse.GetValueOrDefault(g) + 1;
        // (section 7.2: an instance's state is its memory and its mutable globals, so every mutable global the module
        // uses is exported, for the engine to save and restore)
        foreach (var g in Globals) if (g.Mutable && g.Export == null && gUse.ContainsKey(g)) g.Export = g.Name;
        var globals = Globals.Where(g => gUse.ContainsKey(g) || g.Export != null)
            .OrderByDescending(g => gUse.GetValueOrDefault(g)).ThenBy(g => Globals.IndexOf(g)).ToList();
        for (int i = 0; i < globals.Count; i++) globals[i].Index = i;
        for (int i = 0; i < Tags.Count; i++) Tags[i].Index = i;
        for (int i = 0; i < Data.Count; i++) Data[i].Index = i;

        // Types
        var types = new List<FuncType>();
        var typeIdx = new Dictionary<FuncType, int>();
        int TypeOf(FuncType t) { if (!typeIdx.TryGetValue(t, out var i)) { i = types.Count; types.Add(t); typeIdx[t] = i; } return i; }
        foreach (var f in imports) TypeOf(f.Type);
        foreach (var f in defined) TypeOf(f.Type);
        foreach (var t in Tags) TypeOf(t.Type);
        foreach (var f in defined) foreach (var ins in f.Body)
        {
            if (ins.Op == Op.CallIndirect) TypeOf((FuncType)ins.Ref!);
            var bt = ins.Ref is TryTableInfo tti ? tti.BlockType : (ins.Op is Op.Block or Op.Loop or Op.If ? ins.Ref : null);
            if (bt is FuncType ft) TypeOf(ft);
        }

        var w = new Writer();
        w.Bytes(0x00, 0x61, 0x73, 0x6D, 0x01, 0x00, 0x00, 0x00);

        Section(w, 1, s =>
        {
            s.U32(types.Count);
            foreach (var t in types)
            {
                s.Byte(0x60); s.U32(t.Params.Length); foreach (var p in t.Params) s.Byte((byte)p);
                s.U32(t.Results.Length); foreach (var r in t.Results) s.Byte((byte)r);
            }
        });
        Section(w, 2, s =>
        {
            s.U32(imports.Count + 1);
            s.Name(MemoryModule); s.Name(MemoryName); s.Byte(0x02);
            s.Byte((byte)(MemoryShared ? 0x03 : 0x01)); s.U32(MemoryMinPages); s.U32(MemoryMaxPages);
            foreach (var f in imports) { s.Name(f.ImportModule!); s.Name(f.ImportName!); s.Byte(0x00); s.U32(TypeOf(f.Type)); }
        });
        Section(w, 3, s => { s.U32(defined.Count); foreach (var f in defined) s.U32(TypeOf(f.Type)); });
        if (TableExport != null)
            Section(w, 4, s => { s.U32(1); s.Byte(0x70); s.Byte(0x00); s.U32(Table.Count); });
        else if (Table.Count > 0)
            Section(w, 4, s => { s.U32(1); s.Byte(0x70); s.Byte(0x01); s.U32(Table.Count); s.U32(Table.Count); });
        if (Tags.Count > 0)
            Section(w, 13, s => { s.U32(Tags.Count); foreach (var t in Tags) { s.Byte(0); s.U32(TypeOf(t.Type)); } });
        if (globals.Count > 0)
            Section(w, 6, s =>
            {
                s.U32(globals.Count);
                foreach (var g in globals)
                {
                    s.Byte((byte)g.Type); s.Byte((byte)(g.Mutable ? 1 : 0));
                    switch (g.Type)
                    {
                        case ValType.I32: s.Byte(0x41); s.S32((int)g.Init); break;
                        case ValType.I64: s.Byte(0x42); s.S64(g.Init); break;
                        case ValType.F32: s.Byte(0x43); s.Bytes(BitConverter.GetBytes((int)g.Init)); break;
                        case ValType.F64: s.Byte(0x44); s.Bytes(BitConverter.GetBytes(g.Init)); break;
                    }
                    s.Byte(0x0B);
                }
            });
        var exports = new List<(string name, byte kind, int idx)>();
        foreach (var f in defined.Concat(imports)) foreach (var e in f.Exports) exports.Add((e, 0, f.Index));
        foreach (var g in globals) if (g.Export != null) exports.Add((g.Export, 3, g.Index));
        foreach (var t in Tags) if (t.Export != null) exports.Add((t.Export, 4, t.Index));
        if (TableExport != null) exports.Add((TableExport, 1, 0));
        exports.Sort((a, b) => string.CompareOrdinal(a.name, b.name));
        Section(w, 7, s => { s.U32(exports.Count); foreach (var e in exports) { s.Name(e.name); s.Byte(e.kind); s.U32(e.idx); } });
        if (Table.Count > 0)
            Section(w, 9, s =>
            {
                s.U32(1); s.U32(0); s.Byte(0x41); s.S32(0); s.Byte(0x0B);
                s.U32(Table.Count);
                for (int i = 0; i < Table.Count; i++) s.U32(_deadTable.Contains(i) ? _tableTrap!.Index : Table[i].Index);
            });
        if (Data.Count > 0) Section(w, 12, s => s.U32(Data.Count));

        Step("live, indices, sections");
        // Code section: encode bodies, remembering source positions.
        var result = new Encoded { FunctionOrder = imports.Concat(defined).ToList() };
        if (Environment.GetEnvironmentVariable("IL2NATIVE_INDEX") is { Length: > 0 } wantIdx) foreach (var x in wantIdx.Split(",")) if (int.TryParse(x, out int ix) && ix < result.FunctionOrder.Count) Console.Error.WriteLine($"function {ix}: {result.FunctionOrder.First(f => f.Index == ix || result.FunctionOrder.IndexOf(f) == ix).Name}");
        var code = new Writer();
        var relLines = new List<LineEntry>();
        var relInlines = new List<(int, int)>();
        code.U32(defined.Count);
        // (the line table gives the last position at or before an offset: a function after one with lines starts with "no line",
        // so a library frame there is not shown at the program's last line)
        bool lineOpen = false;
        // (IL2NATIVE_STORE_WATCH, a debugging aid: StoreWatch.cs)
        if (StoreWatch.On)
        {
            var watched = StoreWatch.Words(defined, ins => ins.Ref is IAddress a ? a.Address + (int)ins.Imm : (int)ins.Imm);
            foreach (var f in defined) StoreWatch.Instrument(f, watched);
        }
        // (each body encoded alone, on every core, into its own buffer: the indices and types are given above; the buffers
        // are then written in index order, with each body's lines and inlined calls moved to its place)
        int TypeIndex(FuncType t) => typeIdx.TryGetValue(t, out var i) ? i : throw new InvalidOperationException("internal: type not in the type section");
        // (one delegate for every instruction: a method group passed in the loop was a new delegate per instruction)
        Func<FuncType, int> typeOf = TypeIndex;
        var encoded = new byte[defined.Count][];
        var encLines = new List<(int off, int pos)>[defined.Count];
        var encInlines = new List<(int off, int scope)>?[defined.Count];
        Il2Native.IL.Ir.Work.Each(defined.Count, k =>
        {
            var f = defined[k];
            // (the worker's writer and list of runs, reused body after body: each body's bytes are the one array kept)
            var body = s_bodyWriter.Get(); body.Clear();
            var runs = s_runs.Get(); runs.Clear();
            foreach (var l in f.Locals)
                if (runs.Count > 0 && runs[^1].t == l) runs[^1] = (runs[^1].n + 1, l); else runs.Add((1, l));
            body.U32(runs.Count); foreach (var (n, t) in runs) { body.U32(n); body.Byte((byte)t); }
            var bodyLines = new List<(int off, int pos)>();
            List<(int off, int scope)>? bodyInlines = null;
            int lastPos = -1;
            foreach (var ins in f.Body)
            {
                if (ins.Pos >= 0 && ins.Pos != lastPos) { bodyLines.Add((body.Length, ins.Pos)); lastPos = ins.Pos; }
                if (ins.Inl != 0 && ins.Op is Op.Call or Op.CallIndirect or Op.Throw or Op.ThrowRef) (bodyInlines ??= []).Add((body.Length, ins.Inl));
                try { EncodeInstr(body, ins, typeOf); } catch (Exception ex) when (ex.Message.StartsWith("internal: type")) { throw new Exception(ex.Message + " (in " + f.Name + WhyLive(f) + ")"); }
            }
            body.Byte(0x0B);
            encoded[k] = body.ToArray(); encLines[k] = bodyLines; encInlines[k] = bodyInlines;
        });
        for (int k = 0; k < defined.Count; k++)
        {
            var f = defined[k];
            var bytes = encoded[k];
            if (s_sizes != null) s_sizes.Add((bytes.Length, f.FrameName ?? f.Name));
            s_sizesFile?.Add($"{bytes.Length}	{f.Name}");
            if (s_dump != null && (f.FrameName ?? f.Name).Contains(s_dump)) { Console.Error.WriteLine($"== {f.FrameName ?? f.Name} [{f.Name}] ({bytes.Length} bytes)"); foreach (var ins in f.Body) Console.Error.WriteLine("  " + ins); }
            code.U32(bytes.Length);
            int start = code.Length;
            if (lineOpen) { relLines.Add(new LineEntry(start, -1)); lineOpen = false; }
            foreach (var (off, pos) in encLines[k]) { relLines.Add(new LineEntry(start + off, pos)); lineOpen = true; }
            if (encInlines[k] is { } bodyInlines) foreach (var (off, scope) in bodyInlines) relInlines.Add((start + off, scope));
            code.Bytes(bytes);
            encoded[k] = null!;
        }
        if (s_sizesFile != null) { System.IO.File.WriteAllLines(Environment.GetEnvironmentVariable("IL2NATIVE_SIZES_FILE")!, s_sizesFile.Select(EscapeLoneSurrogates), new System.Text.UTF8Encoding(false)); s_sizesFile.Clear(); }
        if (s_sizes != null)
        {
            Console.Error.WriteLine($"code {code.Length} bytes in {defined.Count} functions; largest:");
            foreach (var (n, name) in s_sizes.OrderByDescending(x => x.Item1).Take(40)) Console.Error.WriteLine($"  {n,7} {(name.Length > 110 ? name[..110] : name)}");
        }
        w.Byte(10); w.U32(code.Length);
        int codeStart = w.Length;
        w.Bytes(code.Written);
        Step("code");
        foreach (var l in relLines) result.Lines.Add(new LineEntry(codeStart + l.Offset, l.Pos));
        foreach (var (off, scope) in relInlines) result.Inlines.Add((codeStart + off, scope));

        if (Data.Count > 0)
            Section(w, 11, s =>
            {
                s.U32(Data.Count);
                foreach (var d in Data) { s.U32(1); s.U32(d.Bytes.Count); s.Bytes(d.Bytes.ToArray()); }
            });

        // name section
        var names = new Writer();
        names.Name("name");
        var fnNames = new Writer();
        var all = imports.Concat(defined).ToList();
        // the program's own functions, by their .NET frame names (the library's frame names are in il2native.frames)
        // (IL2NATIVE_NAMES=1: every function, by its compiler name, for traps in library code)
        bool allNames = Environment.GetEnvironmentVariable("IL2NATIVE_NAMES") == "1";
        var named = all.Where(f => allNames || f.ProgramCode).ToList();
        fnNames.U32(named.Count);
        foreach (var f in named) { fnNames.U32(f.Index); fnNames.Name(allNames && !f.ProgramCode ? f.Name : f.FrameName ?? f.Name); }
        names.Byte(1); names.U32(fnNames.Length); names.Bytes(fnNames.ToArray());
        if (globals.Count > 0)
        {
            var gn = new Writer();
            gn.U32(globals.Count);
            foreach (var g in globals) { gn.U32(g.Index); gn.Name(g.Name); }
            names.Byte(7); names.U32(gn.Length); names.Bytes(gn.ToArray());
        }
        if (Tags.Count > 0)
        {
            var tn = new Writer();
            tn.U32(Tags.Count);
            foreach (var t in Tags) { tn.U32(t.Index); tn.Name(t.Name); }
            names.Byte(11); names.U32(tn.Length); names.Bytes(tn.ToArray());
        }
        w.Byte(0); w.U32(names.Length); w.Bytes(names.ToArray());

        foreach (var cs in CustomSections)
        {
            var s = new Writer();
            s.Name(cs.Name); s.Bytes(cs.Data);
            w.Byte(0); w.U32(s.Length); w.Bytes(s.ToArray());
        }
        result.Bytes = w.ToArray();
        return result;
    }

    void EncodeInstr(Writer b, Instr ins, Func<FuncType, int> typeOf)
    {
        var op = ins.Op;
        if ((int)op > 0xFF) { b.Byte((byte)((int)op >> 8)); b.U32((int)op & 0xFF); }
        else b.Byte((byte)op);
        switch (op)
        {
            case Op.Block: case Op.Loop: case Op.If: BlockType(b, ins.Ref, typeOf); break;
            case Op.TryTable:
                {
                    var tti = (TryTableInfo)ins.Ref!;
                    BlockType(b, tti.BlockType, typeOf);
                    b.U32(tti.Catches.Count);
                    foreach (var c in tti.Catches)
                    {
                        b.Byte(c.Kind);
                        if (c.Kind < 2) b.U32(c.Tag!.Index);
                        b.U32(c.Label);
                    }
                    break;
                }
            case Op.Throw: b.U32(((WasmTag)ins.Ref!).Index); break;
            case Op.Br: case Op.BrIf: b.U32((int)ins.Imm); break;
            case Op.BrTable:
                {
                    var t = (int[])ins.Ref!;
                    b.U32(t.Length); foreach (var x in t) b.U32(x); b.U32((int)ins.Imm);
                    break;
                }
            case Op.Call: b.U32(((WasmFunction)ins.Ref!).Index); break;
            case Op.CallIndirect: b.U32(typeOf((FuncType)ins.Ref!)); b.U32(0); break;
            case Op.LocalGet: case Op.LocalSet: case Op.LocalTee: b.U32((int)ins.Imm); break;
            case Op.GlobalGet: case Op.GlobalSet: b.U32(((WasmGlobal)ins.Ref!).Index); break;
            case >= Op.I32Load and <= Op.I64Store32: b.U32((int)ins.Imm2); b.U32((int)ins.Imm); break;
            case Op.AtomicFence: b.Byte(0); break;
            case Op.V128Load: case Op.V128Store: b.U32(0); b.U32((int)ins.Imm); break;
            case Op.F64x2ExtractLane: b.Byte((byte)ins.Imm); break;
            case >= Op.MemoryAtomicNotify and <= Op.I32AtomicRmw16CmpxchgU: b.U32((int)ins.Imm2); b.U32((int)ins.Imm); break;
            case Op.MemorySize: case Op.MemoryGrow: b.Byte(0); break;
            case Op.I32Const:
                b.S32(ins.Ref is IAddress a ? a.Address + (int)ins.Imm : ins.Ref is TypeIdRef tr ? TypeIdMap!(tr.Id) : (int)ins.Imm); break;
            case Op.I64Const: b.S64(ins.Imm); break;
            case Op.F32Const: b.Bytes(BitConverter.GetBytes((int)ins.Imm)); break;
            case Op.F64Const: b.Bytes(BitConverter.GetBytes(ins.Imm)); break;
            case Op.MemoryInit: b.U32(((DataSegment)ins.Ref!).Index); b.Byte(0); break;
            case Op.DataDrop: b.U32(((DataSegment)ins.Ref!).Index); break;
            case Op.MemoryCopy: b.Byte(0); b.Byte(0); break;
            case Op.MemoryFill: b.Byte(0); break;
        }
    }

    static void BlockType(Writer b, object? bt, Func<FuncType, int> typeOf)
    {
        switch (bt)
        {
            case null: b.Byte(0x40); break;
            case ValType v: b.Byte((byte)v); break;
            case FuncType ft: b.S64(typeOf(ft)); break;
            default: throw new InvalidOperationException("bad block type");
        }
    }

    static void Section(Writer w, byte id, Action<Writer> body)
    {
        var s = new Writer(); body(s);
        w.Byte(id); w.U32(s.Length); w.Bytes(s.Written);
    }
}

internal sealed class Writer
{
    // (the bytes in an array of its own, grown by doubling: a body's thousands of one-byte writes are a store each, not a stream's call)
    byte[] _b = new byte[256];
    int _n;
    public int Length => _n;
    public void Byte(byte b) { if (_n == _b.Length) Array.Resize(ref _b, _b.Length * 2); _b[_n++] = b; }
    public void Bytes(params byte[] b) => Bytes((ReadOnlySpan<byte>)b);
    public void Bytes(ReadOnlySpan<byte> b)
    {
        if (_n + b.Length > _b.Length) Array.Resize(ref _b, Math.Max(_b.Length * 2, _n + b.Length));
        b.CopyTo(_b.AsSpan(_n));
        _n += b.Length;
    }
    /// <summary>What was written; Clear starts again over the same array (a pool worker's writer, reused body after body).</summary>
    public ReadOnlySpan<byte> Written => _b.AsSpan(0, _n);
    public void Clear() => _n = 0;
    public void U32(int v)
    {
        uint u = (uint)v;
        do { byte x = (byte)(u & 0x7F); u >>= 7; if (u != 0) x |= 0x80; Byte(x); } while (u != 0);
    }
    public void S32(int v) => S64(v);
    public void S64(long v)
    {
        while (true)
        {
            byte x = (byte)(v & 0x7F); v >>= 7;
            bool done = (v == 0 && (x & 0x40) == 0) || (v == -1 && (x & 0x40) != 0);
            if (!done) x |= 0x80;
            Byte(x);
            if (done) break;
        }
    }
    public void Name(string s) { var b = Encoding.UTF8.GetBytes(s); U32(b.Length); Bytes(b); }
    public byte[] ToArray() => _b.AsSpan(0, _n).ToArray();
}

