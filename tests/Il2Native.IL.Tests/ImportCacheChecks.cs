using System.Collections;
using System.Reflection;
using System.Runtime.CompilerServices;
using Il2Native.IL.Cache;
using Il2Native.IL.Ir;
using Il2Native.IL.Reach;
using Internal.TypeSystem;
using Internal.TypeSystem.Ecma;

namespace Il2Native.IL.Tests;

/// <summary>The persisted import cache.
/// 510: every field of the types ImportCodec serializes (ImportFacts, MethodSummary, the type flow's, Val, MemKey) is one
/// it writes: a field added to the cache's records fails here until the codec writes it.
/// 511: every import a compile kept round-trips through ImportCodec: the object read back equals the one written, field
/// by field, and encodes to the same bytes (hello on the framework when there is one, and stub-CoreLib programs).
/// 512: a program compiled cold, warm and in verify mode: the same module bytes; the warm compile takes every import
/// from the store; verify mode compares every stored hit with a fresh import and finds them equal.
/// 513: across programs: one program's store serves another's imports (hits), and the second's module is its cold one.
/// 514: a damaged stored entry is a miss, never an error.
/// 515: programs side by side with the CoreLib (as the end-to-end suite builds them, so each counts as the framework's):
/// one program's entries do not load that program into another's compile, and the second's module is its cold one; also
/// with entries planted under every key the second compile looks up that name the first program's types.
/// 516: SymbolCodec.LoadsModules: off, an entity of a module the context has not loaded reads as CacheFormatException and
/// loads nothing; on (the default), it loads the module.</summary>
static class ImportCacheChecks
{
    static readonly string[] s_programs = ["01_static_arith", "03_objects", "04_strings", "05_exceptions"];

    public static void Run(Checks c)
    {
        c.Section("import cache: codec field coverage (510)");
        FieldCoverage(c);

        c.Section("import cache: round trip of every kept import (511)");
        foreach (var p in s_programs.Take(2))
        {
            var (_, scan) = WithCache("off", null, () => StubCompile(p));
            RoundTrip(c, p, scan);
        }
        var fw = EndToEnd.FrameworkDir();
        if (fw == null) c.Info("no framework (node tools/build-corelib.mjs, or IL2NATIVE_FRAMEWORK): hello's round trip skipped");
        else
        {
            var scan = WithCache("off", null, () =>
            {
                EndToEnd.CompileOnFramework(fw, "hello", "public static class P { public static void Main() { System.Console.WriteLine(\"Hello, World!\"); } }",
                    countObjects: false, out var info);
                return info.Imports;
            });
            RoundTrip(c, "hello (framework)", scan);
            if (Il2Native.IL.Types.IlContext.CanonEnabled)
            {
                var activation = WithCache("off", null, () =>
                {
                    const string src = """
                        using System;
                        sealed class Item<T> where T : class { public Item() { } }
                        static class P
                        {
                            public static void Main(string[] args)
                            {
                                var type = typeof(Item<>).MakeGenericType(Type.GetType(args[0])!);
                                GC.KeepAlive(Activator.CreateInstance(type));
                            }
                        }
                        """;
                    EndToEnd.CompileOnFramework(fw, "activation_importcache", src, countObjects: false, out var info);
                    return info.Imports;
                });
                c.True("511 made-type activation has its operand and source in kept imports",
                    activation?.Entries().Any(e => e.Summary.Flow?.Activations.Any(a =>
                        a.Type.Makes.Count > 0 && a.Site.Length > 0) == true) == true);
                RoundTrip(c, "made-type activation (framework)", activation);
            }
        }

        var root = Path.Combine(Build.Dir, "import-cache");
        c.Section("import cache: cold, warm, verify (512)");
        foreach (var p in s_programs) ColdWarmVerify(c, p, Path.Combine(root, "cwv-" + p));

        c.Section("import cache: across programs (513)");
        Across(c, s_programs[1], s_programs[2], Path.Combine(root, "across"));

        c.Section("import cache: damaged entries (514)");
        Damaged(c, s_programs[1], Path.Combine(root, "damaged"));

        c.Section("import cache: programs beside the CoreLib (515)");
        SideBySide(c, s_programs[1], s_programs[2], Path.Combine(root, "side"));

        c.Section("import cache: SymbolCodec.LoadsModules (516)");
        LoadsModules(c, s_programs[1], s_programs[2]);

        c.Section("import cache: one owner cannot close another's store");
        IndependentStores(c, root);
    }

