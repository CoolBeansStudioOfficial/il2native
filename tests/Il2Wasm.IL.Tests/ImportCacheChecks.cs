using System.Collections;
using System.Reflection;
using System.Runtime.CompilerServices;
using Il2Wasm.IL.Cache;
using Il2Wasm.IL.Ir;
using Il2Wasm.IL.Reach;
using Internal.TypeSystem;

namespace Il2Wasm.IL.Tests;

/// <summary>Shift 1 piece 2 (docs/design/SHIFT-1.md 3.2 Q1, 4.4, 6): the persisted import cache.
/// 510: every field of the types ImportCodec serializes (ImportFacts, MethodSummary, the type flow's, Val, MemKey) is one
/// it writes: a field added by shift 6 or shift 2 fails here until the codec writes it.
/// 511: every import a compile kept round-trips through ImportCodec: the object read back equals the one written, field
/// by field, and encodes to the same bytes (hello on the framework when there is one, and stub-CoreLib programs).
/// 512: a program compiled cold, warm and in verify mode: the same module bytes; the warm compile takes every import
/// from the store; verify mode compares every stored hit with a fresh import and finds them equal.
/// 513: across programs: one program's store serves another's imports (hits), and the second's module is its cold one.
/// 514: a damaged stored entry is a miss, never an error.</summary>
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
            WithCache("off", null, () => StubCompile(p));
            RoundTrip(c, p);
        }
        var fw = EndToEnd.FrameworkDir();
        if (fw == null) c.Info("no framework (node tools/build-corelib.mjs, or IL2WASM_FRAMEWORK): hello's round trip skipped");
        else
        {
            WithCache("off", null, () => EndToEnd.CompileOnFramework(fw, "hello", "public static class P { public static void Main() { System.Console.WriteLine(\"Hello, World!\"); } }"));
            RoundTrip(c, "hello (framework)");
        }

        var root = Path.Combine(Build.Dir, "import-cache");
        c.Section("import cache: cold, warm, verify (512)");
        foreach (var p in s_programs) ColdWarmVerify(c, p, Path.Combine(root, "cwv-" + p));

        c.Section("import cache: across programs (513)");
        Across(c, s_programs[1], s_programs[2], Path.Combine(root, "across"));

        c.Section("import cache: damaged entries (514)");
        Damaged(c, s_programs[1], Path.Combine(root, "damaged"));
    }

    static string Source(string name) => File.ReadAllText(Build.Here("Programs/" + name + ".cs"));

    static readonly Dictionary<string, string> s_built = new();

    /// <summary>A program against the stub CoreLib, as EndToEnd.Compile, with its assembly built once (a compile keeps its
    /// file open, so it cannot be built again in this process while that compile's context lives).</summary>
    static byte[] StubCompile(string name)
    {
        // (the CoreLib in a directory of its own, as a framework is: the program is then the program tier, and the CoreLib's
        // entries are shared between programs)
        var lib = Path.Combine(Build.Dir, "import-cache-fw", "System.Private.CoreLib.dll");
        if (!File.Exists(lib)) { Directory.CreateDirectory(Path.GetDirectoryName(lib)!); File.Copy(Build.CoreLib(), lib); }
        // (under a name of its own: the end-to-end suite builds the program by its name later in this process, and a
        // compile here keeps its file open)
        var asm = name + "_importcache";
        if (!s_built.TryGetValue(name, out var prog)) s_built[name] = prog = Build.Program(asm, Source(name));
        var ctx = new Il2Wasm.IL.Types.IlContext();
        ctx.AddAssemblies([lib, prog]);
        ctx.SetCoreLib();
        var entry = ctx.Load(asm).EntryPoint ?? throw new Exception(name + " has no entry point");
        var comp = new Il2Wasm.IL.Lower.IlCompiler(ctx) { Checked = EndToEnd.s_checked };
        comp.LiveCounter = ctx.SystemModule.GetType("Il2Wasm.Runtime"u8, "Rt"u8).GetMethods().First(x => x.GetName() == "get_LiveBlocks");
        return comp.Compile(entry);
    }

    /// <summary>Runs a compile with IL2WASM_CACHE (and IL2WASM_CACHE_DIR) set for it, then writes its entries to the store.</summary>
    static T WithCache<T>(string mode, string? dir, Func<T> compile)
    {
        var oldMode = Environment.GetEnvironmentVariable("IL2WASM_CACHE");
        var oldDir = Environment.GetEnvironmentVariable("IL2WASM_CACHE_DIR");
        Environment.SetEnvironmentVariable("IL2WASM_CACHE", mode);
        Environment.SetEnvironmentVariable("IL2WASM_CACHE_DIR", dir);
        try { return compile(); }
        finally
        {
            ImportCache.Last?.Flush();
            Environment.SetEnvironmentVariable("IL2WASM_CACHE", oldMode);
            Environment.SetEnvironmentVariable("IL2WASM_CACHE_DIR", oldDir);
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

    static void RoundTrip(Checks c, string what)
    {
        var cache = ImportCache.Last;
        if (cache == null) { c.True($"511 {what}: a compile made an import cache", false); return; }
        var entries = cache.Entries().ToList();
        if (entries.Count == 0) { c.True($"511 {what}: the compile kept imports", false); return; }
        var ctx = (Il2Wasm.IL.Types.IlContext)entries[0].Method.Context;
        var codec = new ImportCodec(new SymbolCodec(ctx), _ => true);
        int ok = 0, unsupported = 0, flows = 0;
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
            catch (CacheUnsupportedException) { unsupported++; continue; }
            var r = new CacheReader(bytes);
            var reads2 = codec.ReadReads(ref r);
            var (facts2, summary2) = codec.ReadResult(ref r);
            bool same = r.AtEnd;
            var w2 = new CacheWriter(256);
            codec.WriteReads(ref w2, reads2);
            codec.WriteResult(ref w2, facts2, summary2);
            same &= w2.Written.SequenceEqual(bytes);
            string? diff = Deep.Diff(reads, reads2, "reads") ?? Deep.Diff(facts, facts2, "facts") ?? Deep.Diff(summary, summary2, "summary");
            if (summary.Flow != null) flows++;
            if (same && diff == null) ok++;
            else firstBad ??= $"{m}: {diff ?? "bytes differ"}";
        }
        c.Info($"{what}: {entries.Count} kept imports, {flows} with type flow, {unsupported} with no stable form");
        c.True($"511 {what}: every kept import reads back equal and encodes the same" + (firstBad != null ? ": " + firstBad : ""), firstBad == null && ok > 0);
        c.True($"511 {what}: (almost) every kept import has a stable form ({unsupported} of {entries.Count} not)", unsupported * 20 <= entries.Count);
    }

    // ------------------------------------------------------------------ 512, 513, 514

    static (byte[] Module, ImportCache Cache) Compile(string mode, string dir, string program)
    {
        var bytes = WithCache(mode, dir, () => StubCompile(program));
        return (bytes, ImportCache.Last!);
    }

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

    /// <summary>Every stored import entry damaged inside a well-formed segment (its checksum recomputed): each one must be a miss.</summary>
    static void Damaged(Checks c, string p, string dir)
    {
        var (off, _) = Compile("off", dir, p);
        Compile("on", dir, p);
        int damaged = 0;
        foreach (var seg in Directory.GetFiles(dir, "*.seg", SearchOption.AllDirectories)) damaged += DamageValues(seg);
        var (warm, wc) = Compile("on", dir, p);
        c.True($"514 {damaged} damaged entries: every one a miss ({wc.StoreHits} hits), the module the off one", damaged > 0 && wc.StoreHits == 0 && warm.AsSpan().SequenceEqual(off));
    }

    /// <summary>Changes the first byte of every record's value (the entry's format version) and fixes the segment's checksum:
    /// a well-formed segment of entries the import codec must refuse.</summary>
    static int DamageValues(string seg)
    {
        var b = File.ReadAllBytes(seg);
        const int trailer = 4 + 8 + 8;
        int end = b.Length - trailer;
        uint count = System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(b.AsSpan(end));
        var r = new CacheReader(b.AsSpan(0, end));
        r.Raw(8); r.Byte(); r.String();
        var offsets = new List<int>();
        for (uint i = 0; i < count; i++)
        {
            r.Byte();
            r.Raw(r.Count());
            int vlen = r.Count();
            if (vlen > 0) offsets.Add(r.Position);
            r.Raw(vlen);
        }
        foreach (var o in offsets) b[o] = 0xEE;
        System.Buffers.Binary.BinaryPrimitives.WriteUInt64LittleEndian(b.AsSpan(end + 4), Checksum.Of(b.AsSpan(0, end)));
        File.WriteAllBytes(seg, b);
        return offsets.Count;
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
