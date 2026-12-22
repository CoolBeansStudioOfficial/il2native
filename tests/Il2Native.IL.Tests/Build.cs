using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace Il2Native.IL.Tests;

/// <summary>Compiles C# to IL assemblies with Roslyn (as `dotnet build` would): the stub CoreLib, and test programs
/// against it or against the running .NET's assemblies (the oracle).</summary>
static class Build
{
    public static readonly string Dir = Path.Combine(Path.GetTempPath(), "il2native-il-tests", Environment.ProcessId.ToString());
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
    public static string Compile(string name, string[] sources, string[] references, bool library = false, bool debug = false, string? dir = null, string phase = "roslyn")
    {
        dir ??= Dir;
        Directory.CreateDirectory(dir);
        // (IL2NATIVE_TEST_CACHE: Roslyn's assembly for the same inputs, from an earlier run, Serve.cs TestCache)
        var key = TestCache.AssemblyKey(name, sources, references, $"lib={library};debug={debug};lang={s_parse.LanguageVersion}");
        var dllOut = Path.Combine(dir, name + ".dll");
        if (TestCache.Dir != null && Phases.Time(phase, () => TestCache.TryAssembly(key, dllOut, Path.Combine(dir, name + ".pdb")))) return dllOut;
        Phases.Time(phase, () => CompileCore(name, sources, references, library, debug, dir));
        TestCache.StoreAssembly(key, dllOut, Path.Combine(dir, name + ".pdb"));
        return dllOut;
    }

    static string CompileCore(string name, string[] sources, string[] references, bool library, bool debug, string dir)
    {
        var trees = sources.Select((s, i) => CSharpSyntaxTree.ParseText(Microsoft.CodeAnalysis.Text.SourceText.From(s, System.Text.Encoding.UTF8), s_parse, path: $"{name}{i}.cs")).ToArray();
        var refs = references.Select(r => (MetadataReference)MetadataReference.CreateFromFile(r)).ToList();
        var opts = new CSharpCompilationOptions(library ? OutputKind.DynamicallyLinkedLibrary : OutputKind.ConsoleApplication,
            allowUnsafe: true, optimizationLevel: debug ? OptimizationLevel.Debug : OptimizationLevel.Release, deterministic: true, nullableContextOptions: NullableContextOptions.Disable);
        var c = CSharpCompilation.Create(name, trees, refs, opts);
        var dll = Path.Combine(dir, name + ".dll");
        var pdb = Path.Combine(dir, name + ".pdb");
        using (var ds = File.Create(dll))
        using (var ps = File.Create(pdb))
        {
            var r = c.Emit(ds, ps, options: new Microsoft.CodeAnalysis.Emit.EmitOptions(debugInformationFormat: Microsoft.CodeAnalysis.Emit.DebugInformationFormat.PortablePdb));
            var errors = r.Diagnostics.Where(d => d.Severity == Microsoft.CodeAnalysis.DiagnosticSeverity.Error).ToList();
            if (errors.Count > 0) throw new Exception($"{name} does not compile:\n" + string.Join("\n", errors.Take(20)));
        }
        return dll;
    }

    sealed class PhaseScope(string phase) : IDisposable
    {
        readonly System.Diagnostics.Stopwatch _sw = System.Diagnostics.Stopwatch.StartNew();
        public void Dispose() => Phases.Ms[phase] = Phases.Ms.GetValueOrDefault(phase) + _sw.ElapsedMilliseconds;
    }

    /// <summary>A program against the stub CoreLib.</summary>
    public static string Program(string name, params string[] sources) => Compile(name, sources, [CoreLib()]);

    /// <summary>The same program under .NET (the oracle): compiled against the running runtime's assemblies, run in this
    /// process with Console redirected; its output.</summary>
    public static string Oracle(string name, params string[] sources)
    {
        var tpa = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator);
        // (the program's own name, as il2native's build of it has: what it prints of its assembly (Exception.Source, Assembly.GetName) and
        // its source files' names are the same; in a directory of its own, beside il2native's build)
        return TestCache.Oracle("in-process", name, sources, () => OracleCore(name, sources, tpa));
    }

    static string OracleCore(string name, string[] sources, string[] tpa)
    {
        var dll = Compile(name, sources, tpa.Where(p => Path.GetFileName(p).StartsWith("System.") || Path.GetFileName(p) == "Microsoft.CSharp.dll" || Path.GetFileName(p) == "netstandard.dll" || Path.GetFileName(p) == "mscorlib.dll").ToArray(), dir: Path.Combine(Dir, "oracle"), phase: "oracle-roslyn");
        return Phases.Time("oracle-run", () => OracleRun(name, sources, dll));
    }

    static string OracleRun(string name, string[] sources, string dll)
    {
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
        var r = TestCache.Oracle("process", name, sources, () => { var (o, x) = OracleProcessCore(name, sources); return x + "\n" + o; });
        int nl = r.IndexOf('\n');
        return (r[(nl + 1)..], int.Parse(r[..nl]));
    }

    static (string Output, int ExitCode) OracleProcessCore(string name, string[] sources)
    {
        var tpa = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator);
        var dll = Compile(name + ".proc", sources, tpa.Where(p => Path.GetFileName(p).StartsWith("System.") || Path.GetFileName(p) == "Microsoft.CSharp.dll" || Path.GetFileName(p) == "netstandard.dll" || Path.GetFileName(p) == "mscorlib.dll").ToArray(), phase: "oracle-roslyn");
        using var _ = new PhaseScope("oracle-run");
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