    static void IndependentStores(Checks c, string root)
    {
        var (_, scan) = Compile("off", Path.Combine(root, "cache-ownership-fixture"), s_programs[0]);
        var entry = scan.Entries().First(e => e.Method.GetName() == "get_LiveBlocks");
        var otherEntry = scan.Entries().First(e => e.Method.GetName() == "Main");

        WithCache("on", Path.Combine(root, "cache-ownership-stores"), () =>
        {
            using var first = new ImportCache();
            using var second = new ImportCache();
            first.Put(entry.Method, [.. entry.Reads], entry.Facts, entry.Summary);
            second.Put(otherEntry.Method, [.. otherEntry.Reads], otherEntry.Facts, otherEntry.Summary);
            first.Flush();
            second.Flush();
            c.True("opening another cache does not close the first", first.StorePuts == 1);
            c.True("the second cache also owns its writes", second.StorePuts == 1);
            return 0;
        });
    }

    static string Source(string name) => File.ReadAllText(Build.Here("Programs/" + name + ".cs"));

    static readonly Dictionary<string, string> s_built = new();

    /// <summary>A program against the stub CoreLib, as EndToEnd.Compile, with its assembly built once (a compile keeps its
    /// file open, so it cannot be built again in this process while that compile's context lives).</summary>
    static (byte[] Module, ImportCache Cache) StubCompile(string name)
    {
        // (the CoreLib in a directory of its own, as a framework is: the program is then the program tier, and the CoreLib's
        // entries are shared between programs)
        var lib = Path.Combine(Build.Dir, "import-cache-fw", "System.Private.CoreLib.dll");
        if (!File.Exists(lib)) { Directory.CreateDirectory(Path.GetDirectoryName(lib)!); File.Copy(Build.CoreLib(), lib); }
        // (under a name of its own: the end-to-end suite builds the program by its name later in this process, and a
        // compile here keeps its file open)
        var asm = name + "_importcache";
        if (!s_built.TryGetValue(name, out var prog)) s_built[name] = prog = Build.Program(asm, Source(name));
        var ctx = new Il2Native.IL.Types.IlContext(TestConfiguration.Browser32);
        ctx.AddAssemblies([lib, prog]);
        ctx.SetCoreLib();
        var entry = ctx.Load(asm).EntryPoint ?? throw new Exception(name + " has no entry point");
        var comp = new Il2Native.IL.Lower.IlCompiler(ctx, TestConfiguration.BuildTarget(), checkedBuild: EndToEnd.s_checked);
        comp.LiveCounter = ctx.SystemModule.GetType("Il2Native.Runtime"u8, "Rt"u8).GetMethods().First(x => x.GetName() == "get_LiveBlocks");
        byte[] module = comp.Compile(entry);
        if (name == s_programs[0] && comp.DataflowRequests != 0)
            throw new Exception("The instrumented arithmetic fixture asked for a new dependency after scan.");
        return (module, comp.ScanImports ?? throw new Exception("The fixture did not use an import cache."));
    }

    /// <summary>Runs a compile with IL2NATIVE_CACHE (and IL2NATIVE_CACHE_DIR) set for it, then writes its entries to the store.</summary>
    static T WithCache<T>(string mode, string? dir, Func<T> compile)
    {
        var oldMode = Environment.GetEnvironmentVariable("IL2NATIVE_CACHE");
        var oldDir = Environment.GetEnvironmentVariable("IL2NATIVE_CACHE_DIR");
        Environment.SetEnvironmentVariable("IL2NATIVE_CACHE", mode);
        Environment.SetEnvironmentVariable("IL2NATIVE_CACHE_DIR", dir);
        try { return compile(); }
        finally
        {
            Environment.SetEnvironmentVariable("IL2NATIVE_CACHE", oldMode);
            Environment.SetEnvironmentVariable("IL2NATIVE_CACHE_DIR", oldDir);
        }
    }

    // ------------------------------------------------------------------ 510

