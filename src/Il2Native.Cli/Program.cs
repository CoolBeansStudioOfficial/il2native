// il2native <project | main assembly> -o <module.wasm> [options]
//
// Compiles a .NET project (SPEC 2): given a project file (or a directory holding one), it is built as `dotnet build`
// builds it, NuGet restore included, and the assembly the build writes is compiled; given an assembly, that `dotnet
// build` output is compiled as it is. The program is the main assembly, the assemblies next to it (project and
// package references) and the framework: the IL CoreLib and the stock libraries above it, with the runtime's binding
// table of native libraries (il2native.natives.txt). The framework directory is --framework, else $IL2NATIVE_FRAMEWORK,
// else artifacts/framework of the repository the command line is in (tools/build-corelib.mjs makes it).
//
// The roots (SPEC 11.1.1): Main when the program has one; otherwise its exports, the [UnmanagedCallersOnly(EntryPoint =
// ...)] methods of the main assembly and of every assembly next to it that is not the framework's (a package can
// carry exports: an engine package's callbacks). A library with neither is an error.
//
// options:
//   -o <file>              the module
//   --checked              the checked build (freed memory poisoned, never reused; counts verified)
//   --max-pages <n>        the module's largest memory in 64 KiB pages (default 16384, 1 GiB; at most 65536)
//   --gc-stress            GC.CollectionCount counts each allocation as a collection (a counter, no collector; NetWasm's stress cases)
//   --no-determinism       turn off the run-time rules that cost speed for bit-identical results across machines (SPEC 8: NaN
//                          canonicalization of float stores, fixed hash seeds); the output still behaves as .NET allows, and the
//                          module itself is still byte-identical from the same inputs (as IL2NATIVE_NO_DETERMINISM=1)
//   --no-threads           a module with one thread (as IL2NATIVE_NO_THREADS=1): timers and the pool's work run on it; on a host
//                          whose main thread must not block (a browser page) the host's event loop drives it
//   --framework <dir>      the framework directory
//   -c <configuration>     the configuration a project is built in (default Release)
//   -p:<name>=<value>      an MSBuild property for the project's build (repeatable)
//   -r <assembly>          one more assembly in the program (repeatable): its exports are roots too
//   --no-build             a project's output as the last build left it
//   --plugin <library.dll> a plugin (SPEC 12.1), a .NET library loaded in-process (repeatable)
//   --state-exports        export the program's state (SPEC 12.2)
//   --web-binding <name>   the Web API binding backend: js (the default)
//   --source-map-url <url> name the source map in the module's sourceMappingURL section (the map itself is always
//                          written beside the module as <module>.map)
//   --keep-metadata <name> an assembly (its simple name) or a type (its full name) whose metadata is kept whole: every member
//                          reflection can find, with its attributes (repeatable; the project's Il2NativeKeepMetadata property, a
//                          semicolon-separated list, says the same)
using System.Diagnostics;

// (ME-D.1: the start-up trace's first mark, under IL2NATIVE_IL_PHASES)
Il2Native.IL.Lower.PhaseLog.Startup("main");
// (a crash, a stack overflow included, ends the process without Windows' error dialogs on the desk)
if (OperatingSystem.IsWindows()) NoDialogs.SetErrorMode(0x8003);

// (the compile runs on a thread with a 256 MB stack, as the compile's own workers do (Core/Ir/Low/Work.cs): its recursion over a deep
// body or type graph does not depend on the process's main stack, 1 MB on Windows, nor on how the command line was built; the
// self-hosted build for WebAssembly, tools/selfhost-naot, has one thread and runs it there)
if (OperatingSystem.IsBrowser() || OperatingSystem.IsWasi()) return Run(args);
int status = 0;
var compile = new Thread(() =>
{
    // (IL2NATIVE_IL_PHASES: each mark's CPU by thread, as the tests' host gives it: this thread is "main", the others by Windows' name)
    if (OperatingSystem.IsWindows() && Il2Native.IL.Lower.PhaseLog.On) { Il2Native.IL.Lower.PhaseLog.ThreadName = NoDialogs.ThreadName; Il2Native.IL.Lower.PhaseLog.MainThread = (int)NoDialogs.GetCurrentThreadId(); }
    status = Run(args);
}, 256 << 20) { Name = "il2native main" };
compile.Start();
compile.Join();
return status;

