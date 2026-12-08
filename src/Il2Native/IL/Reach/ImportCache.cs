#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using Il2Native.IL.Cache;
using Il2Native.IL.Ir;
using Internal.TypeSystem;
using Internal.TypeSystem.Ecma;

namespace Il2Native.IL.Reach;

/// <summary>Imports kept across the rounds of one compilation (on by default, IL2NATIVE_NO_IMPORT_CACHE=1: off; MEMORY-IR 3.4's phase 2),
/// and across compilations (IL2NATIVE_CACHE=on|verify; docs/design/SHIFT-1.md 3.2 Q1, shift 1 piece 2).
/// A method's import is its IL, the substitutions and switches, the compile-time calls (PureCalls, whose answers are a
/// function of the call since its memo is order-free) and the round before's facts. Of those only the facts change
/// between rounds, and the import reads them through RoundFacts' accessors: each read, with its answer, is recorded.
/// In a later round, when every recorded read gives the same answer from that round's facts, the import is the same.
/// Then the constant propagation and the first import are skipped: the body is imported once with the decisions kept
/// (ImportFacts), and the summary is the one made then. Summaries are never written after they are built
/// (ProgramFacts.Meet copies), so one can serve again.
///
/// <para>The persisted tier (<see cref="CacheStore"/>, IL2NATIVE_CACHE=on): every import kept is also written as its reads
/// and its result (Cache/ImportCodec.cs), under the method's stable key in the framework tier (keyed by the framework's
/// content hash) when the entry names nothing of the program, else in the program tier. The rest of the import's inputs
/// (the IL, the substitutions, the feature switches, Constants' build flags, every IL2NATIVE_* switch, the compiler build)
/// are the store's configuration and tier keys. A method has up to <see cref="Variants"/> entries (one per distinct
/// set of answers seen); an in-memory miss tries them in order and takes the first whose every read answers the same now.
/// IL2NATIVE_CACHE=verify: such a hit is not taken; the method is imported afresh, and when the import is kept its encoded
/// reads and result must equal the stored entry's, else the compile fails naming the method and the first differing
/// field.</para></summary>
public sealed class ImportCache
{
    public static readonly bool On = Environment.GetEnvironmentVariable("IL2NATIVE_NO_IMPORT_CACHE") != "1";

    sealed record Entry(List<(char Kind, object Key, int Index, string Answer)> Reads, ImportFacts? Facts, Il2Native.IL.Memory.MethodSummary Summary);

    readonly Dictionary<MethodDesc, Entry> _entries = new();
    public int Hits, Misses;
    /// <summary>The persisted tier's counts: hits taken from the store, entries tried that did not answer the same,
    /// entries written, entries that could not be written (an entity with no stable form), and verified hits.</summary>
    public int StoreHits, StoreStale, StorePuts, StoreUnsupported, StoreVerified;

    /// <summary>The compile has plugins (IlCompiler.Plugins): their rewrites (ProgramFacts.Rewrite) are an input of every import.
    /// With PluginConfig (the plugins' paths and hashes, MethodSource.ImportConfig) in the store's key the store stays on (F1,
    /// lead 010345); without it the store's tier is off for the compile, as before. Set by the compile that makes the cache
    /// (IlCompiler.ConfigureImportCache).</summary>
    public bool HasPlugins { get; set; }
    /// <summary>The compile's import configuration (MethodSource.ImportConfig: the plugins' paths and hashes among it), hashed into
    /// the store's key; null: not given.</summary>
    public string? PluginConfig { get; set; }

    /// <summary>The cache of the compile that started last (ImportCacheChecks reads its entries).</summary>
    internal static ImportCache? Last;

    /// <summary>Shift 1 measurement (docs/design/SHIFT-1.md 3.5): IL2NATIVE_IMPORT_DUMP=file writes, at exit, each kept import's
    /// method and its reads with their answers as stable text, one line per method, sorted; two programs' files compared say
    /// how many imports a cache persisted from one would serve in the other.</summary>
    static readonly string? s_dump = Environment.GetEnvironmentVariable("IL2NATIVE_IMPORT_DUMP") is { Length: > 0 } d ? d : null;
    static readonly List<ImportCache> s_all = [];

