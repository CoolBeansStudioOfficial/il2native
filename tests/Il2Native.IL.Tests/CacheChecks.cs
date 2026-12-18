using System.Diagnostics;
using System.Reflection;
using System.Runtime.CompilerServices;
using Il2Native.IL.Cache;
using Il2Native.IL.Lower;
using Il2Native.IL.Types;
using Il2Native.IL.Ir;
using Internal.TypeSystem;

namespace Il2Native.IL.Tests;

/// <summary>The cache's encodings and its store.
/// 500: the writer and reader. 501/502: every type, method and field hello's and the bench's compiles made round-trips
/// through SymbolCodec, into the same context (the same object) and into a fresh one (the same bytes again), with its
/// tier. 503/504: every function of their modules round-trips through LoweredCodec (the bytes again, and the body's key).
/// 505: the store across compiles and tiers. 506: two processes writing one store at once. 507: a torn or damaged
/// segment is ignored. 508: the size cap. 509: the configuration key and the switches.</summary>
static class CacheChecks
{
    public static void Run(Checks c)
    {
        c.Section("cache: writer and reader (500)");
        Primitives(c);
        FieldCoverage(c);

        // (501-504 run in a child process: the compiler that lowered holds the encoded module and every request it made)
        var fw = EndToEnd.FrameworkDir();
        if (fw == null) c.Info("no framework (node tools/build-corelib.mjs, or IL2NATIVE_FRAMEWORK): 501-504 skipped");
        else
        {
            c.Section("cache: hello's symbols and bodies (501, 503)");
            Child(c, "program|hello|501|503");
            c.Section("cache: the bench's symbols and bodies (502, 504)");
            Child(c, "program|bench|502|504");
        }

        var root = Path.Combine(Build.Dir, "cache-store");
        c.Section("cache: the store (505-509)");
        StoreAcrossCompiles(c, Path.Combine(root, "a"));
        ReadOnlyBases(c, Path.Combine(root, "f"));
        TwoWriters(c, Path.Combine(root, "b"));
        TornSegments(c, Path.Combine(root, "c"));
        SizeCap(c, Path.Combine(root, "d"));
        Config(c, Path.Combine(root, "e"));
    }

    // ------------------------------------------------------------------ 500

    static void Primitives(Checks c)
    {
        var w = new CacheWriter(4);
        ulong[] us = [0, 1, 127, 128, 255, 300, 16383, 16384, uint.MaxValue, ulong.MaxValue];
        long[] ss = [0, 1, -1, 63, 64, -64, -65, int.MaxValue, int.MinValue, long.MaxValue, long.MinValue];
        foreach (var u in us) w.U64(u);
        foreach (var s in ss) w.S64(s);
        w.String(null); w.String(""); w.String("héllo, 世界");
        w.Fixed32(0xDEADBEEF); w.Fixed64(0x0123456789ABCDEF); w.Bool(true);
        var g = Guid.NewGuid(); w.Guid(g);
        w.Bytes([1, 2, 3]);
        var bytes = w.ToArray();
        var r = new CacheReader(bytes);
        bool ok = true;
        foreach (var u in us) ok &= r.U64() == u;
        foreach (var s in ss) ok &= r.S64() == s;
        ok &= r.String() == null && r.String() == "" && r.String() == "héllo, 世界";
        ok &= r.Fixed32() == 0xDEADBEEF && r.Fixed64() == 0x0123456789ABCDEF && r.Bool() && r.Guid() == g;
        ok &= r.Bytes().SequenceEqual(new byte[] { 1, 2, 3 }) && r.AtEnd;
        c.True("500 every encoding reads back as written", ok);

        // (one form per value: LEB128 as wasm writes it)
        var w2 = new CacheWriter(4); w2.U32(624485); w2.S32(-123456);
        c.True("500 LEB128 has wasm's form", w2.Written.SequenceEqual(new byte[] { 0xE5, 0x8E, 0x26, 0xC0, 0xBB, 0x78 }));

        int malformed = 0;
        foreach (var cut in new[] { 1, 5, bytes.Length / 2, bytes.Length - 1 })
            if (Throws(bytes.AsSpan(0, cut).ToArray(), static b => { var rr = new CacheReader(b); for (int i = 0; i < 10; i++) rr.U64(); for (int i = 0; i < 11; i++) rr.S64(); rr.String(); rr.String(); rr.String(); rr.Fixed32(); rr.Fixed64(); rr.Bool(); rr.Guid(); rr.Bytes(); })) malformed++;
        if (Throws([0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0x7F], static b => new CacheReader(b).U64())) malformed++;
        if (Throws([0x05, 0x41], static b => new CacheReader(b).String())) malformed++;
        if (Throws([0x02], static b => new CacheReader(b).Bool())) malformed++;
        if (Throws([0xFF, 0xFF, 0xFF, 0xFF, 0x0F], static b => new CacheReader(b).Count(4))) malformed++;
        c.Eq("500 truncated or malformed entries throw CacheFormatException", malformed, 8);
    }

    static bool Throws(byte[] b, Action<byte[]> read)
    {
        try { read(b); return false; }
        catch (CacheFormatException) { return true; }
    }

    // ------------------------------------------------------------------ 501-504

    static readonly BindingFlags Private = BindingFlags.NonPublic | BindingFlags.Instance;
    static T Field<T>(object o, string name) => (T)o.GetType().GetField(name, Private)!.GetValue(o)!;