static int Run(string[] args)
{
    string? input = null, output = null, framework = Environment.GetEnvironmentVariable("IL2NATIVE_FRAMEWORK"), configuration = "Release";
    bool isChecked = false, noBuild = false, stateExports = false;
    string? sourceMapUrl = null, webBinding = "js";
    int maxPages = 0;
    var properties = new List<string>();
    var extra = new List<string>();
    var plugins = new List<string>();
    var keepMetadata = new List<string>();
    for (int i = 0; i < args.Length; i++)
    {
        switch (args[i])
        {
            case "-o": output = args[++i]; break;
            case "--checked": isChecked = true; break;
            case "--max-pages": maxPages = int.Parse(args[++i]); break;
            // (collection stress: GC.CollectionCount counts each allocation as a collection, a counter and no collector: Rt.GcStress)
            case "--gc-stress": Environment.SetEnvironmentVariable("IL2NATIVE_GC_STRESS", "1"); break;
            // (SPEC 8: read where each rule is made, Constants.Switch("NoDeterminism"), and a key of the compiler's cache as every switch is)
            case "--no-determinism": Environment.SetEnvironmentVariable("IL2NATIVE_NO_DETERMINISM", "1"); break;
            case "--no-threads": Il2Native.IL.Lower.IlCompiler.NoThreads = true; break;
            case "--framework": framework = args[++i]; break;
            case "--plugin":   // (SPEC 12.1: a .NET library, loaded in-process; not by the command line compiled ahead of time, ME-D.1)
                if (!Il2Native.IL.Plugins.PluginLoader.IsSupported) { Console.Error.WriteLine($"il2native: error: --plugin {args[i + 1 < args.Length ? i + 1 : i]}: this il2native is compiled ahead of time and loads no .NET library at run time; a plugin needs the il2native that runs on .NET"); return 2; }
                plugins.Add(args[++i]); break;
            case "--state-exports": stateExports = true; break;   // (SPEC 12.2)
            case "-c": configuration = args[++i]; break;
            case "-r": extra.Add(Path.GetFullPath(args[++i])); break;
            case "--no-build": noBuild = true; break;
            case "--keep-metadata": keepMetadata.Add(args[++i]); break;
            case "--source-map-url": sourceMapUrl = args[++i]; break;
            case "--web-binding": webBinding = args[++i]; break;
            case "": break;   // (an empty word: the suite's {checked} in the shipped build)
            default:
                if (args[i].StartsWith("-p:") || args[i].StartsWith("/p:")) { properties.Add(args[i][3..]); break; }
                if (args[i].StartsWith('-')) { Console.Error.WriteLine($"il2native: unknown option {args[i]}"); return 2; }
                input = args[i];
                break;
        }
    }
    if (input == null || output == null)
    {
        Console.Error.WriteLine("usage: il2native <project | main assembly> -o <module.wasm> [--checked] [--no-determinism] [--max-pages N] [--framework <dir>] [-c <configuration>] [-p:<name>=<value>] [-r <assembly>] [--no-build] [--plugin <library.dll>]... [--state-exports] [--keep-metadata <name>] [--web-binding js] [--source-map-url <url>]");
        return 2;
    }
    framework ??= FindFramework();
    if (framework == null || !File.Exists(Path.Combine(framework, "System.Private.CoreLib.dll")))
    {
        Console.Error.WriteLine($"il2native: no framework directory with System.Private.CoreLib.dll ({framework ?? "none found"}); give --framework or IL2NATIVE_FRAMEWORK");
        return 2;
    }
    try
    {
        var assembly = ProjectBuild.MainAssembly(input, configuration!, properties, noBuild);
        if (assembly == null) return 1;
        // (the project's Il2NativeKeepMetadata, and --keep-metadata)
        keepMetadata.AddRange(ProjectBuild.KeepMetadata(input, configuration!, properties));
        Il2Native.IL.Lower.PhaseLog.Mark("cli: before compile");
        var result = Il2Native.IL.Il2NativeCompiler.Compile(new Il2Native.IL.CompileOptions
        {
            MainAssembly = assembly, Framework = framework, ExtraAssemblies = extra, Checked = isChecked, MaxPages = maxPages,
            StateExports = stateExports, KeepMetadata = keepMetadata, Plugins = plugins, SourceMapUrl = sourceMapUrl, WebBinding = webBinding!,
        });
        foreach (var d in result.Diagnostics) Console.Error.WriteLine(d);
        if (!result.Success) return 1;
        var outDir = Path.GetDirectoryName(Path.GetFullPath(output))!;
        Directory.CreateDirectory(outDir);
        File.WriteAllBytes(output, result.Module);
        if (result.SourceMap != null) File.WriteAllText(output + ".map", result.SourceMap, new System.Text.UTF8Encoding(false));
        foreach (var f in result.Files)
        {
            var to = Path.Combine(outDir, Path.GetFileName(f));
            if (!string.Equals(Path.GetFullPath(f), Path.GetFullPath(to), StringComparison.OrdinalIgnoreCase)) File.Copy(f, to, true);
        }
        foreach (var (name, content) in result.GeneratedFiles) File.WriteAllBytes(Path.Combine(outDir, name), content);
        Il2Native.IL.Lower.PhaseLog.Mark("cli: write"); Il2Native.IL.Lower.PhaseLog.Summary();
        return 0;
    }
    catch (Exception e)
    {
        Console.Error.WriteLine("il2native: error: " + e.Message);
        if (Environment.GetEnvironmentVariable("IL2NATIVE_IL_STACK") == "1") Console.Error.WriteLine(e);
        return 1;
    }
}