    /// <summary>sameCompile: a second cache of the compile that is running (CompileDataflow's lowering cache over the engine's), which
    /// must not close the compile's other caches, whose engine resumes after it.</summary>
    public ImportCache(bool sameCompile = false)
    {
        if (sameCompile)
        {
            lock (s_live) s_live.Add(this);
            Last = this;
            return;
        }
        lock (s_live)
        {
            // (a new compile: the compiles before it in this process are done, their stores are written now; the last one's at exit)
            foreach (var c in s_live) c.Close();
            s_live.Clear();
            if (!s_exitHooked) { s_exitHooked = true; AppDomain.CurrentDomain.ProcessExit += (_, _) => { lock (s_live) foreach (var c in s_live) c.Close(); }; }
            s_live.Add(this);
        }
        Last = this;
        if (s_dump == null) return;
        lock (s_all)
        {
            if (s_all.Count == 0) AppDomain.CurrentDomain.ProcessExit += (_, _) => Dump();
            s_all.Add(this);
        }
    }

    static readonly List<ImportCache> s_live = [];
    static bool s_exitHooked;

    static void Dump()
    {
        var lines = new SortedDictionary<string, string>(StringComparer.Ordinal);
        foreach (var c in s_all)
            foreach (var (m, e) in c._entries)
            {
                var parts = new List<string>(e.Reads.Count);
                foreach (var r in e.Reads) parts.Add($"{r.Kind}|{r.Key}|{r.Index}|{r.Answer}");
                lines[m.ToString()!] = string.Join("\u001f", parts);
            }
        var text = new List<string>(lines.Count);
        foreach (var kv in lines) text.Add(kv.Key + "\t" + kv.Value);
        System.IO.File.WriteAllLines(s_dump!, text);
    }

    /// <summary>A cache this one reads but never writes (CompileDataflow: lowering's own cache over the engine's, so that an import
    /// lowering made, under its view of the final facts, is never an answer the engine takes when it resumes).</summary>
    public ImportCache? ReadFrom;

    static readonly bool s_noReadDedup = Environment.GetEnvironmentVariable("IL2NATIVE_NO_READ_DEDUP") == "1";
    static void DedupReads(List<(char, object, int, string)> reads)
    {
        if (reads.Count < 2) return;
        var seen = new HashSet<(char, object, int)>(reads.Count);
        int k = 0;
        for (int i = 0; i < reads.Count; i++)
            if (seen.Add((reads[i].Item1, reads[i].Item2, reads[i].Item3))) reads[k++] = reads[i];
        if (k < reads.Count) reads.RemoveRange(k, reads.Count - k);
    }

    internal void Put(MethodDesc m, List<(char, object, int, string)> reads, ImportFacts? facts, Il2Native.IL.Memory.MethodSummary summary)
    {
        (byte[] Bytes, Tier Tier)? pending = null;
        // (a read asked again in one import has the same answer: only its first is kept. Whether an import asks it again
        // depends on memos earlier imports filled (a slot's implementations, a return), so the list would differ between
        // compiles that import the same method the same way: the cache job's verify, HasCustomFormatter's 'i' reads twice
        // each in one compile and once in the next. IL2NATIVE_NO_READ_DEDUP=1: every read kept)
        if (!s_noReadDedup) DedupReads(reads);
        lock (_lock)
        {
            // (one copy of each answer: a slot's implementations as text can be long, and many imports read the same)
            for (int i = 0; i < reads.Count; i++)
            {
                var r = reads[i];
                if (r.Item4.Length < 64) continue;
                if (_answers.TryGetValue(r.Item4, out var same)) reads[i] = (r.Item1, r.Item2, r.Item3, same);
                else _answers.Add(r.Item4, r.Item4);
            }
            reads.TrimExcess();
            _entries[m] = new Entry(reads, facts, summary);
            if (_verifyPending.Remove(m, out var p)) pending = p;
        }
        if (Persisted(m) is { } st) st.Put(m, reads, facts, summary, this, pending);
    }

    /// <summary>Hit and Put may be called from several threads at once (the engine's import batches, shift 1 piece 5):
    /// the cache's own tables are under this lock; the facts are re-asked outside it.</summary>
    readonly object _lock = new();