    static void Program(Checks c, string fw, string which, string symbolsId, string bodiesId)
    {
        var name = "cache" + which;
        var source = which == "hello" ? "class P { static void Main() => System.Console.WriteLine(\"Hello, World!\"); }"
            : File.ReadAllText(Path.Combine(EndToEnd.RepoRoot, "tools", "bench", "Programs.cs")) + "\nstatic class IlMain { static void Main() => Bench.RunAll(); }";
        var refs = Directory.GetFiles(fw, "*.dll");
        var dll = Build.Compile(name, [source], refs.Where(r => !Path.GetFileName(r).StartsWith("System.Private.CoreLib")).Append(Path.Combine(fw, "System.Private.CoreLib.dll")).ToArray());
        var ctx = new IlContext(TestConfiguration.Browser32);
        ctx.AddAssemblies(refs.Append(dll));
        ctx.SetCoreLib();
        var comp = new IlCompiler(ctx) { KeepLowerer = true };
        if (File.Exists(Path.Combine(fw, "il2native.natives.txt"))) comp.LoadNatives(Path.Combine(fw, "il2native.natives.txt"));
        var sw = Stopwatch.StartNew();
        comp.Compile(ctx.Load(name).EntryPoint!);
        c.Info($"{name}: compiled in {sw.ElapsedMilliseconds} ms (one round)");
        // (the module is lowered by a fresh compiler per round or resume: its symbols and bodies are that one's)
        var lowerer = comp.Lowerer ?? comp;
        Symbols(c, ctx, lowerer, symbolsId);
        Bodies(c, ctx, lowerer, bodiesId);
    }

    /// <summary>Runs checks in a child process (this binary, in child mode) and reports its results as this run's.</summary>
    static void Child(Checks c, string spec, params (string Key, string Value)[] env)
    {
        var psi = new ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
        if (Path.GetFileNameWithoutExtension(Environment.ProcessPath!) == "dotnet") psi.ArgumentList.Add(Assembly.GetEntryAssembly()!.Location);
        psi.Environment["IL2NATIVE_CACHECHECKS_CHILD"] = spec;
        foreach (var (k, v) in env) psi.Environment[k] = v;
        var p = Process.Start(psi)!;
        var errTask = p.StandardError.ReadToEndAsync();
        int reported = 0;
        while (p.StandardOutput.ReadLine() is { } line)
        {
            if (line.StartsWith("   ok   ")) { c.True(line[8..], true); reported++; }
            else if (line.StartsWith("   FAIL ")) { c.True(line[8..], false); reported++; }
            else if (line.StartsWith("   ")) c.Info(line[3..]);
        }
        p.WaitForExit();
        var err = errTask.Result.Trim();
        if (err.Length > 0) c.Info("child: " + err);
        c.True($"the child ({spec}) ran its checks and exited", reported > 0 && p.ExitCode is 0 or 1);
    }

    static void Symbols(Checks c, IlContext ctx, IlCompiler comp, string id)
    {
        var methods = Field<Dictionary<MethodDesc, LowFunction>>(comp, "_functions").Keys.ToList();
        var types = Field<List<TypeDesc>>(comp, "_types").ToList();
        var fields = new List<FieldDesc>();
        foreach (var t in types) if (t is MetadataType mt && !mt.IsGenericDefinition) fields.AddRange(mt.GetFields());

        var s1 = new SymbolCodec(ctx);
        var ctx2 = new IlContext(TestConfiguration.Browser32);
        ctx2.AddAssemblies(ctx.AssemblyPaths);
        ctx2.SetCoreLib();
        var s2 = new SymbolCodec(ctx2);
        int same = 0, again = 0, unsupported = 0;
        var bad = new List<string>();
        // (written by the compile's codec, read back by it (the same object) and by a fresh context's (an entity whose
        // bytes, written by that codec, are the same); each read must use up exactly the bytes written)
        void One<T>(T e, Action<SymbolCodec, CacheWriter, T, Action<CacheWriter>> write, Func<SymbolCodec, byte[], T> read) where T : class
        {
            byte[] bytes = [], bytes2 = [];
            try { write(s1, new CacheWriter(64), e, ww => bytes = ww.ToArray()); }
            catch (CacheUnsupportedException) { unsupported++; bad.Add("unsupported: " + e); return; }
            try
            {
                if (ReferenceEquals(read(s1, bytes), e)) same++; else bad.Add("not the same: " + e);
                var e2 = read(s2, bytes);
                write(s2, new CacheWriter(64), e2, ww => bytes2 = ww.ToArray());
                if (bytes2.AsSpan().SequenceEqual(bytes) && e2.ToString() == e.ToString() && !ReferenceEquals(e2, e)) again++; else bad.Add("not again: " + e);
            }
            catch (Exception x) when (x is CacheFormatException or CacheUnsupportedException) { bad.Add($"{e}: {x.Message}"); }
        }
        foreach (var m in methods)
            One(m, static (s, ww, x, done) => { s.Write(ref ww, x); done(ww); }, static (s, b) => { var r = new CacheReader(b); var x = s.ReadMethod(ref r); r.ExpectEnd(); return x; });
        foreach (var t in types)
            One(t, static (s, ww, x, done) => { s.Write(ref ww, x); done(ww); }, static (s, b) => { var r = new CacheReader(b); var x = s.ReadType(ref r); r.ExpectEnd(); return x; });
        foreach (var f in fields)
            One(f, static (s, ww, x, done) => { s.Write(ref ww, x); done(ww); }, static (s, b) => { var r = new CacheReader(b); var x = s.ReadField(ref r); r.ExpectEnd(); return x; });
        foreach (var b in bad.Take(10)) c.Info("   " + b);
        int all = methods.Count + types.Count + fields.Count;
        c.Info($"{methods.Count} methods, {types.Count} types, {fields.Count} fields: {same} the same object, {again} the same bytes from a fresh context, {unsupported} with no stable form");
        c.Eq($"{id} every symbol reads back as the same entity", same, all);
        c.Eq($"{id} every symbol reads in a fresh context and writes the same bytes", again, all);

        // (tiers: the program's entry point is the program's; CoreLib's own non-generic methods are the framework's)
        var entry = methods.First(m => m.Name.ToString() == "Main" && m.Signature.IsStatic && s1.TierOf(m) == Tier.Program);
        int fwCount = methods.Count(m => s1.TierOf(m) == Tier.Framework);
        bool coreFramework = methods.Where(m => m.OwningType is MetadataType { Module: var mod } && mod == ctx.SystemModule && m.Instantiation.Length == 0 && !m.OwningType.HasInstantiation).All(m => s1.TierOf(m) == Tier.Framework);
        c.Info($"tiers: {fwCount} framework, {methods.Count - fwCount} program (entry {entry})");
        c.True($"{id} CoreLib's own methods are the framework tier, the entry point the program's", coreFramework && s1.TierOf(entry) == Tier.Program);
    }