static string? FindFramework()
{
    foreach (var start in new[] { AppContext.BaseDirectory, Environment.CurrentDirectory })
        for (var d = new DirectoryInfo(start); d != null; d = d.Parent)
            if (File.Exists(Path.Combine(d.FullName, "artifacts", "framework", "System.Private.CoreLib.dll"))) return Path.Combine(d.FullName, "artifacts", "framework");
    return null;
}

/// <summary>A project's build (SPEC 2: restore is .NET's): `dotnet build`, then the assembly it wrote (TargetPath).</summary>
static class ProjectBuild
{
    /// <summary>The main assembly: the input itself when it is one, else the project's built output; null when the
    /// build failed (its output is on the console).</summary>
    public static string? MainAssembly(string input, string configuration, List<string> properties, bool noBuild)
    {
        var full = Path.GetFullPath(input);
        if (File.Exists(full) && (full.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) || full.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))) return full;
        string project = full;
        if (Directory.Exists(full))
        {
            var found = Directory.GetFiles(full, "*.*proj").Where(f => !f.EndsWith(".shproj")).ToArray();
            if (found.Length != 1) { Console.Error.WriteLine($"il2native: error: {full} holds {(found.Length == 0 ? "no project file" : "more than one project file")}; name one"); return null; }
            project = found[0];
        }
        if (!File.Exists(project)) { Console.Error.WriteLine($"il2native: error: no such project or assembly: {input}"); return null; }
        var props = new List<string> { "-p:Configuration=" + configuration };
        props.AddRange(properties.Select(p => "-p:" + p));
        if (!noBuild)
        {
            var sw = Stopwatch.StartNew();
            int status = Dotnet(["build", project, "-nologo", "-v", "q", .. props], echo: true, out _);
            if (status != 0) { Console.Error.WriteLine($"il2native: error: dotnet build {Path.GetFileName(project)} failed ({status})"); return null; }
            Console.Error.WriteLine($"il2native: built {Path.GetFileName(project)} in {sw.Elapsed.TotalSeconds:F1} s");
        }
        if (Dotnet(["msbuild", project, "-nologo", "-getProperty:TargetPath", .. props], echo: false, out var text) != 0 || text.Trim().Length == 0)
        { Console.Error.WriteLine($"il2native: error: no TargetPath from {Path.GetFileName(project)}: {text.Trim()}"); return null; }
        var target = text.Trim().Split('\n').Last().Trim();
        if (!File.Exists(target)) { Console.Error.WriteLine($"il2native: error: the build wrote no {target}"); return null; }
        return Path.GetFullPath(target);
    }

    /// <summary>The project's Il2NativeKeepMetadata property: a semicolon-separated list of assemblies and types whose
    /// metadata is kept whole (none for an assembly given as the input).</summary>
    public static IEnumerable<string> KeepMetadata(string input, string configuration, List<string> properties)
    {
        var full = Path.GetFullPath(input);
        string? project = null;
        if (File.Exists(full) && !full.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) && !full.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) project = full;
        else if (Directory.Exists(full) && Directory.GetFiles(full, "*.*proj").Where(f => !f.EndsWith(".shproj")).ToArray() is { Length: 1 } found) project = found[0];
        if (project == null) return [];
        var props = new List<string> { "-p:Configuration=" + configuration };
        props.AddRange(properties.Select(p => "-p:" + p));
        if (Dotnet(["msbuild", project, "-nologo", "-getProperty:Il2NativeKeepMetadata", .. props], echo: false, out var text) != 0) return [];
        return text.Trim().Split('\n').Last().Trim().Split([';', ','], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
    }

    static int Dotnet(string[] args, bool echo, out string stdout)
    {
        var psi = new ProcessStartInfo("dotnet") { RedirectStandardOutput = true, UseShellExecute = false };
        foreach (var a in args) psi.ArgumentList.Add(a);
        // (the build's own server processes would outlive the command line and hold its files)
        psi.Environment["MSBUILDDISABLENODEREUSE"] = "1";
        psi.Environment["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1";
        using var p = Process.Start(psi)!;
        var sb = new System.Text.StringBuilder();
        string? line;
        while ((line = p.StandardOutput.ReadLine()) != null) { sb.AppendLine(line); if (echo && line.Trim().Length > 0) Console.Error.WriteLine(line); }
        p.WaitForExit();
        stdout = sb.ToString();
        return p.ExitCode;
    }
}

