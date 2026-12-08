#nullable enable
using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;

namespace Il2Native.IL.Cache;

/// <summary>What every cached computation of one compile is a function of besides its own key and its recorded reads
/// (docs/design/SHIFT-1.md 3.1, 4.5): the compiler build, the two tiers' content hashes, and the switches.</summary>
/// <param name="CompilerMvid">The compiler's build (<see cref="CompilerBuild"/>): a rebuilt compiler starts cold.</param>
/// <param name="FrameworkHash">The framework tier's content hash (<see cref="HashFiles"/> of framework.txt's assemblies).</param>
/// <param name="ProgramHash">The program tier's content hash (its assemblies' hashes, in order).</param>
/// <param name="Switches">Every input that is no fact and no assembly (<see cref="SwitchesFromEnvironment"/> plus the
/// compile's own options: shift 6's ImportConfig, CountObjects, MaxPages).</param>
public sealed record ConfigKey(Guid CompilerMvid, string FrameworkHash, string ProgramHash, string Switches)
{
    /// <summary>The store's directory for this configuration: the compiler and the switches (the tiers' hashes name the
    /// directories inside it, so a program's compile shares the framework's entries with every other program's).</summary>
    public string ConfigDirName => Hex(SHA256.HashData(Encoding.UTF8.GetBytes(CompilerMvid.ToString("N") + "\n" + Switches)), 16);

    /// <summary>The content hash of a tier, the name of its directory.</summary>
    public string TierHash(Tier t) => t == Tier.Framework ? FrameworkHash : ProgramHash;

    /// <summary>The compiler's build: the MVIDs of the front end and the back end assemblies, hashed together.</summary>
    public static Guid CompilerBuild()
    {
        var ids = typeof(ConfigKey).Assembly.ManifestModule.ModuleVersionId.ToString("N") + typeof(Il2Native.Wasm.WasmModule).Assembly.ManifestModule.ModuleVersionId.ToString("N");
        return new Guid(SHA256.HashData(Encoding.ASCII.GetBytes(ids)).AsSpan(0, 16));
    }

    /// <summary>The content hash of files, in the order given (each file's SHA-256, then the hash of the list).</summary>
    public static string HashFiles(IEnumerable<string> paths)
    {
        var all = new StringBuilder();
        foreach (var p in paths)
        {
            using var s = File.OpenRead(p);
            all.Append(Path.GetFileName(p)).Append(' ').Append(Hex(SHA256.HashData(s), 32)).Append('\n');
        }
        return Hex(SHA256.HashData(Encoding.UTF8.GetBytes(all.ToString())), 32);
    }

    /// <summary>The framework tier's hash: the assemblies a framework directory's framework.txt lists, in its order; all
    /// its .dll files, ordinally sorted, when it has none.</summary>
    public static string FrameworkHashOf(string frameworkDir)
    {
        var list = Path.Combine(frameworkDir, "framework.txt");
        // (loops, not LINQ: LinqChecks)
        var files = new List<string>();
        if (File.Exists(list))
            foreach (var line in File.ReadAllLines(list))
            {
                var l = line.Trim();
                if (l.Length > 0 && !l.StartsWith('#') && Path.Combine(frameworkDir, l) is var f && File.Exists(f)) files.Add(f);
            }
        else
        {
            var dlls = Directory.GetFiles(frameworkDir, "*.dll");
            Array.Sort(dlls, StringComparer.Ordinal);
            files.AddRange(dlls);
        }
        var natives = Path.Combine(frameworkDir, "il2native.natives.txt");
        if (File.Exists(natives)) files.Add(natives);
        return HashFiles(files);
    }

    /// <summary>Switches that do not change what a compile makes: the cache's own, the ones that only time or shard,
    /// and the ones that only name a location (a path in the key would split it per machine, and the framework's
    /// content is hashed already), or that only the host or the tests read. The compiler's diagnostic dumps stay in.</summary>
    static readonly HashSet<string> s_notInputs = new(StringComparer.Ordinal)
    {
        "IL2NATIVE_CACHE", "IL2NATIVE_CACHE_DIR", "IL2NATIVE_CACHE_STATS", "IL2NATIVE_CACHE_CAP_MB",
        "IL2NATIVE_SHARD", "IL2NATIVE_PARALLEL", "IL2NATIVE_IL_PHASES", "IL2NATIVE_IL_ROUNDS_TRACE", "IL2NATIVE_TIMES",
        // (locations; host and test variables the compiler never reads)
        "IL2NATIVE_FRAMEWORK", "IL2NATIVE_REPO", "IL2NATIVE_REFERENCE_DIR", "IL2NATIVE_NETWASM_CACHE", "IL2NATIVE_FS_ROOT", "IL2NATIVE_FS_NO_TMP",
        "IL2NATIVE_PROCESSORS", "IL2NATIVE_LIVE_OUT", "IL2NATIVE_RCSTATS_OUT", "IL2NATIVE_IL_TESTS_DUMP", "IL2NATIVE_CACHECHECKS_CHILD",
    };