    readonly Dictionary<string, string> _answers = new(StringComparer.Ordinal);

    /// <summary>The kept import, when the facts answer every read it made as before.</summary>
    internal (ImportFacts? Facts, Il2Native.IL.Memory.MethodSummary Summary)? Hit(MethodDesc m, RoundFacts facts)
    {
        Entry? e; int round;
        lock (_lock)
        {
            _verifyPending.Remove(m); _entries.TryGetValue(m, out e);
            if (!_rounds.TryGetValue(facts, out round)) _rounds[facts] = round = Math.Min(_rounds.Count + 1, RoundSlots - 1);
        }
        if (e != null && Same(e.Reads, facts)) { Interlocked.Increment(ref Hits); Interlocked.Increment(ref _byRound[round, 0]); return (e.Facts, e.Summary); }
        // (lowering's cache over the engine's, CompileDataflow: the engine's kept imports answer it, never the other way)
        if (ReadFrom?.KeptInMemory(m, facts) is { } read) { Interlocked.Increment(ref Hits); Interlocked.Increment(ref _byRound[round, 0]); return read; }
        // (the recorded reads decide, in any round: an answer the facts give differently is a miss; a stored entry naming a
        // module this compile has not loaded does not decode (SymbolCodec.LoadsModules off), a miss, so it loads nothing)
        if (Persisted(m) is { } st && st.Hit(m, facts, this) is { } hit)
        {
            if (st.Verify)
            {
                lock (_lock) _verifyPending[m] = (hit.Bytes, hit.Tier);
                Interlocked.Increment(ref Misses);
                return null;
            }
            Interlocked.Increment(ref StoreHits); Interlocked.Increment(ref Hits); Interlocked.Increment(ref _byRound[round, 1]);
            lock (_lock) _entries[m] = new Entry(hit.Reads, hit.Facts, hit.Summary);
            return (hit.Facts, hit.Summary);
        }
        Interlocked.Increment(ref Misses); Interlocked.Increment(ref _byRound[round, 2]);
        return null;
    }

    /// <summary>The kept import in this cache's memory (not the store), when the facts answer every read as before.</summary>
    (ImportFacts? Facts, Il2Native.IL.Memory.MethodSummary Summary)? KeptInMemory(MethodDesc m, RoundFacts facts)
    {
        Entry? e;
        lock (_lock) _entries.TryGetValue(m, out e);
        // (the engine's imports answer lowering's view whatever its mode, as before the mode was a read: ProgramFacts.Import)
        return e != null && Same(e.Reads, facts, anyMode: true) ? (e.Facts, e.Summary) : null;
    }

    static bool Same(List<(char Kind, object Key, int Index, string Answer)> reads, RoundFacts facts, bool anyMode = false) => FirstStale(reads, facts, anyMode) == '\0';

    /// <summary>The kind of the first read the facts answer differently ('\0': none); anyMode: the view's mode ('o') not asked.</summary>
    static char FirstStale(List<(char Kind, object Key, int Index, string Answer)> reads, RoundFacts facts, bool anyMode = false)
    {
        foreach (var (kind, key, index, answer) in reads)
            if (!(anyMode && kind == 'o') && !ImportCodec.AnswerMatches(answer, facts.Answer(kind, key, index))) return kind;
        return '\0';
    }

    // (IL2NATIVE_CACHE_STATS: the compile's rounds in the order they first ask (round 1 is the first that does: round 0 imports
    // with no facts before it and asks nothing), each with its in-compile hits, store hits and misses; the stored entries
    // found stale, by the kind of their first differing read)
    const int RoundSlots = 10;
    readonly Dictionary<RoundFacts, int> _rounds = new(ReferenceEqualityComparer.Instance);
    readonly int[,] _byRound = new int[RoundSlots, 3];
    internal readonly int[] StaleByKind = new int[128];

