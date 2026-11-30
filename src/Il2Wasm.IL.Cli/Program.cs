// il2wasm-il <project | main assembly> -o <module.wasm> [options]
//
// Compiles a .NET project (SPEC 1, 8): given a project file (or a directory holding one), it is built as `dotnet build`
// builds it, NuGet restore included, and the assembly the build writes is compiled; given an assembly, that `dotnet
// build` output is compiled as it is. The program is the main assembly, the assemblies next to it (project and
// package references) and the framework: the IL CoreLib and the stock libraries above it, with the runtime's binding
// table of native libraries (il2wasm.natives.txt). The framework directory is --framework, else $IL2WASM_FRAMEWORK,
// else artifacts/framework of the repository the command line is in (tools/build-corelib.mjs makes it).
//
// The roots (SPEC 6.1): Main when the program has one; otherwise its exports, the [UnmanagedCallersOnly(EntryPoint =
// ...)] methods of the main assembly and of every assembly next to it that is not the framework's (a package can
// carry exports: an engine package's callbacks). A library with neither is an error.
//
// options:
//   -o <file>              the module
//   --checked              the checked build (freed memory poisoned, never reused; counts verified)
//   --max-pages <n>        the module's largest memory in 64 KiB pages (default 16384, 1 GiB; at most 65536)
//   --gc-stress            GC.CollectionCount counts each allocation as a collection (a counter, no collector; NetWasm's stress cases)
//   --framework <dir>      the framework directory
//   -c <configuration>     the configuration a project is built in (default Release)
//   -p:<name>=<value>      an MSBuild property for the project's build (repeatable)
//   -r <assembly>          one more assembly in the program (repeatable): its exports are roots too
//   --no-build             a project's output as the last build left it
//   --plugin <library.dll> a plugin (docs/PLUGINS.md), a .NET library loaded in-process (repeatable)
//   --state-exports        export the program's state (docs/SNAPSHOT.md)
//   --keep-metadata <name> an assembly (its simple name) or a type (its full name) whose metadata is kept whole: every member
//                          reflection can find, with its attributes (repeatable; the project's Il2WasmKeepMetadata property, a
//                          semicolon-separated list, says the same)
using System.Diagnostics;
using System.Reflection.Metadata;
using Il2Wasm.IL.Lower;
using Il2Wasm.IL.Types;
using Internal.TypeSystem.Ecma;

// (a crash, a stack overflow included, ends the process without Windows' error dialogs on the desk)
if (OperatingSystem.IsWindows()) NoDialogs.SetErrorMode(0x8003);

string? input = null, output = null, framework = Environment.GetEnvironmentVariable("IL2WASM_FRAMEWORK"), configuration = "Release";
bool isChecked = false, noBuild = false, stateExports = false;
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
        case "--gc-stress": Environment.SetEnvironmentVariable("IL2WASM_GC_STRESS", "1"); break;
        case "--framework": framework = args[++i]; break;
        case "--plugin": plugins.Add(args[++i]); break;   // (docs/PLUGINS.md: a .NET library, loaded in-process)
        case "--state-exports": stateExports = true; break;   // (docs/SNAPSHOT.md)
        case "-c": configuration = args[++i]; break;
        case "-r": extra.Add(Path.GetFullPath(args[++i])); break;
        case "--no-build": noBuild = true; break;
        case "--keep-metadata": keepMetadata.Add(args[++i]); break;
        case "": break;   // (an empty word: the suite's {checked} in the shipped build)
        default:
            if (args[i].StartsWith("-p:") || args[i].StartsWith("/p:")) { properties.Add(args[i][3..]); break; }
            if (args[i].StartsWith('-')) { Console.Error.WriteLine($"il2wasm-il: unknown option {args[i]}"); return 2; }
            input = args[i];
            break;
    }
}
if (input == null || output == null)
{
    Console.Error.WriteLine("usage: il2wasm-il <project | main assembly> -o <module.wasm> [--checked] [--max-pages N] [--framework <dir>] [-c <configuration>] [-p:<name>=<value>] [-r <assembly>] [--no-build] [--plugin <library.dll>]... [--state-exports]");
    return 2;
}
framework ??= FindFramework();
if (framework == null || !File.Exists(Path.Combine(framework, "System.Private.CoreLib.dll")))
{
    Console.Error.WriteLine($"il2wasm-il: no framework directory with System.Private.CoreLib.dll ({framework ?? "none found"}); give --framework or IL2WASM_FRAMEWORK");
    return 2;
}
try
{
    var assembly = ProjectBuild.MainAssembly(input, configuration!, properties, noBuild);
    if (assembly == null) return 1;
    var ctx = new IlContext();
    var appDir = Path.GetDirectoryName(assembly)!;
    var frameworkFiles = Directory.GetFiles(framework, "*.dll");
    var names = frameworkFiles.Select(f => Path.GetFileNameWithoutExtension(f)).ToHashSet(StringComparer.OrdinalIgnoreCase);
    // (the framework's assemblies win over a copy next to the program; an assembly given by -r wins over one next to it)
    var extraNames = extra.Select(f => Path.GetFileNameWithoutExtension(f)).ToHashSet(StringComparer.OrdinalIgnoreCase);
    var appFiles = Directory.GetFiles(appDir, "*.dll").Where(f => !names.Contains(Path.GetFileNameWithoutExtension(f)) && !extraNames.Contains(Path.GetFileNameWithoutExtension(f))
        && !string.Equals(Path.GetFullPath(f), assembly, StringComparison.OrdinalIgnoreCase) && IsManaged(f)).Concat(extra).ToList();
    ctx.AddAssemblies(appFiles.Concat(frameworkFiles).Append(assembly));
    ctx.SetCoreLib();
    var main = ctx.Load(Path.GetFileNameWithoutExtension(assembly));
    var entry = main.EntryPoint;
    // (the project's feature switches: its runtimeconfig.json's configProperties)
    Il2Wasm.IL.Reach.Features.LoadRuntimeConfig(Path.ChangeExtension(assembly, ".runtimeconfig.json"));
    var c = new IlCompiler(ctx) { Checked = isChecked, MaxPages = maxPages };
    // (the project's Il2WasmKeepMetadata, and --keep-metadata)
    keepMetadata.AddRange(ProjectBuild.KeepMetadata(input, configuration!, properties));
    c.KeepMetadata.AddRange(keepMetadata.Distinct());
    c.ProgramModule = main;
    foreach (var f in appFiles) c.ExportModules.Add(ctx.Load(Path.GetFileNameWithoutExtension(f)));
    if (stateExports) c.StateExports = true;
    foreach (var p in plugins) c.Plugins.AddRange(Il2Wasm.IL.Plugins.PluginLoader.Load(p));
    var natives = Path.Combine(framework, "il2wasm.natives.txt");
    if (File.Exists(natives)) c.LoadNatives(natives);
    c.FindNativeLibraries(appFiles.Append(assembly).Select(Path.GetDirectoryName).Distinct()!);
    if (entry == null && !c.HasExports(null))
    {
        Console.Error.WriteLine($"il2wasm-il: error: {assembly} has no Main and no assembly of the program has an export ([UnmanagedCallersOnly(EntryPoint = ...)])");
        GC.KeepAlive(ctx);
        return 1;
    }
    var bytes = c.Compile(entry);
    foreach (var w in c.Warnings.Distinct()) Console.Error.WriteLine("warning: " + w);
    Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(output))!);
    File.WriteAllBytes(output, bytes);
    c.CopyNativeLibraries(Path.GetDirectoryName(Path.GetFullPath(output))!);
    // (the context holds every type the compilation made: it is held to the end, an immortal root, Memory/Immortals.cs)
    GC.KeepAlive(ctx);
    return 0;
}
catch (Exception e)
{
    Console.Error.WriteLine("il2wasm-il: error: " + e.Message);
    if (Environment.GetEnvironmentVariable("IL2WASM_IL_STACK") == "1") Console.Error.WriteLine(e);
    return 1;
}

