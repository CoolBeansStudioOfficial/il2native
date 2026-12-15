using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace Il2Native.IL.Tests;

/// <summary>Compiles C# to IL assemblies with Roslyn (as `dotnet build` would): the stub CoreLib, and test programs
/// against it or against the running .NET's assemblies (the oracle).</summary>
static class Build
{
    // (the process id and its start: a reused id (Windows reuses them soon) never meets a directory an earlier process left)
    public static readonly string Dir = Path.Combine(Path.GetTempPath(), "il2native-il-tests", Environment.ProcessId + "-" + DateTime.UtcNow.Ticks.ToString("x"));
    static string? s_coreLib;

    static readonly CSharpParseOptions s_parse = new(LanguageVersion.Preview);

    public static string Here(string rel) => Path.Combine(AppContext.BaseDirectory, rel);

    /// <summary>The stub System.Private.CoreLib.dll (built once per run).</summary>
    public static string CoreLib()
    {
        if (s_coreLib != null) return s_coreLib;
        var sources = Directory.GetFiles(Here("CoreLibStub"), "*.cs").OrderBy(f => f, StringComparer.Ordinal).ToArray();
        s_coreLib = Compile("System.Private.CoreLib", sources.Select(File.ReadAllText).ToArray(), [], library: true);
        return s_coreLib;
    }

    /// <summary>Compiles sources to Dir/name.dll (or another directory's, `dir`) with its portable PDB and returns the path.</summary>
    public static string Compile(string name, string[] sources, string[] references, bool library = false, bool debug = false, string? dir = null)
    {
        long t0 = System.Diagnostics.Stopwatch.GetTimestamp();
        try { return CompileCore(name, sources, references, library, debug, dir); }
        finally { JobStats.Add(ref JobStats.CSharpTicks, t0); System.Threading.Interlocked.Increment(ref JobStats.CSharpCount); }
    }

    static string CompileCore(string name, string[] sources, string[] references, bool library, bool debug, string? dir)
    {
        dir ??= Dir;
        Directory.CreateDirectory(dir);
        if (sources.Length == 1 && IsIl(sources[0])) return IlAsm(name, sources[0], library, dir);
        var dll = Path.Combine(dir, name + ".dll");
        var pdb = Path.Combine(dir, name + ".pdb");
        // (the compile kept by its inputs, IL2NATIVE_CSHARP_CACHE: the same dll and pdb, copied in)
        string? key = s_csharpCache != null ? CSharpKey(name, sources, references, library, debug) : null;
        if (key != null && File.Exists(Path.Combine(s_csharpCache!, key + ".dll")) && File.Exists(Path.Combine(s_csharpCache!, key + ".pdb")))
        {
            CopyIn(Path.Combine(s_csharpCache!, key + ".dll"), dll);
            CopyIn(Path.Combine(s_csharpCache!, key + ".pdb"), pdb);
            return dll;
        }
        var trees = sources.Select((s, i) => CSharpSyntaxTree.ParseText(Microsoft.CodeAnalysis.Text.SourceText.From(s, System.Text.Encoding.UTF8), s_parse, path: $"{name}{i}.cs")).ToArray();
        var refs = references.Select(r => (MetadataReference)MetadataReference.CreateFromFile(r)).ToList();
        var opts = new CSharpCompilationOptions(library ? OutputKind.DynamicallyLinkedLibrary : OutputKind.ConsoleApplication,
            allowUnsafe: true, optimizationLevel: debug ? OptimizationLevel.Debug : OptimizationLevel.Release, deterministic: true, nullableContextOptions: NullableContextOptions.Disable);
        var c = CSharpCompilation.Create(name, trees, refs, opts);
        using (var ds = CreateFile(dll))
        using (var ps = CreateFile(pdb))
        {
            var r = c.Emit(ds, ps, options: new Microsoft.CodeAnalysis.Emit.EmitOptions(debugInformationFormat: Microsoft.CodeAnalysis.Emit.DebugInformationFormat.PortablePdb));
            var errors = r.Diagnostics.Where(d => d.Severity == Microsoft.CodeAnalysis.DiagnosticSeverity.Error).ToList();
            if (errors.Count > 0) throw new Exception($"{name} does not compile:\n" + string.Join("\n", errors.Take(20)));
        }
        if (key != null) { StoreOut(dll, Path.Combine(s_csharpCache!, key + ".dll")); StoreOut(pdb, Path.Combine(s_csharpCache!, key + ".pdb")); }
        return dll;
    }