    /// <summary>A map of every object a module's functions hold (functions by their method where the compile has one,
    /// type ids by their type, the rest by a number) and its inverse, the reader's symbols.</summary>
    sealed class TestSymbols : ISymbols, ISymbolObjects
    {
        public readonly SymbolMap Map = new();
        readonly IlCompiler _comp;
        readonly Dictionary<MethodDesc, LowFunction> _functions;
        readonly Dictionary<TypeDesc, int> _typeIds;
        readonly List<object> _objects = [];
        readonly Dictionary<(int, int), int> _posIndex;
        readonly Dictionary<string, int> _fileIndex;

        public TestSymbols(IlCompiler comp)
        {
            _comp = comp;
            _functions = Field<Dictionary<MethodDesc, LowFunction>>(comp, "_functions");
            _typeIds = Field<Dictionary<TypeDesc, int>>(comp, "_typeIds");
            var types = Field<List<TypeDesc>>(comp, "_types");
            _posIndex = Field<Dictionary<(int, int), int>>(comp, "_posIndex");
            _fileIndex = Field<Dictionary<string, int>>(comp, "_fileIndex");
            var files = comp.Module.Files;
            var positions = comp.Module.Positions;
            var byFn = new Dictionary<LowFunction, MethodDesc>();
            foreach (var (m, f) in _functions) byFn.TryAdd(f, m);
            Map.Position = p => (files[positions[p].File], positions[p].Line);
            Map.InlineScope = i => comp.Module.InlineScopes[i];
            void Add(object? o)
            {
                if (o is null or VK or LowSig or int[] || Map.TryGet(o, out _)) return;
                if (o is LowFunction g && byFn.TryGetValue(g, out var m)) Map.Add(o, new SymbolKey(SymbolKind.Function, null, m, null));
                else if (o is TypeIdRef tr && tr.Id < types.Count) Map.Add(o, new SymbolKey(SymbolKind.TypeId, types[tr.Id], null, null));
                else { Map.Add(o, new SymbolKey(SymbolKind.Address, null, null, "o" + _objects.Count)); _objects.Add(o); }
            }
            foreach (var f in comp.Module.Functions)
            {
                Add(f); Add(f.ForwardTo);
                if (f.StableStatics != null) foreach (var (k, v) in f.StableStatics) { Add(k); Add(v); }
                f.Builder?.Finish();
                if (f.Body == null) continue;
                foreach (var ins in f.Body.Nodes()) Add(ins.X);
                foreach (var r in f.Body.Regions) Add(r.Tag);
            }
            foreach (var (_, fn, _) in comp.Module.InlineScopes) Add(fn);
        }

        public LowFunction Function(MethodDesc m) => _functions[m];
        public LowFunction Dispatch(MethodDesc slot) => throw new NotSupportedException();
        public LowFunction Generated(SymbolKey key) => throw new NotSupportedException();
        public int TypeId(TypeDesc t) => _typeIds[t];
        public void Constructed(TypeDesc t) { }
        public IAddress Literal(string s) => throw new NotSupportedException();
        public IAddress StaticAddress(TypeDesc owner, int block) => throw new NotSupportedException();
        public void Warn(string id, string message, MethodDesc? at, int ilOffset) { }
        // (ISymbols' members past the first eight: a reader of stored bodies asks none of them)
        public LowFunction Variant(MethodDesc m, Il2Native.IL.Memory.Variant v) => throw new NotSupportedException();
        public LowFunction GuardFallback(MethodDesc slot, TypeDesc[] tested) => throw new NotSupportedException();
        public LowFunction OwnFunction(string name, LowSig type) => throw new NotSupportedException();
        public IAddress? Data(SymbolKey key) => throw new NotSupportedException();
        public LowGlobal Global(SymbolKey key) => throw new NotSupportedException();
        int ISymbols.TableSlot(LowFunction f) => throw new NotSupportedException();
        public IAddress LinkSite(string description) => throw new NotSupportedException();
        public IAddress EhSite(IReadOnlyList<(TypeDesc? Type, LowFunction? Filter, bool OnePass)> clauses) => throw new NotSupportedException();
        int ISymbols.Position(MethodDesc m, int ilOffset) => throw new NotSupportedException();
        int ISymbols.InlineScope(Il2Native.IL.Ir.InlineFrame? frame, MethodDesc bodyMethod) => throw new NotSupportedException();
        public void Note(NoteKind kind, object? a = null, object? b = null, int i = 0) { }
        public object Resolve(SymbolKey key) => _objects[int.Parse(key.Extra![1..])];
        public int Position(string file, int line) => _posIndex[(_fileIndex[file], line)];
        public int InlineScope(int parent, LowFunction fn, int pos) => _comp.Module.InlineScope(parent, fn, pos);
        public int TableSlot(LowFunction fn) => _comp.Module.TableSlot(fn);
    }