    static void FieldCoverage(Checks c)
    {
        foreach (var (type, covered) in ImportCodec.Covered)
        {
            var declared = type.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly)
                .Select(f => f.Name.StartsWith('<') && f.Name.Contains(">k__BackingField") ? f.Name[1..f.Name.IndexOf('>')] : f.Name).ToList();
            var missing = declared.Where(n => !covered.Contains(n)).ToList();
            var stale = covered.Where(n => !declared.Contains(n)).ToList();
            c.True($"510 ImportCodec writes every field of {type.Name}" + (missing.Count > 0 ? ": not written: " + string.Join(", ", missing) : ""), missing.Count == 0);
            c.True($"510 ImportCodec's list for {type.Name} names only its fields" + (stale.Count > 0 ? ": no such field: " + string.Join(", ", stale) : ""), stale.Count == 0);
        }
    }

    // ------------------------------------------------------------------ 511

    static void RoundTrip(Checks c, string what, ImportCache? cache)
    {
        if (cache == null) { c.True($"511 {what}: a compile made an import cache", false); return; }
        var entries = cache.Entries().ToList();
        if (entries.Count == 0) { c.True($"511 {what}: the compile kept imports", false); return; }
        var ctx = (Il2Native.IL.Types.IlContext)entries[0].Method.Context;
        var codec = new ImportCodec(new SymbolCodec(ctx), _ => true);
        int ok = 0, unsupported = 0, flows = 0;
        var unsupportedDetails = new SortedSet<string>(StringComparer.Ordinal);
        string? firstBad = null;
        foreach (var (m, reads, facts, summary) in entries)
        {
            byte[] bytes;
            try
            {
                var w = new CacheWriter(256);
                codec.WriteReads(ref w, reads);
                codec.WriteResult(ref w, facts, summary);
                bytes = w.ToArray();
            }
            catch (CacheUnsupportedException error)
            {
                unsupported++;
                unsupportedDetails.Add($"{m}: {error.Message}");
                continue;
            }
            var r = new CacheReader(bytes);
            var reads2 = codec.ReadReads(ref r);
            var (facts2, summary2) = codec.ReadResult(ref r);
            bool same = r.AtEnd;
            var w2 = new CacheWriter(256);
            codec.WriteReads(ref w2, reads2);
            codec.WriteResult(ref w2, facts2, summary2);
            same &= w2.Written.SequenceEqual(bytes);
            string? diff = ReadsDiff(reads, reads2) ?? Deep.Diff(facts, facts2, "facts") ?? Deep.Diff(summary, summary2, "summary");
            if (summary.Flow != null) flows++;
            if (same && diff == null) ok++;
            else firstBad ??= $"{m}: {diff ?? "bytes differ"}";
        }
        if (what == "03_objects")
            c.True("511 virtual imports include ordered slot and implementation keys",
                entries.Any(e => e.Reads.Any(read => read.Kind == 'j' && read.Key is ValueTuple<MethodDesc, MethodDesc>)));
        c.Info($"{what}: {entries.Count} kept imports, {flows} with type flow, {unsupported} with no stable form");
        c.True($"511 {what}: every kept import reads back equal and encodes the same" + (firstBad != null ? ": " + firstBad : ""), firstBad == null && ok > 0);
        bool mostlyStable = unsupported * 20 <= entries.Count;
        c.True($"511 {what}: (almost) every kept import has a stable form ({unsupported} of {entries.Count} not)" +
            (mostlyStable ? "" : ": " + string.Join("; ", unsupportedDetails)), mostlyStable);
    }

    /// <summary>The reads read back: the same kinds, keys and indices, and each answer the same text, or for a long one, the
    /// hash it is stored as matching the original.</summary>
    static string? ReadsDiff(List<(char Kind, object Key, int Index, string Answer)> a, List<(char Kind, object Key, int Index, string Answer)> b)
    {
        if (a.Count != b.Count) return $"reads: {a.Count} vs {b.Count}";
        for (int i = 0; i < a.Count; i++)
        {
            if (a[i].Kind != b[i].Kind || !Equals(a[i].Key, b[i].Key) || a[i].Index != b[i].Index) return $"reads[{i}]: {a[i]} vs {b[i]}";
            if (!ImportCodec.AnswerMatches(b[i].Answer, a[i].Answer)) return $"reads[{i}].Answer";
            if (a[i].Answer.Length > ImportCodec.LongAnswer && ImportCodec.AnswerMatches(b[i].Answer, a[i].Answer + "x")) return $"reads[{i}]: a changed long answer still matches";
        }
        return null;
    }

    // ------------------------------------------------------------------ 512, 513, 514

    static (byte[] Module, ImportCache Cache) Compile(string mode, string dir, string program) =>
        WithCache(mode, dir, () => StubCompile(program));

    static void ColdWarmVerify(Checks c, string p, string dir)
    {
        var (off, _) = Compile("off", dir, p);
        var (cold, cc) = Compile("on", dir, p);
        var (warm, wc) = Compile("on", dir, p);
        var (verify, vc) = Compile("verify", dir, p);
        c.True($"512 {p}: cold, warm and verify modules are the off module", cold.AsSpan().SequenceEqual(off) && warm.AsSpan().SequenceEqual(off) && verify.AsSpan().SequenceEqual(off));
        c.True($"512 {p}: the cold compile wrote its imports ({cc.StorePuts})", cc.StorePuts > 0);
        c.True($"512 {p}: the warm compile took every import that missed in memory from the store ({wc.StoreHits} hits, {wc.Misses} misses)", wc.StoreHits > 0 && wc.Misses == 0);
        c.True($"512 {p}: verify mode compared every stored hit with a fresh import ({vc.StoreVerified} equal)", vc.StoreVerified == wc.StoreHits);
    }

    static void Across(Checks c, string a, string b, string dir)
    {
        var (bOff, _) = Compile("off", dir, b);
        Compile("on", dir + "-on", a);
        var (bWarm, bc) = Compile("on", dir + "-on", b);
        c.True($"513 {a}'s store serves {b}'s imports ({bc.StoreHits} hits, {bc.Misses} misses)", bc.StoreHits > 0);
        c.True($"513 {b} from {a}'s store is its cold module", bWarm.AsSpan().SequenceEqual(bOff));
        Compile("on", dir + "-verify", a);
        var (bVerify, vc) = Compile("verify", dir + "-verify", b);
        c.True($"513 verify mode finds {a}'s entries equal to fresh imports of {b} ({vc.StoreVerified})", vc.StoreVerified > 0 && bVerify.AsSpan().SequenceEqual(bOff));
    }

    /// <summary>A program built beside the CoreLib and the other programs, compiled with every assembly there as an input
    /// (EndToEnd.CompileOnFramework's way): the module and the modules the compile loaded.</summary>
    static string SharedDir()
    {
        var shared = Path.Combine(Build.Dir, "import-cache-shared");
        Directory.CreateDirectory(shared);
        var lib = Path.Combine(shared, "System.Private.CoreLib.dll");
        if (!File.Exists(lib)) File.Copy(Build.CoreLib(), lib);
        foreach (var p in s_programs.Skip(1).Take(2))
        {
            var asm = p + "_side";
            var dll = Path.Combine(shared, asm + ".dll");
            if (!File.Exists(dll)) File.Copy(Build.Program(asm, Source(p)), dll);
        }
        return shared;
    }

    /// <summary>A context over every assembly beside the CoreLib, with the CoreLib and <paramref name="name"/>'s program loaded.</summary>
    static Il2Native.IL.Types.IlContext SideContext(string name, out EcmaModule program)
    {
        var ctx = new Il2Native.IL.Types.IlContext(TestConfiguration.Browser32);
        ctx.AddAssemblies(Directory.GetFiles(SharedDir(), "*.dll").OrderBy(f => f, StringComparer.Ordinal));
        ctx.SetCoreLib();
        program = (EcmaModule)ctx.Load(name + "_side");
        return ctx;
    }

    static string[] Loaded(Il2Native.IL.Types.IlContext ctx) => ctx.Modules.Select(m => m.Assembly.GetName().Name!).ToArray();

    static (byte[] Module, string[] Loaded, ImportCache Cache) SideBySideCompile(string mode, string dir, string name)
    {
        return WithCache(mode, dir, () =>
        {
            var ctx = SideContext(name, out var program);
            var entry = program.EntryPoint ?? throw new Exception(name + " has no entry point");
            var comp = new Il2Native.IL.Lower.IlCompiler(ctx, TestConfiguration.BuildTarget(), checkedBuild: EndToEnd.s_checked);
            comp.LiveCounter = ctx.SystemModule.GetType("Il2Native.Runtime"u8, "Rt"u8).GetMethods().First(x => x.GetName() == "get_LiveBlocks");
            var bytes = comp.Compile(entry);
            return (bytes, Loaded(ctx), comp.ScanImports ?? throw new Exception("No scan cache."));
        });
    }

    static void SideBySide(Checks c, string a, string b, string dir)
    {
        var (bOff, offLoaded, _) = SideBySideCompile("off", dir, b);
        SideBySideCompile("on", dir, a);
        var (bWarm, warmLoaded, bc) = SideBySideCompile("on", dir, b);
        c.True($"515 {b} beside {a}: {a}'s entries load nothing into {b}'s compile (loaded: {string.Join(", ", warmLoaded.Except(offLoaded))})", !warmLoaded.Except(offLoaded).Any());
        c.True($"515 {b} beside {a}: the module is the off one ({bc.StoreHits} store hits)", bWarm.AsSpan().SequenceEqual(bOff));
        var (bVerify, _, _) = SideBySideCompile("verify", dir, b);
        c.True($"515 {b} beside {a}: verify mode's module is the off one", bVerify.AsSpan().SequenceEqual(bOff));

        // (planted: under every key b's compile looks up, an entry whose first read names a type of a's program)
        var pdir = dir + "-planted";
        var (_, _, plantedCache) = SideBySideCompile("on", pdir, b);
        var methods = plantedCache.Entries().Select(e => e.Method).ToList();
        var config = plantedCache.OpenedConfig;
        if (config == null || methods.Count == 0) { c.True($"515 {b}: a store was opened and imports kept", false); return; }
        var ctxA = SideContext(a, out var progA);
        var typeA = progA.GetAllTypes().First(t => t.GetName() != "<Module>");
        var w = new CacheWriter(64);
        w.Byte(ImportCodec.Version);
        new ImportCodec(new SymbolCodec(ctxA), _ => true).WriteReads(ref w, [('c', typeA, 0, "never")]);
        var planted = w.ToArray();
        var symbolsB = new SymbolCodec((Il2Native.IL.Types.IlContext)methods[0].Context);
        int written = 0;
        using (var store = CacheStore.Open(pdir + "-2", config, new CacheSettings(Il2Native.IL.Cache.CacheMode.On, pdir + "-2", false, CacheSettings.DefaultCap))!)
            foreach (var m in methods)
                foreach (var tier in new[] { Tier.Framework, Tier.Program })
                    store.Put(QueryKind.Import, tier, ImportCache.PersistedImports.KeyFor(symbolsB, m, 0), planted);
        foreach (var _ in methods) written += 2;
        var (bPlanted, plantedLoaded, _) = SideBySideCompile("on", pdir + "-2", b);   // (a store of the planted entries only: the first value for a key wins)
        c.True($"515 {b}: {written} planted entries naming {a}'s {typeA} load nothing (loaded: {string.Join(", ", plantedLoaded.Except(offLoaded))}) and give the off module",
            written > 0 && !plantedLoaded.Except(offLoaded).Any() && bPlanted.AsSpan().SequenceEqual(bOff));
    }

    static void LoadsModules(Checks c, string a, string b)
    {
        var ctxA = SideContext(a, out var progA);
        var typeA = progA.GetAllTypes().First(t => t.GetName() != "<Module>");
        var w = new CacheWriter(64);
        new SymbolCodec(ctxA).Write(ref w, typeA);
        var bytes = w.ToArray();
        var ctxB = SideContext(b, out _);
        var before = Loaded(ctxB);
        string? error = null;
        try { var r = new CacheReader(bytes); new SymbolCodec(ctxB) { LoadsModules = false }.ReadType(ref r); }
        catch (CacheFormatException e) { error = e.Message; }
        c.True($"516 LoadsModules off: {typeA} of a module not loaded reads as CacheFormatException ({error}) and loads nothing", error != null && Loaded(ctxB).SequenceEqual(before));
        var r2 = new CacheReader(bytes);
        var t2 = new SymbolCodec(ctxB).ReadType(ref r2);
        c.True($"516 LoadsModules on (the default): it loads the module and reads {t2}", t2.ToString() == typeA.ToString() && Loaded(ctxB).Length == before.Length + 1);
    }

    /// <summary>Damaged entries written through the store under every key the compile's imports have (both tiers, the first
    /// slots): a wrong format version, a truncated entry, and reads that do not decode. Each one must be a miss.</summary>
    static void Damaged(Checks c, string p, string dir)
    {
        var (off, oc) = Compile("off", dir, p);
        var methods = oc.Entries().Select(e => e.Method).ToList();
        var (_, probeCache) = Compile("on", dir + "-probe", p);
        var config = probeCache.OpenedConfig;
        if (config == null || methods.Count == 0) { c.True($"514 {p}: a store was opened and imports kept", false); return; }
        var symbols = new SymbolCodec((Il2Native.IL.Types.IlContext)methods[0].Context);
        byte[][] bad = [[0xEE, 1, 2, 3], [ImportCodec.Version], [ImportCodec.Version, 5, 9, 0xFF, 0xFF]];
        int written = 0;
        using (var store = CacheStore.Open(dir, config, new CacheSettings(Il2Native.IL.Cache.CacheMode.On, dir, false, CacheSettings.DefaultCap))!)
            foreach (var m in methods)
                foreach (var tier in new[] { Tier.Framework, Tier.Program })
                    for (int slot = 0; slot < bad.Length; slot++) { store.Put(QueryKind.Import, tier, ImportCache.PersistedImports.KeyFor(symbols, m, slot), bad[slot]); written++; }
        var (warm, wc) = Compile("on", dir, p);
        c.True($"514 {written} damaged entries: every one a miss ({wc.StoreHits} hits), the module the off one", written > 0 && wc.StoreHits == 0 && warm.AsSpan().SequenceEqual(off));
    }

    /// <summary>Structural equality of what ImportCodec writes: type-system entities by identity, the IR nodes the type flow
    /// names by id and type, collections in order, records and classes field by field (graphs: each pair of objects
    /// compared once).</summary>
    static class Deep
    {
        public static string? Diff(object? a, object? b, string path) => new Walker().Diff(a, b, path);

        sealed class Walker
        {
            readonly HashSet<(object, object)> _done = new(new PairComparer());

            public string? Diff(object? a, object? b, string path)
            {
                if (a == null || b == null) return a == null && b == null ? null : $"{path}: {a ?? "null"} vs {b ?? "null"}";
                if (a.GetType() != b.GetType()) return $"{path}: {a.GetType().Name} vs {b.GetType().Name}";
                switch (a)
                {
                    case TypeSystemEntity or string:
                    case ValueType when !IsStruct(a.GetType()):
                        return Equals(a, b) ? null : $"{path}: {a} vs {b}";
                    case Node na:
                        var nb = (Node)b;
                        return na.Id == nb.Id && na.Type == nb.Type ? null : $"{path}: node {na.Id} vs {nb.Id}";
                }
                if (!a.GetType().IsValueType)
                {
                    if (ReferenceEquals(a, FlowExpr.UnknownExpr) || ReferenceEquals(b, FlowExpr.UnknownExpr))
                        return ReferenceEquals(a, b) ? null : $"{path}: the unknown flow vs another";
                    if (!_done.Add((a, b))) return null;
                }
                if (a is IDictionary da)
                {
                    var db = (IDictionary)b;
                    if (da.Count != db.Count) return $"{path}: {da.Count} vs {db.Count} entries";
                    var ka = da.Keys.Cast<object>().ToList(); var kb = db.Keys.Cast<object>().ToList();
                    for (int i = 0; i < ka.Count; i++)
                        if ((Diff(ka[i], kb[i], $"{path}.key[{i}]") ?? Diff(da[ka[i]], db[kb[i]], $"{path}[{ka[i]}]")) is { } d) return d;
                    return null;
                }
                if (a is IEnumerable ea && a is not string)
                {
                    var la = ea.Cast<object?>().ToList(); var lb = ((IEnumerable)b).Cast<object?>().ToList();
                    if (la.Count != lb.Count) return $"{path}: {la.Count} vs {lb.Count} items";
                    for (int i = 0; i < la.Count; i++) if (Diff(la[i], lb[i], $"{path}[{i}]") is { } d) return d;
                    return null;
                }
                foreach (var f in a.GetType().GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic))
                    if (Diff(f.GetValue(a), f.GetValue(b), path + "." + f.Name) is { } d) return d;
                return null;
            }

            static bool IsStruct(Type t) => t.IsValueType && !t.IsPrimitive && !t.IsEnum;
        }

        sealed class PairComparer : IEqualityComparer<(object, object)>
        {
            public bool Equals((object, object) x, (object, object) y) => ReferenceEquals(x.Item1, y.Item1) && ReferenceEquals(x.Item2, y.Item2);
            public int GetHashCode((object, object) p) => HashCode.Combine(RuntimeHelpers.GetHashCode(p.Item1), RuntimeHelpers.GetHashCode(p.Item2));
        }
    }
}