    /// <summary>IL2NATIVE_CSHARP_CACHE=dir (the parallel runner sets it, tools/il-tests.mjs): a C# compile's dll and pdb kept by a hash of
    /// everything the compile reads (the name, the sources, the options, Roslyn's version, and each reference's file name and contents), so
    /// that the shipped and the checked build (and the next run) compile a program once. The compile is deterministic: what is kept is
    /// byte for byte what the compile would write again.</summary>
    static readonly string? s_csharpCache = Environment.GetEnvironmentVariable("IL2NATIVE_CSHARP_CACHE") is { Length: > 0 } cc ? cc : null;
    // (a reference's contents by a hash, once per file, its size and write time: build-corelib writes the framework again between runs)
    static readonly System.Collections.Concurrent.ConcurrentDictionary<(string, long, DateTime), string> s_refHash = new();
    static string CSharpKey(string name, string[] sources, string[] references, bool library, bool debug)
    {
        var sb = new System.Text.StringBuilder();
        sb.Append("1\0").Append(typeof(CSharpCompilation).Assembly.GetName().Version).Append('\0').Append(typeof(CSharpCompilation).Assembly.ManifestModule.ModuleVersionId)
          .Append('\0').Append(name).Append('\0').Append(library).Append('\0').Append(debug).Append('\0').Append(sources.Length);
        foreach (var s in sources) sb.Append('\0').Append(s.Length).Append('\0').Append(s);
        foreach (var r in references)
        {
            var fi = new FileInfo(r);
            var h = s_refHash.GetOrAdd((fi.FullName, fi.Length, fi.LastWriteTimeUtc), _ => Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(r))));
            sb.Append('\0').Append(Path.GetFileName(r)).Append('\0').Append(h);
        }
        return Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(sb.ToString())))[..40];
    }
    static void CopyIn(string from, string to)
    {
        var bytes = File.ReadAllBytes(from);
        using var f = CreateFile(to);
        f.Write(bytes);
    }
    static void StoreOut(string from, string to)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(to)!);
        var tmp = to + "." + Environment.ProcessId + ".tmp";
        File.Copy(from, tmp, overwrite: true);
        File.Move(tmp, to, overwrite: true);
    }

    /// <summary>An IL program (FrameworkPrograms/*.il: what C# cannot write, as jmp, ckfinite or a vararg call): a line that
    /// starts with .assembly, which C# never has.</summary>
    public static bool IsIl(string source) => System.Text.RegularExpressions.Regex.IsMatch(source, @"^\s*\.assembly\s", System.Text.RegularExpressions.RegexOptions.Multiline);

    /// <summary>The IL program assembled by ilasm (the runtime.&lt;rid&gt;.Microsoft.NETCore.ILAsm package the test project
    /// downloads, IlAsmPath): to dir/name.dll. Its references are by name (.assembly extern), as ilasm takes them.</summary>
    static string IlAsm(string name, string source, bool library, string dir)
    {
        var il = Path.Combine(dir, name + ".il");
        var dll = Path.Combine(dir, name + ".dll");
        File.WriteAllText(il, source);
        var psi = new System.Diagnostics.ProcessStartInfo(IlAsmPath()) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        foreach (var a in new[] { library ? "-dll" : "-exe", "-quiet", "-nologo", "-output=" + dll, il }) psi.ArgumentList.Add(a);
        using var p = System.Diagnostics.Process.Start(psi)!;
        var so = p.StandardOutput.ReadToEndAsync(); var se = p.StandardError.ReadToEndAsync();
        p.WaitForExit();
        if (p.ExitCode != 0 || !File.Exists(dll)) throw new Exception($"{name} does not assemble (ilasm exit {p.ExitCode}):\n{so.Result}{se.Result}");
        return dll;
    }

    /// <summary>ilasm: IL2NATIVE_ILASM, else the package's in the NuGet cache (written by the build to ilasm.path.txt).</summary>
    static string IlAsmPath()
    {
        if (Environment.GetEnvironmentVariable("IL2NATIVE_ILASM") is { Length: > 0 } e) return e;
        var txt = Here("ilasm.path.txt");
        if (File.Exists(txt) && File.ReadAllText(txt).Trim() is { Length: > 0 } p && File.Exists(p)) return p;
        throw new Exception("no ilasm: the test project downloads it at restore (ilasm.path.txt), or set IL2NATIVE_ILASM");
    }

    /// <summary>File.Create, tried again for a while when another process holds the file (on Windows a virus scanner opens each
    /// assembly just written, and a test that writes one again soon after meets it).</summary>
    static FileStream CreateFile(string path)
    {
        for (int i = 0; ; i++)
        {
            try { return File.Create(path); }
            catch (IOException) when (i < 20 && File.Exists(path)) { Thread.Sleep(250); }
        }
    }

    /// <summary>A program against the stub CoreLib.</summary>
    public static string Program(string name, params string[] sources) => Compile(name, sources, [CoreLib()]);

    /// <summary>The same program under .NET (the oracle): compiled against the running runtime's assemblies, run in this
    /// process with Console redirected; its output.</summary>
    public static string Oracle(string name, params string[] sources)
    {
        if (OracleCached("in", name, sources) is { } hit) return hit;
        var output = OracleCore(name, sources);
        OracleStore("in", name, sources, output);
        return output;
    }

    /// <summary>IL2NATIVE_ORACLE_CACHE=dir (the parallel runner sets it, tools/il-tests.mjs): .NET's output for a program, kept
    /// by a hash of its name, its sources and the running .NET's version, so that the shipped and the checked build (and the next
    /// run) ask .NET once. A program whose .NET output changed from run to run would be a broken test either way.</summary>
    static readonly string? s_oracleCache = Environment.GetEnvironmentVariable("IL2NATIVE_ORACLE_CACHE") is { Length: > 0 } oc ? oc : null;
    // ("2": the keys of the first version are dropped: some of its entries took the worker's memory lines in)
    static string OracleKey(string kind, string name, string[] sources)
    {
        var text = "2\0" + kind + "\0" + name + "\0" + Environment.Version + "\0" + string.Join("\0", sources);
        return Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(text)))[..32];
    }
    static string? OracleCached(string kind, string name, string[] sources)
    {
        if (s_oracleCache == null) return null;
        var f = Path.Combine(s_oracleCache, OracleKey(kind, name, sources) + ".txt");
        return File.Exists(f) ? File.ReadAllText(f, System.Text.Encoding.UTF8) : null;
    }
    static void OracleStore(string kind, string name, string[] sources, string output)
    {
        if (s_oracleCache == null) return;
        Directory.CreateDirectory(s_oracleCache);
        var f = Path.Combine(s_oracleCache, OracleKey(kind, name, sources) + ".txt");
        var tmp = f + "." + Environment.ProcessId + ".tmp";
        File.WriteAllText(tmp, output, new System.Text.UTF8Encoding(false));
        File.Move(tmp, f, overwrite: true);
    }

    static string OracleCore(string name, string[] sources)
    {
        var tpa = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator);
        // (the program's own name, as il2native's build of it has: what it prints of its assembly (Exception.Source, Assembly.GetName) and
        // its source files' names are the same; in a directory of its own, beside il2native's build)
        var dll = Compile(name, sources, tpa.Where(p => Path.GetFileName(p).StartsWith("System.") || Path.GetFileName(p) == "Microsoft.CSharp.dll" || Path.GetFileName(p) == "netstandard.dll" || Path.GetFileName(p) == "mscorlib.dll").ToArray(), dir: Path.Combine(Dir, "oracle"));
        var alc = new System.Runtime.Loader.AssemblyLoadContext(name, isCollectible: true);
        var asm = alc.LoadFromAssemblyPath(dll);
        var old = Console.Out;
        var oldErr = Console.Error;
        // ("// oracle: utf8-stream": Console.Out and Console.Error as .NET makes them over a byte stream, a StreamWriter that
        // flushes after each write, so a lone surrogate, or one held across writes, is encoded as the console's stream
        // gets it; the text is the bytes decoded. Otherwise a StringWriter, where chars stay as they were written)
        bool bytes = sources.Any(x => x.Contains("// oracle: utf8-stream"));
        var ms = new MemoryStream();
        TextWriter sw = bytes ? TextWriter.Synchronized(new StreamWriter(ms, new System.Text.UTF8Encoding(false), 256, leaveOpen: true) { AutoFlush = true }) : new StringWriter();
        Console.SetOut(sw);
        if (bytes) Console.SetError(sw);
        try
        {
            var main = asm.EntryPoint!;
            try { main.Invoke(null, main.GetParameters().Length == 0 ? null : [Array.Empty<string>()]); }
            catch (System.Reflection.TargetInvocationException e) when (e.InnerException != null)
            {
                Console.Out.Flush();
                sw.Write($"Unhandled exception. {e.InnerException.GetType().FullName}: {e.InnerException.Message}\n");
            }
        }
        finally { Console.SetOut(old); if (bytes) Console.SetError(oldErr); alc.Unload(); }
        return (bytes ? System.Text.Encoding.UTF8.GetString(ms.ToArray()) : sw.ToString()).Replace("\r\n", "\n");
    }

    /// <summary>The oracle as a process of its own ("// oracle: process"): the program run by the running .NET as `dotnet` runs it,
    /// for what only a process shows: how it ends (an unhandled exception's report on stderr, then the process aborts) and its
    /// exit code. Its output: stdout, then stderr without the report's stack (whose frames are no part of what is compared).</summary>
    public static (string Output, int ExitCode) OracleProcess(string name, params string[] sources)
    {
        if (OracleCached("process", name, sources) is { } hit && hit.IndexOf('\n') is var nl and > 0) return (hit[(nl + 1)..], int.Parse(hit[..nl]));
        var r = OracleProcessCore(name, sources);
        OracleStore("process", name, sources, r.ExitCode + "\n" + r.Output);
        return r;
    }

    static (string Output, int ExitCode) OracleProcessCore(string name, string[] sources)
    {
        var tpa = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator);
        var dll = Compile(name + ".proc", sources, tpa.Where(p => Path.GetFileName(p).StartsWith("System.") || Path.GetFileName(p) == "Microsoft.CSharp.dll" || Path.GetFileName(p) == "netstandard.dll" || Path.GetFileName(p) == "mscorlib.dll").ToArray());
        // (the runtime this process runs on, by its exact version)
        var v = Environment.Version;
        File.WriteAllText(Path.ChangeExtension(dll, ".runtimeconfig.json"),
            "{ \"runtimeOptions\": { \"tfm\": \"net" + v.Major + "." + v.Minor + "\", \"framework\": { \"name\": \"Microsoft.NETCore.App\", \"version\": \"" + v + "\" } } }");
        // (the dotnet host of that runtime: the runtime's directory is <root>/shared/Microsoft.NETCore.App/<version>/)
        var root = Path.GetFullPath(Path.Combine(System.Runtime.InteropServices.RuntimeEnvironment.GetRuntimeDirectory(), "..", "..", ".."));
        var host = Path.Combine(root, OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet");
        var psi = new System.Diagnostics.ProcessStartInfo(host, [dll]) { RedirectStandardOutput = true, RedirectStandardError = true, StandardOutputEncoding = System.Text.Encoding.UTF8, StandardErrorEncoding = System.Text.Encoding.UTF8 };
        using var p = System.Diagnostics.Process.Start(psi)!;
        var stdout = p.StandardOutput.ReadToEndAsync();
        var stderr = p.StandardError.ReadToEndAsync();
        if (!p.WaitForExit(60_000)) { p.Kill(); throw new Exception("the .NET process did not end"); }
        return (stdout.Result.Replace("\r\n", "\n") + EndToEnd.WithoutStack(stderr.Result.Replace("\r\n", "\n")), p.ExitCode);
    }
}

/// <summary>What a worker's job spent its time on (Program.cs Worker reports it to tools/il-tests.mjs, which sums it over the run):
/// the C# compiles (Roslyn, or ilasm for an IL program), the module runs under node, the compiles by the compiler compiled ahead of time
/// (AotCompiler: their wall and their processes' CPU) and the in-process compiles of the programs whose checks read the compiler's state
/// (EndToEnd.RunProgram), with their counts.</summary>
static class JobStats
{
    public static long CSharpTicks, CSharpCount, NodeTicks, NodeCount, CompilerTicks, CompilerCount, CompilerCpuMs, StateTicks, StateCount;
    public static void Add(ref long field, long t0) => System.Threading.Interlocked.Add(ref field, System.Diagnostics.Stopwatch.GetTimestamp() - t0);
    public static long Ms(long ticks) => ticks * 1000 / System.Diagnostics.Stopwatch.Frequency;
    public static void Reset() { CSharpTicks = CSharpCount = NodeTicks = NodeCount = CompilerTicks = CompilerCount = CompilerCpuMs = StateTicks = StateCount = 0; }
}