    static void Bodies(Checks c, IlContext ctx, IlCompiler comp, string id)
    {
        var sym = new TestSymbols(comp);
        var s = new SymbolCodec(ctx);
        int scopes = comp.Module.InlineScopes.Count, table = comp.Module.Table.Count;
        int ok = 0, instrs = 0;
        long bytes = 0;
        var bad = new List<string>();
        var w = new CacheWriter(1 << 12);
        var w2 = new CacheWriter(1 << 12);
        foreach (var f in comp.Module.Functions)
        {
            try
            {
                w.Clear();
                LoweredCodec.Write(ref w, s, f, sym.Map);
                var entry = w.ToArray();
                var g = new LowFunction("?", new LowSig([], []));
                var r = new CacheReader(entry);
                LoweredCodec.Read(ref r, s, sym, g);
                r.ExpectEnd();
                w2.Clear();
                LoweredCodec.Write(ref w2, s, g, sym.Map);
                if (!w2.Written.SequenceEqual(entry)) { bad.Add($"{f.Name}: written again differs"); continue; }
                if (g.Name != f.Name || !SameAttributes(f, g)) { bad.Add($"{f.Name}: read back differs"); continue; }
                ok++; instrs += f.Body?.Nodes().Count() ?? 0; bytes += entry.Length;
            }
            catch (Exception e) when (e is CacheUnsupportedException or CacheFormatException) { bad.Add($"{f.Name}: {e.Message}"); }
        }
        foreach (var b in bad.Take(10)) c.Info("   " + b);
        c.Info($"{comp.Module.Functions.Count} functions, {instrs} instructions: {bytes} bytes written ({(instrs == 0 ? 0 : bytes / (double)instrs):F2} per instruction), {sym.Map.Count} symbols");
        c.Eq($"{id} every function round-trips (the same bytes, body key and attributes)", ok, comp.Module.Functions.Count);
        c.True($"{id} reading made no new inline scope or table slot", comp.Module.InlineScopes.Count == scopes && comp.Module.Table.Count == table);
    }

    /// <summary>The fields LoweredCodec writes (or leaves to the module on purpose: Index, Order, TableIndex): a field
    /// the back end adds to LowFunction or Node fails 503 until the codec writes it or names it here.</summary>
    static readonly string[] s_functionFields = ["Name", "Sig", "Body", "Builder", "ImportModule", "ImportName", "Exports", "Index", "Order",
        "InTable", "TableIndex", "TableRoot", "IsObjectAlloc", "ForwardTo", "FrameName", "Family", "RefFamily", "ProgramCode", "LendsLines",
        "FrameSlots", "NoFramePromotion", "InlineHint", "NoInline", "StableStatics", "FieldStoreSet", "NoFieldHoist"];
    static readonly string[] s_instrFields = ["Op", "L", "Kind", "Sub", "I", "D", "X", "Pos", "Scope", "Probes", "Cause", "A",
        "Block", "Id", "_hash"];
    /// <summary>Node fields only the high stage uses: a low body that set one would lose it in the cache, so
    /// 503b checks that no stored body sets them.</summary>
    static readonly string[] s_highOnlyFields = ["SType", "Type", "Ovf", "Unsigned", "Small", "Volatile", "NonNullThis", "ILOffset", "Inl", "Moves"];

    static void FieldCoverage(Checks c)
    {
        static string[] Fields(Type t) => t.GetFields(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance).Select(f => f.Name).Order().ToArray();
        var fnNew = Fields(typeof(LowFunction)).Except(s_functionFields).ToArray();
        var insNew = Fields(typeof(Node)).Except(s_instrFields).Except(s_highOnlyFields).ToArray();
        if (fnNew.Length + insNew.Length > 0) c.Info("fields LoweredCodec does not know: " + string.Join(", ", fnNew.Concat(insNew)));
        c.True("503 LoweredCodec knows every field of LowFunction and Node", fnNew.Length == 0 && insNew.Length == 0);
    }

    static bool SameAttributes(LowFunction a, LowFunction b) =>
        a.Sig.Equals(b.Sig) && a.ImportModule == b.ImportModule && a.ImportName == b.ImportName
        && a.Exports.SequenceEqual(b.Exports) && a.InTable == b.InTable && a.TableRoot == b.TableRoot && a.IsObjectAlloc == b.IsObjectAlloc
        && a.ForwardTo == b.ForwardTo && a.FrameName == b.FrameName && a.Family == b.Family && a.RefFamily == b.RefFamily
        && a.ProgramCode == b.ProgramCode && a.LendsLines == b.LendsLines && a.NoFramePromotion == b.NoFramePromotion
        && a.InlineHint == b.InlineHint && a.NoInline == b.NoInline && a.FieldStoreSet == b.FieldStoreSet && a.NoFieldHoist == b.NoFieldHoist
        && (a.FrameSlots == null ? b.FrameSlots == null : b.FrameSlots != null && a.FrameSlots.SequenceEqual(b.FrameSlots))
        && (a.StableStatics == null ? b.StableStatics == null : b.StableStatics != null && a.StableStatics.SequenceEqual(b.StableStatics))
        && (a.Body == null ? b.Body == null : b.Body != null && SameBody(a.Body, b.Body));