    string RoundStats()
    {
        var parts = new List<string>();
        for (int r = 1; r < RoundSlots; r++)
            if (_byRound[r, 0] + _byRound[r, 1] + _byRound[r, 2] > 0) parts.Add($"round {r}: {_byRound[r, 0]}+{_byRound[r, 1]} store/{_byRound[r, 2]} missed");
        var staleParts = new List<string>();
        for (int k = 0; k < 128; k++) if (StaleByKind[k] > 0) staleParts.Add($"{(char)k}={StaleByKind[k]}");
        var stale = string.Join(" ", staleParts);
        return $"import cache by round (in-compile+store hits/misses): {string.Join(", ", parts)}; stale by first differing read: {(stale.Length == 0 ? "none" : stale)}";
    }

    /// <summary>IL2NATIVE_CACHE=verify: the stored entry that answered the reads of the import running now, to compare with
    /// what that import keeps (Put).</summary>
    readonly Dictionary<MethodDesc, (byte[] Bytes, Tier Tier)> _verifyPending = new();

    // ------------------------------------------------------------------ the persisted tier

    PersistedImports? _persisted;
    bool _persistedTried;

    /// <summary>The store's side, opened at the first import that consults it (the compile's switches are set by then);
    /// null when IL2NATIVE_CACHE is off.</summary>
    PersistedImports? Persisted(MethodDesc m)
    {
        if (Volatile.Read(ref _persistedTried)) return _persisted;
        lock (_lock)
        {
            if (_persistedTried) return _persisted;
            var settings = CacheSettings.FromEnvironment();
            if (settings.Mode != CacheMode.Off && HasPlugins && PluginConfig == null)
            {
                if (settings.Stats) Console.Error.WriteLine("import cache: the store is off for this compile: it has plugins (their rewrites are not in the store's key)");
            }
            else if (settings.Mode != CacheMode.Off && m.Context is Il2Native.IL.Types.IlContext ctx) _persisted = PersistedImports.Open(settings, ctx, HasPlugins ? PluginConfig : null);
            Volatile.Write(ref _persistedTried, true);
            return _persisted;
        }
    }

    void Close()
    {
        PersistedImports? p;
        lock (_lock) { p = _persisted; _persisted = null; _persistedTried = true; }
        if (p == null) return;
        if (p.Stats) Console.Error.WriteLine($"import cache: {Hits} hits ({StoreHits} from the store, {StoreVerified} verified), {Misses} misses, {StoreStale} stored entries stale, {StorePuts} written, {StoreUnsupported} not cacheable");
        if (p.Stats) Console.Error.WriteLine(RoundStats());
        p.Dispose();
    }

    /// <summary>Writes this compile's entries to the store now (otherwise at the next compile's start or at exit).</summary>
    internal void Flush() => Close();

    /// <summary>The kept imports, for ImportCacheChecks: each method with its reads and result.</summary>
    internal IEnumerable<(MethodDesc Method, List<(char Kind, object Key, int Index, string Answer)> Reads, ImportFacts? Facts, Il2Native.IL.Memory.MethodSummary Summary)> Entries()
    {
        List<KeyValuePair<MethodDesc, Entry>> all;
        lock (_lock) all = new List<KeyValuePair<MethodDesc, Entry>>(_entries);
        foreach (var (m, e) in all) yield return (m, e.Reads, e.Facts, e.Summary);
    }

    /// <summary>The store's side of the cache for one compile: opened at the first import that consults it, with the
    /// configuration read then (the compile's switches are set before its first round imports).</summary>
    internal sealed class PersistedImports : IDisposable
    {
        /// <summary>Entries kept per method and tier (distinct answer sets: a method a few programs import differently).</summary>
        public const int Variants = 8;
        const byte KeyPrefix = (byte)'I';

        readonly CacheStore _store;
        readonly SymbolCodec _symbols;
        readonly ImportCodec _codec;
        readonly Il2Native.IL.Types.IlContext _ctx;
        readonly HashSet<string> _programTags;
        readonly Dictionary<MethodDesc, List<Variant>> _variants = new();
        public readonly bool Verify, Stats;
        readonly object _lock = new();

        /// <summary>A stored entry: its bytes, its reads (decoded at its first use by Hit, never by Put: decoding resolves
        /// what the entry names), and its result (decoded at its first hit).</summary>
        sealed class Variant(Tier tier, byte[] bytes, List<(char Kind, object Key, int Index, string Answer)>? reads, int resultAt)
        {
            public readonly Tier Tier = tier;
            public readonly byte[] Bytes = bytes;
            public List<(char Kind, object Key, int Index, string Answer)>? Reads = reads;   // null: not decoded yet, or Bad
            public int ResultAt = resultAt;
            public bool Decoded = reads != null;
            public (ImportFacts? Facts, Il2Native.IL.Memory.MethodSummary Summary)? Result;
            public bool Bad;
        }