static bool IsManaged(string file)
{
    try
    {
        using var pe = new System.Reflection.PortableExecutable.PEReader(File.OpenRead(file));
        return pe.HasMetadata && pe.GetMetadataReader().IsAssembly;
    }
    catch (BadImageFormatException) { return false; }
}

static string? FindFramework()
{
    foreach (var start in new[] { AppContext.BaseDirectory, Environment.CurrentDirectory })
        for (var d = new DirectoryInfo(start); d != null; d = d.Parent)
            if (File.Exists(Path.Combine(d.FullName, "artifacts", "framework", "System.Private.CoreLib.dll"))) return Path.Combine(d.FullName, "artifacts", "framework");
    return null;
}

/// <summary>A project's build (SPEC 8: restore is .NET's): `dotnet build`, then the assembly it wrote (TargetPath).</summary>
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
            if (found.Length != 1) { Console.Error.WriteLine($"il2wasm-il: error: {full} holds {(found.Length == 0 ? "no project file" : "more than one project file")}; name one"); return null; }
            project = found[0];
        }
        if (!File.Exists(project)) { Console.Error.WriteLine($"il2wasm-il: error: no such project or assembly: {input}"); return null; }
        var props = new List<string> { "-p:Configuration=" + configuration };
        props.AddRange(properties.Select(p => "-p:" + p));
        if (!noBuild)
        {
            var sw = Stopwatch.StartNew();
            int status = Dotnet(["build", project, "-nologo", "-v", "q", .. props], echo: true, out _);
            if (status != 0) { Console.Error.WriteLine($"il2wasm-il: error: dotnet build {Path.GetFileName(project)} failed ({status})"); return null; }
            Console.Error.WriteLine($"il2wasm-il: built {Path.GetFileName(project)} in {sw.Elapsed.TotalSeconds:F1} s");
        }
        if (Dotnet(["msbuild", project, "-nologo", "-getProperty:TargetPath", .. props], echo: false, out var text) != 0 || text.Trim().Length == 0)
        { Console.Error.WriteLine($"il2wasm-il: error: no TargetPath from {Path.GetFileName(project)}: {text.Trim()}"); return null; }
        var target = text.Trim().Split('\n').Last().Trim();
        if (!File.Exists(target)) { Console.Error.WriteLine($"il2wasm-il: error: the build wrote no {target}"); return null; }
        return Path.GetFullPath(target);
    }

    /// <summary>The project's Il2WasmKeepMetadata property: a semicolon-separated list of assemblies and types whose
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
        if (Dotnet(["msbuild", project, "-nologo", "-getProperty:Il2WasmKeepMetadata", .. props], echo: false, out var text) != 0) return [];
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
}