    static bool SameBody(Body a, Body b) =>
        LowCompare.Hash(a) == LowCompare.Hash(b) && LowCompare.Same(a, b)
        && a.Nodes().Select(i => (i.Probes, i.Cause)).SequenceEqual(b.Nodes().Select(i => (i.Probes, i.Cause)))
        && a.Regions.Select(r => r.Entry == null ? -1 : a.Blocks.IndexOf(r.Entry)).SequenceEqual(b.Regions.Select(r => r.Entry == null ? -1 : b.Blocks.IndexOf(r.Entry)))
        && a.Nodes().All(n => n.Op != Opc.Lo || NoHighFields(n));

    static bool NoHighFields(Node n) => n.Type == null && !n.Ovf && !n.Unsigned && n.Small == 0 && !n.Volatile && !n.NonNullThis && n.Inl == null;

    // ------------------------------------------------------------------ 505-509

    static ConfigKey Key(string fwHash = "fw1", string progHash = "prog1", string switches = "") => new(new Guid("6f9619ff-8b86-d011-b42d-00c04fc964ff"), fwHash, progHash, switches);
    static CacheSettings On(long cap = CacheSettings.DefaultCap) => new(CacheMode.On, null, false, cap);
    static byte[] B(string s) => System.Text.Encoding.UTF8.GetBytes(s);
    static string S(ReadOnlyMemory<byte> m) => System.Text.Encoding.UTF8.GetString(m.Span);
    static string? Get(CacheStore st, QueryKind q, Tier t, string key) => st.TryGet(q, t, B(key), out var v) ? S(v) : null;

    static void StoreAcrossCompiles(Checks c, string root)
    {
        using (var st = CacheStore.Open(root, Key(), On())!)
        {
            st.Put(QueryKind.Import, Tier.Framework, B("m1"), B("import of m1"));
            st.Put(QueryKind.Lowered, Tier.Framework, B("m1"), B("body of m1"));
            st.Put(QueryKind.Import, Tier.Program, B("p1"), B("import of p1"));
            st.Put(QueryKind.Import, Tier.Framework, B("empty"), []);
            c.True("505 a put is visible in the same compile", Get(st, QueryKind.Import, Tier.Framework, "m1") == "import of m1");
        }
        int segs = Directory.GetFiles(root, "*.seg", SearchOption.AllDirectories).Length;
        using (var st = CacheStore.Open(root, Key(), On())!)
        {
            bool ok = Get(st, QueryKind.Import, Tier.Framework, "m1") == "import of m1" && Get(st, QueryKind.Lowered, Tier.Framework, "m1") == "body of m1"
                && Get(st, QueryKind.Import, Tier.Program, "p1") == "import of p1" && Get(st, QueryKind.Import, Tier.Framework, "empty") == ""
                && Get(st, QueryKind.Lowered, Tier.Program, "p1") == null && Get(st, QueryKind.Import, Tier.Framework, "m2") == null;
            c.True("505 the next compile reads every entry by kind, tier and key", ok);
            st.Put(QueryKind.Import, Tier.Framework, B("m1"), B("import of m1"));
            c.Eq("505 a key already stored is not written again", st.Stats.Duplicates, 1L);
        }
        c.Eq("505 a compile that adds nothing writes no segment", Directory.GetFiles(root, "*.seg", SearchOption.AllDirectories).Length, segs);
        using (var st = CacheStore.Open(root, Key(progHash: "prog2"), On())!)
            c.True("505 another program shares the framework tier, not the program tier",
                Get(st, QueryKind.Import, Tier.Framework, "m1") == "import of m1" && Get(st, QueryKind.Import, Tier.Program, "p1") == null);
        using (var st = CacheStore.Open(root, Key(fwHash: "fw2"), On())!)
            c.True("505 another framework shares nothing of the old one's", Get(st, QueryKind.Import, Tier.Framework, "m1") == null);
        using (var st = CacheStore.Open(root, Key(switches: "IL2NATIVE_X=1\n"), On())!)
            c.True("505 other switches share nothing", Get(st, QueryKind.Import, Tier.Framework, "m1") == null && Get(st, QueryKind.Import, Tier.Program, "p1") == null);
        // (a large value, and many entries)
        var big = new byte[3 << 20]; new Random(5).NextBytes(big);
        using (var st = CacheStore.Open(root, Key(), On())!) { st.Put(QueryKind.Lowered, Tier.Program, B("big"), big); for (int i = 0; i < 5000; i++) st.Put(QueryKind.Import, Tier.Program, B("k" + i), B("v" + i)); }
        using (var st = CacheStore.Open(root, Key(), On())!)
        {
            bool small = Get(st, QueryKind.Import, Tier.Program, "k7") == "v7";
            c.True("505 a store reads its keys, not its values: one small hit reads well under the 3 MB value", small && st.Stats.BytesRead < (1 << 20));
        }
        using (var st = CacheStore.Open(root, Key(), On())!)
            c.True("505 a 3 MB value and 5000 entries read back", st.TryGet(QueryKind.Lowered, Tier.Program, B("big"), out var v) && v.Span.SequenceEqual(big)
                && Enumerable.Range(0, 5000).All(i => Get(st, QueryKind.Import, Tier.Program, "k" + i) == "v" + i));
    }