        PersistedImports(CacheStore store, Il2Native.IL.Types.IlContext ctx, Func<ModuleDesc, bool> isFramework, HashSet<string> programTags, CacheSettings settings)
        {
            _store = store; _ctx = ctx; _programTags = programTags;
            _symbols = new SymbolCodec(ctx) { IsFrameworkModule = m => isFramework(m), LoadsModules = false };
            _codec = new ImportCodec(_symbols, isFramework);
            Verify = settings.Mode == CacheMode.Verify; Stats = settings.Stats;
        }

        /// <summary>The configuration key of the store opened last (ImportCacheChecks).</summary>
        internal static ConfigKey? LastConfig;

        /// <summary>The store for the compile whose type system is <paramref name="ctx"/>; null when it cannot be used.</summary>
        public static PersistedImports? Open(CacheSettings settings, Il2Native.IL.Types.IlContext ctx, string? pluginConfig = null)
        {
            try
            {
                var (key, isFramework, programTags, fwDir) = Config(ctx, pluginConfig);
                var store = CacheStore.OpenDefault(fwDir, key, settings);
                LastConfig = key;
                return store == null ? null : new PersistedImports(store, ctx, isFramework, programTags, settings);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                Console.Error.WriteLine($"warning: the import cache cannot be used ({e.Message}); compiling without it");
                return null;
            }
        }

        // ---- the configuration

        static readonly Dictionary<string, (string Stamp, string Hash)> s_hashes = new(StringComparer.Ordinal);