static class NoDialogs
{
    [System.Runtime.InteropServices.DllImport("kernel32.dll")] internal static extern uint SetErrorMode(uint mode);
    [System.Runtime.InteropServices.DllImport("kernel32.dll")] static extern nint OpenThread(uint access, int inherit, uint id);
    [System.Runtime.InteropServices.DllImport("kernel32.dll")] static extern int CloseHandle(nint h);
    [System.Runtime.InteropServices.DllImport("kernel32.dll")] static extern int GetThreadDescription(nint thread, out nint text);
    [System.Runtime.InteropServices.DllImport("kernel32.dll")] static extern nint LocalFree(nint p);
    [System.Runtime.InteropServices.DllImport("kernel32.dll")] internal static extern uint GetCurrentThreadId();

    /// <summary>Windows' description of a thread of this process (the runtime's own: ".NET Server GC", ...; the compile's workers:
    /// "il2native work n"), or null.</summary>
    internal static string? ThreadName(int id)
    {
        nint h = OpenThread(0x0800, 0, (uint)id);   // (THREAD_QUERY_LIMITED_INFORMATION)
        if (h == 0) return null;
        try
        {
            if (GetThreadDescription(h, out nint text) < 0 || text == 0) return null;
            var s = System.Runtime.InteropServices.Marshal.PtrToStringUni(text);
            LocalFree(text);
            return s;
        }
        finally { CloseHandle(h); }
    }
}