    static Dictionary<string, string> Snapshot(string dir) =>
        Directory.GetFiles(dir, "*", SearchOption.AllDirectories).ToDictionary(f => f, f => Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(f))));

    static void ReadOnlyBases(Checks c, string root)
    {
        var b1 = Path.Combine(root, "base1"); var b2 = Path.Combine(root, "base2"); var ov = Path.Combine(root, "overlay");
        using (var st = CacheStore.Open(b1, Key(), On())!)
        {
            st.Put(QueryKind.Import, Tier.Framework, B("m1"), B("m1 from base1"));
            st.Put(QueryKind.Import, Tier.Framework, B("both"), B("both from base1"));
            st.Put(QueryKind.Import, Tier.Program, B("p1"), B("p1 from base1"));
        }
        using (var st = CacheStore.Open(b2, Key(), On())!)
        {
            st.Put(QueryKind.Import, Tier.Framework, B("m2"), B("m2 from base2"));
            st.Put(QueryKind.Import, Tier.Framework, B("both"), B("both from base2"));
            st.Put(QueryKind.Import, Tier.Framework, B("over"), B("over from base2"));
        }
        using (var st = CacheStore.Open(ov, Key(), On())!) st.Put(QueryKind.Import, Tier.Framework, B("over"), B("over from the overlay"));
        var before1 = Snapshot(b1); var before2 = Snapshot(b2);
        string[] bases = [Path.Combine(root, "missing"), b1, b2, Path.Combine(root, "afile")];
        File.WriteAllText(Path.Combine(root, "afile"), "not a directory");
        using (var st = CacheStore.Open(bases, ov, Key(), On(cap: 1))!)
        {
            c.True("505 lookups find the bases' entries; a missing base, or a file, is skipped silently",
                Get(st, QueryKind.Import, Tier.Framework, "m1") == "m1 from base1" && Get(st, QueryKind.Import, Tier.Framework, "m2") == "m2 from base2"
                && Get(st, QueryKind.Import, Tier.Program, "p1") == "p1 from base1" && st.Stats.BaseSegmentsLoaded == 3 && st.Stats.SegmentsIgnored == 0);
            c.True("505 the overlay comes first, then the bases in order",
                Get(st, QueryKind.Import, Tier.Framework, "over") == "over from the overlay" && Get(st, QueryKind.Import, Tier.Framework, "both") == "both from base1");
            st.Put(QueryKind.Import, Tier.Framework, B("m1"), B("m1 from base1"));
            st.Put(QueryKind.Import, Tier.Framework, B("new"), B("new in the overlay"));
            st.Put(QueryKind.Lowered, Tier.Program, B("newp"), B("new program entry"));
            c.Eq("505 an entry a base has is not written again", st.Stats.Duplicates, 1L);
        }
        // (the cap of 1 byte: every old overlay segment goes, the bases stay whole)
        c.True("505 Put and the cap never touch a base", Snapshot(b1).SequenceEqual(before1) && Snapshot(b2).SequenceEqual(before2));
        using (var st = CacheStore.Open(ov, Key(), On())!)
            c.True("505 what a compile over bases adds is in its overlay alone",
                Get(st, QueryKind.Import, Tier.Framework, "new") == "new in the overlay" && Get(st, QueryKind.Lowered, Tier.Program, "newp") == "new program entry"
                && Get(st, QueryKind.Import, Tier.Framework, "m1") == null);
        var fw = Path.Combine(root, "fw"); Directory.CreateDirectory(fw);
        bool none = CacheSettings.DefaultBases(fw).Count == 0;
        Directory.CreateDirectory(Path.Combine(fw, "il2native-cache"));
        c.True("505 the default base is the framework's il2native-cache, when it has one", none && CacheSettings.DefaultBases(fw).SequenceEqual([Path.Combine(fw, "il2native-cache")]));
        var oldDir = Environment.GetEnvironmentVariable("IL2NATIVE_CACHE_DIR");
        try
        {
            Environment.SetEnvironmentVariable("IL2NATIVE_CACHE_DIR", Path.Combine(root, "envoverlay"));
            using (var st = CacheStore.OpenDefault(fw, Key(), CacheSettings.FromEnvironment() with { Mode = CacheMode.On })!) st.Put(QueryKind.Import, Tier.Framework, B("d"), B("d"));
            c.True("505 OpenDefault writes to IL2NATIVE_CACHE_DIR, never beside the framework",
                Directory.GetFiles(Path.Combine(root, "envoverlay"), "*.seg", SearchOption.AllDirectories).Length == 1
                && Directory.GetFiles(fw, "*", SearchOption.AllDirectories).Length == 0);
        }
        finally { Environment.SetEnvironmentVariable("IL2NATIVE_CACHE_DIR", oldDir); }
    }

    // (506: the child processes. The test binary runs as one when IL2NATIVE_CACHECHECKS_CHILD is set, before Main.)
    [ModuleInitializer]
    internal static void ChildMode()
    {
        if (Environment.GetEnvironmentVariable("IL2NATIVE_CACHECHECKS_CHILD") is not { } spec) return;
        // (before Main, which sets the back end for every other run)
        IlCompiler.DefaultBackEnd ??= new Il2Native.Wasm.WasmTarget();
        var parts = spec.Split('|');
        if (parts[0] == "program")
        {
            var c = new Checks("cachechecks");
            int code = 1;
            try { Program(c, EndToEnd.FrameworkDir()!, parts[1], parts[2], parts[3]); code = c.Failed == 0 ? 0 : 1; }
            catch (Exception e) { Console.Error.WriteLine(e); code = 70; }
            finally { try { Directory.Delete(Build.Dir, true); } catch { } }
            Console.Out.Flush();
            Environment.Exit(code);
        }
        var (root, who, n) = (parts[1], parts[2], int.Parse(parts[3]));
        // (both start together: each waits for the go file, so the two writes overlap)
        var go = Path.Combine(root, "go");
        var until = DateTime.UtcNow.AddSeconds(30);
        while (!File.Exists(go) && DateTime.UtcNow < until) Thread.Sleep(5);
        using (var st = CacheStore.Open(root, Key(), On())!)
        {
            for (int i = 0; i < n; i++)
            {
                st.Put(QueryKind.Import, Tier.Framework, B($"{who}-{i}"), B($"value {who} {i}"));
                st.Put(QueryKind.Import, Tier.Framework, B($"shared-{i}"), B($"shared {i}"));
            }
        }
        Environment.Exit(0);
    }

    static void TwoWriters(Checks c, string root)
    {
        Directory.CreateDirectory(root);
        const int n = 20000;
        var procs = new List<Process>();
        foreach (var who in new[] { "a", "b" })
        {
            var psi = new ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
            if (Path.GetFileNameWithoutExtension(Environment.ProcessPath!) == "dotnet") psi.ArgumentList.Add(Assembly.GetEntryAssembly()!.Location);
            psi.Environment["IL2NATIVE_CACHECHECKS_CHILD"] = $"store|{root}|{who}|{n}";
            procs.Add(Process.Start(psi)!);
        }
        File.WriteAllText(Path.Combine(root, "go"), "");
        bool exited = procs.All(p => p.WaitForExit(120_000) && p.ExitCode == 0);
        foreach (var p in procs) { var err = p.StandardError.ReadToEnd(); if (err.Length > 0) c.Info("   child: " + err.Trim()); }
        c.True("506 two processes writing one store at once both finish", exited);
        using var st = CacheStore.Open(root, Key(), On())!;
        bool all = Enumerable.Range(0, n).All(i => Get(st, QueryKind.Import, Tier.Framework, $"a-{i}") == $"value a {i}" && Get(st, QueryKind.Import, Tier.Framework, $"b-{i}") == $"value b {i}"
            && Get(st, QueryKind.Import, Tier.Framework, $"shared-{i}") == $"shared {i}");
        c.True("506 every entry of both is there, in two segments, none ignored", all && st.Stats.SegmentsLoaded == 2 && st.Stats.SegmentsIgnored == 0);
        c.Eq("506 no temporary file is left", Directory.GetFiles(root, "*.tmp", SearchOption.AllDirectories).Length, 0);
    }

    static void TornSegments(Checks c, string root)
    {
        // five segments in one tier: one kept whole, one cut short, one with a byte of its index changed, one with no
        // trailer, one with a byte of a value changed
        string[] names = ["whole", "cut", "flipped", "trailerless", "valueflip"];
        foreach (var nm in names)
            using (var st = CacheStore.Open(root, Key(), On())!)
                for (int i = 0; i < 100; i++) st.Put(QueryKind.Import, Tier.Framework, B($"{nm}-{i}"), B($"{nm} value {i}"));
        // (each segment by what it holds: names sort by time to the millisecond, so not necessarily in writing order)
        var files = Directory.GetFiles(root, "*.seg", SearchOption.AllDirectories);
        c.Eq("507 one segment per compile", files.Length, 5);
        var segs = names.Select(nm => files.Single(f => File.ReadAllBytes(f).AsSpan().IndexOf(B(nm + " value 0")) >= 0)).ToArray();
        var cut = File.ReadAllBytes(segs[1]); File.WriteAllBytes(segs[1], cut[..(cut.Length * 2 / 3)]);
        // (the index is the segment's last part before the 28-byte trailer; the values follow the short header)
        var flip = File.ReadAllBytes(segs[2]); flip[flip.Length - 28 - 40] ^= 0x10; File.WriteAllBytes(segs[2], flip);
        var vflip = File.ReadAllBytes(segs[4]); int at = vflip.AsSpan().IndexOf("valueflip value 0"u8); vflip[at + 3] ^= 0x01; File.WriteAllBytes(segs[4], vflip);
        var tl = File.ReadAllBytes(segs[3]); File.WriteAllBytes(segs[3], tl[..^20]);
        File.WriteAllBytes(Path.Combine(Path.GetDirectoryName(segs[0])!, "zz-garbage.seg"), B("not a segment at all"));
        File.WriteAllBytes(Path.Combine(Path.GetDirectoryName(segs[0])!, "zz-empty.seg"), []);
        using (var st = CacheStore.Open(root, Key(), On())!)
        {
            var hits = names.Select(nm => Enumerable.Range(0, 100).Count(i => Get(st, QueryKind.Import, Tier.Framework, $"{nm}-{i}") == $"{nm} value {i}")).ToArray();
            c.Info($"507 entries found per segment: {string.Join(", ", hits)}; {st.Stats.SegmentsLoaded} loaded, {st.Stats.SegmentsIgnored} ignored");
            c.True("507 a torn segment, or one with a damaged index, is ignored whole; the whole one is read", hits[..4].SequenceEqual(new[] { 100, 0, 0, 0 }) && st.Stats.SegmentsLoaded == 2 && st.Stats.SegmentsIgnored == 5);
            c.True("507 a damaged value is a miss, the segment's other values hit", hits[4] == 99 && st.Stats.DamagedValues == 1 && Get(st, QueryKind.Import, Tier.Framework, "valueflip-0") == null);
            // (what the torn ones held is computed again and stored anew)
            st.Put(QueryKind.Import, Tier.Framework, B("cut-0"), B("cut value 0"));
        }
        using (var st = CacheStore.Open(root, Key(), On())!)
            c.True("507 an entry lost with a torn segment is stored again", Get(st, QueryKind.Import, Tier.Framework, "cut-0") == "cut value 0");
    }

    static void SizeCap(Checks c, string root)
    {
        var value = new byte[100_000];
        for (int k = 0; k < 6; k++)
        {
            using var st = CacheStore.Open(root, Key(), On(cap: 350_000))!;
            st.Put(QueryKind.Lowered, Tier.Framework, B("seg" + k), value);
            Thread.Sleep(20);   // (distinct times, so oldest is well defined)
        }
        var left = Directory.GetFiles(root, "*.seg", SearchOption.AllDirectories);
        long size = left.Sum(f => new FileInfo(f).Length);
        using var st2 = CacheStore.Open(root, Key(), On(cap: 350_000))!;
        bool newest = Get(st2, QueryKind.Lowered, Tier.Framework, "seg5") != null && Get(st2, QueryKind.Lowered, Tier.Framework, "seg4") != null;
        bool oldest = Get(st2, QueryKind.Lowered, Tier.Framework, "seg0") == null;
        c.Info($"508 after 6 segments of 100 kB under a 350 kB cap: {left.Length} left, {size} bytes");
        c.True("508 the cap drops whole segments, oldest first", size <= 350_000 && left.Length == 3 && newest && oldest);
    }

    static void Config(Checks c, string root)
    {
        c.True("509 IL2NATIVE_CACHE=off opens no store", CacheStore.Open(root, Key(), new CacheSettings(CacheMode.Off, null, false, CacheSettings.DefaultCap)) == null);
        var a = Key(); var b = Key(progHash: "other"); var d = Key(switches: "IL2NATIVE_X=1\n"); var e = a with { CompilerMvid = Guid.NewGuid() };
        c.True("509 the configuration directory depends on the compiler and the switches, not on the tiers' hashes",
            a.ConfigDirName == b.ConfigDirName && a.ConfigDirName != d.ConfigDirName && a.ConfigDirName != e.ConfigDirName);
        var old = Environment.GetEnvironmentVariable("IL2NATIVE_ZZ_CACHE_TEST");
        Environment.SetEnvironmentVariable("IL2NATIVE_ZZ_CACHE_TEST", "1");
        var withVar = ConfigKey.SwitchesFromEnvironment(("MaxPages", "0"));
        Environment.SetEnvironmentVariable("IL2NATIVE_ZZ_CACHE_TEST", old);
        var oldCache = Environment.GetEnvironmentVariable("IL2NATIVE_CACHE_STATS");
        Environment.SetEnvironmentVariable("IL2NATIVE_CACHE_STATS", "1");
        var withStats = ConfigKey.SwitchesFromEnvironment(("MaxPages", "0"));
        Environment.SetEnvironmentVariable("IL2NATIVE_CACHE_STATS", oldCache);
        var plain = ConfigKey.SwitchesFromEnvironment(("MaxPages", "0"));
        c.True("509 an IL2NATIVE_ switch is in the key, the cache's own are not, the compile's options are",
            withVar.Contains("IL2NATIVE_ZZ_CACHE_TEST=1\n") && withStats == plain && plain.EndsWith("+MaxPages=0\n"));
        c.True("509 the compiler's build is stable within a process", ConfigKey.CompilerBuild() == ConfigKey.CompilerBuild() && ConfigKey.CompilerBuild() != Guid.Empty);
        var fw = EndToEnd.FrameworkDir();
        if (fw != null) c.True("509 the framework hash is stable and covers framework.txt", ConfigKey.FrameworkHashOf(fw) == ConfigKey.FrameworkHashOf(fw) && ConfigKey.FrameworkHashOf(fw).Length == 32);
        var overlay = CacheSettings.DefaultOverlay();
        c.True("509 the default writable store is the user's cache directory, not beside the framework",
            (OperatingSystem.IsWindows() ? overlay.EndsWith(Path.Combine("il2native", "cache")) : overlay.EndsWith(Path.DirectorySeparatorChar + "il2native"))
            && CacheSettings.DefaultDir("/x/y/framework") == overlay);
        var oldFw = Environment.GetEnvironmentVariable("IL2NATIVE_FRAMEWORK");
        Environment.SetEnvironmentVariable("IL2NATIVE_FRAMEWORK", "/one/machine/framework");
        var k1 = ConfigKey.SwitchesFromEnvironment(("MaxPages", "0"));
        Environment.SetEnvironmentVariable("IL2NATIVE_FRAMEWORK", @"D:\another\framework");
        var k2 = ConfigKey.SwitchesFromEnvironment(("MaxPages", "0"));
        Environment.SetEnvironmentVariable("IL2NATIVE_FRAMEWORK", oldFw);
        c.True("509 the key is the same whatever path IL2NATIVE_FRAMEWORK names", k1 == k2 && !k1.Contains("IL2NATIVE_FRAMEWORK"));
    }
}