        /// <summary>The store's key: the compiler build; the framework tier's hash (the assemblies loadable from the
        /// system module's directory, its natives and substitutions lists); the program tier's (every other assembly);
        /// and every switch an import depends on that is no fact (the IL2NATIVE_* environment, the feature switches,
        /// Constants' build flags).</summary>
        static (ConfigKey Key, Func<ModuleDesc, bool> IsFramework, HashSet<string> ProgramTags, string FwDir) Config(Il2Native.IL.Types.IlContext ctx, string? pluginConfig)
        {
            var sys = (EcmaModule)ctx.SystemModule;
            var sysPath = ctx.PathOf(sys.Assembly.GetName().Name!) ?? throw new IOException("the core library has no file");
            var fwDir = Path.GetDirectoryName(Path.GetFullPath(sysPath))!;
            var fw = new List<string>(); var prog = new List<string>();
            var paths = new SortedSet<string>(StringComparer.Ordinal);
            foreach (var ap in ctx.AssemblyPaths) paths.Add(Path.GetFullPath(ap));
            foreach (var p in paths)
                (string.Equals(Path.GetDirectoryName(p), fwDir, StringComparison.Ordinal) ? fw : prog).Add(p);
            foreach (var txt in new[] { "il2native.natives.txt", "il2native.substitutions.txt" })
                if (File.Exists(Path.Combine(fwDir, txt))) fw.Add(Path.Combine(fwDir, txt));
            var fwNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var f in fw) fwNames.Add(Path.GetFileNameWithoutExtension(f));
            // (the program's assemblies as the type system prints them, "[Name]": an answer that names one is the program's)
            var programTags = new HashSet<string>(StringComparer.Ordinal);
            foreach (var p in prog) programTags.Add("[" + Trim(Path.GetFileNameWithoutExtension(p)) + "]");
            var features = typeof(Features).GetField("s_values", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)?.GetValue(null) as Dictionary<string, string>
                ?? throw new IOException("the feature switches cannot be read");
            var switches = ConfigKey.SwitchesFromEnvironment(
                ("query", "import" + ImportCodec.Version),
                ("features", FeatureText(features)),
                ("checked", Constants.CheckedBuild ? "1" : "0"), ("counted", Constants.ObjectsCounted ? "1" : "0"),
                ("threads", Constants.Threads ? "1" : "0"), ("generations", Constants.Generations ? "1" : "0"),
                // (a feature restart turns these on too: an import made with Rt.FramesWanted 0 is no answer once it is 1, f503)
                ("firstchance", Constants.FirstChance ? "1" : "0"), ("frames", Constants.Frames ? "1" : "0"),
                ("memstats", Constants.MemStats ? "1" : "0"), ("nothreads", Il2Native.IL.Lower.IlCompiler.NoThreads ? "1" : "0"), ("canon", Il2Native.IL.Types.IlContext.CanonEnabled ? "1" : "0"),
                // (F1: the plugins' paths and hashes, so that a store made with other plugins, or none, answers nothing here)
                ("plugins", pluginConfig == null ? "none" : Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(pluginConfig)))));
            var key = new ConfigKey(ConfigKey.CompilerBuild(), Hash(fw), Hash(prog), switches);
            return (key, m => m is EcmaModule em && fwNames.Contains(em.Assembly.GetName().Name!) && ctx.PathOf(em.Assembly.GetName().Name!) is { } p && string.Equals(Path.GetDirectoryName(Path.GetFullPath(p)), fwDir, StringComparison.Ordinal), programTags, fwDir);

            static string FeatureText(Dictionary<string, string> features)
            {
                var sorted = new SortedDictionary<string, string>(features, StringComparer.Ordinal);
                var parts = new List<string>(sorted.Count);
                foreach (var kv in sorted) parts.Add(kv.Key + "=" + kv.Value);
                return string.Join(";", parts);
            }

            static string Trim(string n) => n.StartsWith("System.Private.", StringComparison.Ordinal) ? n["System.Private.".Length..] : n;
        }

        /// <summary>The content hash of files, remembered per process while their sizes and times stay the same (the framework is
        /// hashed once for all the compiles of a test run).</summary>
        static string Hash(List<string> files)
        {
            var stampParts = new List<string>(files.Count);
            foreach (var f in files) { var i = new FileInfo(f); stampParts.Add(f + " " + i.Length + " " + i.LastWriteTimeUtc.Ticks); }
            var stamp = string.Join("\n", stampParts);
            lock (s_hashes)
            {
                if (s_hashes.TryGetValue(stamp, out var h)) return h.Hash;
                var hash = ConfigKey.HashFiles(files);
                s_hashes[stamp] = (stamp, hash);
                return hash;
            }
        }

        // ---- keys and entries

        byte[] KeyOf(MethodDesc m, int slot) => KeyFor(_symbols, m, slot);

        /// <summary>The store key of a method's entry number <paramref name="slot"/> (ImportCacheChecks writes damaged entries under it).</summary>
        internal static byte[] KeyFor(SymbolCodec symbols, MethodDesc m, int slot)
        {
            var w = new CacheWriter(64);
            w.Byte(KeyPrefix);
            symbols.Write(ref w, m);
            w.Count(slot);
            return w.ToArray();
        }

        /// <summary>The stored entries of a method, both tiers (their bytes: nothing decoded).</summary>
        List<Variant> VariantsOf(MethodDesc m)
        {
            if (_variants.TryGetValue(m, out var l)) return l;
            l = [];
            foreach (var tier in new[] { Tier.Framework, Tier.Program })
            {
                for (int slot = 0; slot < Variants; slot++)
                {
                    if (!_store.TryGet(QueryKind.Import, tier, KeyOf(m, slot), out var v)) break;
                    l.Add(new Variant(tier, v.ToArray(), null, 0));
                }
            }
            return _variants[m] = l;
        }

        /// <summary>An entry's reads, decoded at its first use (under the lock); false when it does not decode.</summary>
        bool DecodeReads(Variant v)
        {
            if (v.Decoded) return v.Reads != null;
            v.Decoded = true;
            try
            {
                var r = new CacheReader(v.Bytes);
                if (r.Byte() != ImportCodec.Version) throw new CacheFormatException("version");
                v.Reads = _codec.ReadReads(ref r);
                v.ResultAt = r.Position;
            }
            catch (CacheFormatException) { v.Reads = null; v.Bad = true; }
            return v.Reads != null;
        }

        public (List<(char Kind, object Key, int Index, string Answer)> Reads, ImportFacts? Facts, Il2Native.IL.Memory.MethodSummary Summary, byte[] Bytes, Tier Tier)? Hit(MethodDesc m, RoundFacts facts, ImportCache owner)
        {
            Variant[] vs;
            lock (_lock)
            {
                try { vs = [.. VariantsOf(m)]; }
                catch (CacheUnsupportedException) { return null; }
            }
            foreach (var v in vs)
            {
                List<(char, object, int, string)>? reads;
                lock (_lock) reads = DecodeReads(v) ? v.Reads : null;
                if (reads == null || v.Bad) continue;
                if (FirstStale(reads, facts) is var k and not '\0') { Interlocked.Increment(ref owner.StoreStale); Interlocked.Increment(ref owner.StaleByKind[k & 127]); continue; }
                (ImportFacts? Facts, Il2Native.IL.Memory.MethodSummary Summary) result;
                lock (_lock)
                {
                    if (v.Result == null)
                    {
                        try
                        {
                            var r = new CacheReader(v.Bytes.AsSpan(v.ResultAt));
                            v.Result = _codec.ReadResult(ref r);
                            r.ExpectEnd();
                        }
                        catch (CacheFormatException) { v.Bad = true; continue; }
                    }
                    result = v.Result.Value;
                }
                // (a copy of the reads: Put may intern their answers in place)
                return (new List<(char, object, int, string)>(reads), result.Facts, result.Summary, v.Bytes, v.Tier);
            }
            return null;
        }

        /// <summary>The entry's bytes: version, reads, result; and its tier (the program's when anything in it, or any answer,
        /// names the program).</summary>
        (byte[] Bytes, Tier Tier, List<(string, int)> Trace) Encode(MethodDesc m, List<(char, object, int, string)> reads, ImportFacts? facts, Il2Native.IL.Memory.MethodSummary summary, bool trace)
        {
            var w = new CacheWriter(256);
            _codec.NamesProgram = false;
            var t = trace ? new List<(string, int)>() : null;
            _codec.Trace = t;
            try
            {
                w.Byte(ImportCodec.Version);
                _codec.WriteReads(ref w, reads);
                _codec.WriteResult(ref w, facts, summary);
            }
            finally { _codec.Trace = null; }
            bool program = _codec.NamesProgram || _symbols.TierOf(m) == Tier.Program;
            if (!program && _programTags.Count > 0)
                foreach (var r in reads)
                {
                    foreach (var tag in _programTags) if (r.Item4.Contains(tag, StringComparison.Ordinal)) { program = true; break; }
                    if (program) break;
                }
            return (w.ToArray(), program ? Tier.Program : Tier.Framework, t ?? []);
        }

        /// <summary>F1's cold path (design 005155, point 4): the entries this compile puts, encoded and written at Dispose, not on the
        /// import path. They hold nothing the in-memory tier doesn't hold already (the same reads and summary objects), so no
        /// budget bounds them. Verify mode compares at Put as before. IL2NATIVE_CACHE_EAGER=1: encoded at Put.</summary>
        readonly List<(MethodDesc M, List<(char, object, int, string)> Reads, ImportFacts? Facts, Il2Native.IL.Memory.MethodSummary Summary, ImportCache Owner)> _deferred = [];
        static readonly bool s_eager = Environment.GetEnvironmentVariable("IL2NATIVE_CACHE_EAGER") == "1";

        public void Put(MethodDesc m, List<(char, object, int, string)> reads, ImportFacts? facts, Il2Native.IL.Memory.MethodSummary summary, ImportCache owner, (byte[] Bytes, Tier Tier)? pending)
        {
            if (pending == null && !Verify && !s_eager) { lock (_lock) _deferred.Add((m, reads, facts, summary, owner)); return; }
            PutNow(m, reads, facts, summary, owner, pending);
        }

        void PutNow(MethodDesc m, List<(char, object, int, string)> reads, ImportFacts? facts, Il2Native.IL.Memory.MethodSummary summary, ImportCache owner, (byte[] Bytes, Tier Tier)? pending)
        {
            lock (_lock)
            {
                byte[] bytes; Tier tier; List<(string, int)> trace;
                try { (bytes, tier, trace) = Encode(m, reads, facts, summary, pending != null); }
                catch (CacheUnsupportedException)
                {
                    Interlocked.Increment(ref owner.StoreUnsupported);
                    if (pending != null) throw new InvalidOperationException($"import cache verify: {m} was answered by the store, but its fresh import has no stable form");
                    return;
                }
                if (pending is { } p)
                {
                    if (ImportCodec.FirstDifference(bytes, p.Bytes, trace) is { } diff)
                    {
                        // (IL2NATIVE_CACHE_VERIFY_DIFF=1: both entries' reads, the stored one decoded)
                        if (Environment.GetEnvironmentVariable("IL2NATIVE_CACHE_VERIFY_DIFF") == "1")
                        {
                            Console.Error.WriteLine($"verify diff {m}: fresh reads:");
                            foreach (var x in reads) Console.Error.WriteLine($"  {x.Item1}|{x.Item2}|{x.Item3}|{x.Item4}");
                            try
                            {
                                var rr = new CacheReader(p.Bytes.AsSpan(1));
                                Console.Error.WriteLine("  stored reads:");
                                foreach (var x in _codec.ReadReads(ref rr)) Console.Error.WriteLine($"  {x.Kind}|{x.Key}|{x.Index}|{x.Answer}");
                            }
                            catch (Exception ex) { Console.Error.WriteLine("  stored reads do not decode: " + ex.Message); }
                        }
                        throw new InvalidOperationException($"import cache verify: the stored import of {m} differs from a fresh one at {diff}");
                    }
                    Interlocked.Increment(ref owner.StoreVerified);
                    return;
                }
                if (Verify) CheckRoundTrip(m, bytes, trace);
                List<Variant> vs;
                try { vs = VariantsOf(m); }
                catch (CacheUnsupportedException) { Interlocked.Increment(ref owner.StoreUnsupported); return; }
                int inTier = 0;
                foreach (var v in vs)
                {
                    if (v.Tier != tier) continue;
                    inTier++;
                    if (v.Bytes.AsSpan().SequenceEqual(bytes)) return;   // (kept already)
                }
                if (inTier >= Variants) return;
                _store.Put(QueryKind.Import, tier, KeyOf(m, inTier), bytes);
                // (seen by this compile's later rounds too: the result is the one kept in memory, the reads a copy)
                int resultAt = trace.Count > 0 ? trace.Find(x => x.Item1 == "ImportFacts").Item2 : ResultOffset(bytes);
                vs.Add(new Variant(tier, bytes, new List<(char, object, int, string)>(reads), resultAt) { Result = (facts, summary) });
                Interlocked.Increment(ref owner.StorePuts);
            }
        }

        int ResultOffset(byte[] bytes)
        {
            var r = new CacheReader(bytes);
            r.Byte();
            _codec.ReadReads(ref r);
            return r.Position;
        }

        /// <summary>Verify mode: an entry decodes to what encodes to the same bytes (the codec loses nothing it writes).</summary>
        void CheckRoundTrip(MethodDesc m, byte[] bytes, List<(string, int)> trace)
        {
            List<(char, object, int, string)> reads; ImportFacts? f; Il2Native.IL.Memory.MethodSummary s;
            try
            {
                var r = new CacheReader(bytes);
                r.Byte();
                reads = _codec.ReadReads(ref r);
                (f, s) = _codec.ReadResult(ref r);
                r.ExpectEnd();
            }
            catch (CacheFormatException e) { throw new InvalidOperationException($"import cache verify: the encoded import of {m} does not decode: {e.Message}"); }
            var again = Encode(m, reads, f, s, false).Bytes;
            if (ImportCodec.FirstDifference(again, bytes, trace) is { } diff)
                throw new InvalidOperationException($"import cache verify: the import of {m} does not survive encoding at {diff}");
        }

        public void Dispose()
        {
            List<(MethodDesc M, List<(char, object, int, string)> Reads, ImportFacts? Facts, Il2Native.IL.Memory.MethodSummary Summary, ImportCache Owner)> all;
            lock (_lock) { all = new(_deferred); _deferred.Clear(); }
            foreach (var d in all) PutNow(d.M, d.Reads, d.Facts, d.Summary, d.Owner, null);
            _store.Dispose();
        }
    }
}