    /// <summary>Every IL2NATIVE_* environment variable that can change the output, as sorted "name=value" lines, followed
    /// by the compile's own options (one "key=value" each, in the order given).</summary>
    public static string SwitchesFromEnvironment(params (string Key, string Value)[] options)
    {
        var env = new List<string>();
        foreach (DictionaryEntry e in Environment.GetEnvironmentVariables())
        {
            var k = (string)e.Key;
            if (k.StartsWith("IL2NATIVE_", StringComparison.Ordinal) && !s_notInputs.Contains(k)) env.Add(k + "=" + e.Value);
        }
        env.Sort(StringComparer.Ordinal);
        var sb = new StringBuilder();
        foreach (var l in env) sb.Append(l).Append('\n');
        foreach (var (k, v) in options) sb.Append('+').Append(k).Append('=').Append(v).Append('\n');
        return sb.ToString();
    }

    static string Hex(byte[] h, int chars) => Convert.ToHexString(h).ToLowerInvariant()[..chars];
}

/// <summary>IL2NATIVE_CACHE: off (no store), on, or verify (every hit is recomputed and compared).</summary>
public enum CacheMode : byte { Off, On, Verify }

/// <summary>Shift 1's per-compile switches (docs/design/SHIFT-1.md 4.5): IL2NATIVE_CACHE=off|on|verify, IL2NATIVE_CACHE_DIR,
/// IL2NATIVE_CACHE_STATS=1, IL2NATIVE_CACHE_CAP_MB (default 2048), and IL2NATIVE_PARALLEL.</summary>
public sealed record CacheSettings(CacheMode Mode, string? Dir, bool Stats, long CapBytes)
{
    public const long DefaultCap = 2048L << 20;

    /// <summary>IL2NATIVE_PARALLEL, as the import executor's worker count (piece 5, Cache/ImportExecutor.cs): 0 serial
    /// (also unset, until piece 4's runs), 1 one worker per core up to 16, n n workers. The executor for a compile is
    /// ParallelImportExecutor.For(settings.Parallel).</summary>
    public int Parallel { get; init; }

    /// <summary>IL2NATIVE_PARALLEL's value as a worker count (the same rule as ParallelImportExecutor.Workers).</summary>
    public static int ParallelWorkers(string? v) => v switch
    {
        null or "" or "0" => 0,
        "1" => Math.Min(Environment.ProcessorCount, 16),
        _ => int.TryParse(v, out int n) && n > 1 ? n : 0,
    };

    /// <summary>The switches as they are now. Call once at the start of a compile and pass the value down (shift 1's
    /// RULE: never kept in a static, since piece 4's runner changes them between compiles in one process). Off until
    /// piece 4 shows every suite byte-identical (then the default becomes on).</summary>
    public static CacheSettings FromEnvironment()
    {
        var mode = Environment.GetEnvironmentVariable("IL2NATIVE_CACHE") switch
        {
            "on" or "1" => CacheMode.On,
            "verify" => CacheMode.Verify,
            _ => CacheMode.Off,
        };
        long cap = long.TryParse(Environment.GetEnvironmentVariable("IL2NATIVE_CACHE_CAP_MB"), out var mb) && mb > 0 ? mb << 20 : DefaultCap;
        return new CacheSettings(mode, NullIfEmpty(Environment.GetEnvironmentVariable("IL2NATIVE_CACHE_DIR")),
            Environment.GetEnvironmentVariable("IL2NATIVE_CACHE_STATS") == "1", cap)
        { Parallel = ParallelWorkers(Environment.GetEnvironmentVariable("IL2NATIVE_PARALLEL")) };
    }

    /// <summary>The user's writable store (the overlay) when IL2NATIVE_CACHE_DIR is not set: %LOCALAPPDATA%\il2native\cache
    /// on Windows, else $XDG_CACHE_HOME/il2native (~/.cache/il2native). Never beside the framework.</summary>
    public static string DefaultOverlay()
    {
        if (OperatingSystem.IsWindows())
            return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "il2native", "cache");
        var xdg = NullIfEmpty(Environment.GetEnvironmentVariable("XDG_CACHE_HOME"))
            ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".cache");
        return Path.Combine(xdg, "il2native");
    }

    /// <summary>The read-only bases for a framework: the cache shipped inside it (<c>&lt;framework&gt;/il2native-cache</c>),
    /// when there is one (shift 7's package).</summary>
    public static IReadOnlyList<string> DefaultBases(string? frameworkDir) =>
        frameworkDir != null && Directory.Exists(Path.Combine(frameworkDir, "il2native-cache")) ? [Path.Combine(frameworkDir, "il2native-cache")] : [];

    /// <summary>The writable store: IL2NATIVE_CACHE_DIR's value is the caller's (settings.Dir); this is
    /// <see cref="DefaultOverlay"/>. The framework directory is no longer used: nothing is written beside it. Prefer
    /// CacheStore.OpenDefault, which also reads the shipped base.</summary>
    public static string DefaultDir(string? frameworkDir) => DefaultOverlay();

    static string? NullIfEmpty(string? s) => string.IsNullOrEmpty(s) ? null : s;
}
