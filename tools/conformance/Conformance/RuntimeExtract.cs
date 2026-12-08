using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Conformance;

/// <summary>
/// dotnet/runtime's runtime tests (src/tests) as plain SDK projects (SPEC 16). Each upstream test project (.csproj or
/// .ilproj) becomes one case project in the work directory that compiles the same sources, unchanged, against the same
/// test libraries, built from the same pinned checkout: CoreCLRTestLibrary (TestLibrary), Microsoft.DotNet.XUnitExtensions
/// (from the VMR commit runtime's Version.Details.xml names), xunit's attributes and asserts from nuget.org. A C# case
/// gets one more file, an InternalsVisibleTo for the generated runner that calls its tests (tools/conformance's
/// runtime-runners step), as the upstream merged runner compiles into the test's own assembly.
///
/// Exclusions follow SPEC 16: a project is excluded only when upstream's own project says that no .NET runtime runs it
/// on the browser platform: its CLRTestTargetUnsupported, DisableProjectBuild or NativeAotIncompatible is true in each
/// of .NET's three browser configurations (Mono, CoreCLR, NativeAOT). The properties and conditions that excluded it are
/// the recorded reason. Attribute-level exclusions (SkipOnPlatform, PlatformSpecific) are applied per test method by
/// the runner step; tools/conformance/runtime-exclusions.txt adds the rest, each with its reason.
/// </summary>
static class RuntimeExtract
{
    public sealed class Case
    {
        public string Id { get; set; } = "";             // the project's path under src/tests, without extension, '/' separated
        public string Kind { get; set; } = "";           // cs | il
        public string Project { get; set; } = "";        // full path of the upstream project
        public string AssemblyName { get; set; } = "";
        public List<string> Sources { get; set; } = new();
        public List<string> References { get; set; } = new();   // ids of other case/helper projects
        public bool TestLibrary { get; set; }
        public bool Helper { get; set; }                 // BuildOnly / SharedLibrary, or only referenced: no tests of its own
        public string OutputType { get; set; } = "";
        public bool AllowUnsafe { get; set; }
        public string Optimize { get; set; } = "";
        public string DebugType { get; set; } = "";
        public string DefineConstants { get; set; } = "";
        public string NoWarn { get; set; } = "";
        public string Features { get; set; } = "";
        public string Arguments { get; set; } = "";
        public bool ProcessIsolation { get; set; }
        public Dictionary<string, string> Environment { get; set; } = new();
        public List<string> Native { get; set; } = new();       // CMakeProjectReference: native test libraries
        public List<string> EmbeddedResources { get; set; } = new();
        public List<string> PackageReferences { get; set; } = new();
        public string Mode { get; set; } = "";           // facts: xunit test methods, called by a generated runner; main: its own entry point
        public string? Excluded { get; set; }
        public List<string> Notes { get; set; } = new();
        public string Hash { get; set; } = "";
    }

    static readonly (string Name, Dictionary<string, string> Props)[] Configs =
    {
        ("mono", new() { ["RuntimeFlavor"] = "mono", ["TargetsMobile"] = "true" }),
        ("coreclr", new() { ["RuntimeFlavor"] = "coreclr", ["TargetsBrowserOnCoreCLR"] = "true", ["TargetsMobile"] = "false" }),
        ("nativeaot", new() { ["RuntimeFlavor"] = "coreclr", ["TestBuildMode"] = "nativeaot", ["TargetsMobile"] = "false" }),
    };

    static Dictionary<string, string> Globals(string checkout)
    {
        var tests = Path.Combine(checkout, "src", "tests") + "/";
        return new(StringComparer.OrdinalIgnoreCase)
        {
            ["Configuration"] = "Release", ["RepoRoot"] = checkout.TrimEnd('/') + "/", ["TestSourceDir"] = tests,
            ["TestLibraryProjectPath"] = tests + "Common/CoreCLRTestLibrary/CoreCLRTestLibrary.csproj",
            ["InteropCommonDir"] = tests + "Interop/common/",
            ["NetCoreAppToolCurrent"] = "net11.0", ["NetCoreAppCurrent"] = "net11.0", ["TargetFramework"] = "net11.0",
            ["TargetOS"] = "browser", ["TargetArchitecture"] = "wasm", ["TargetBits"] = "32", ["TargetsBrowser"] = "true",
            ["TargetsWasm"] = "true", ["TargetsUnix"] = "false", ["TargetsWindows"] = "false", ["TargetsOSX"] = "false",
            ["TargetsAppleMobile"] = "false", ["TargetsAndroid"] = "false", ["TargetsLinux"] = "false", ["TargetsWasi"] = "false",
            ["BuildArch"] = "wasm", ["HostOS"] = "linux", ["OutputType"] = "", ["CLRTestKind"] = "BuildAndRun",
        };
    }

    public static int Run(string checkout, string work, string? exclusionsFile = null)
    {
        // the harness's own exclusions (tools/conformance/runtime-exclusions.txt): pattern, then the reason
        var extra = new List<(System.Text.RegularExpressions.Regex Rx, string Reason)>();
        if (exclusionsFile != null)
            foreach (var raw in File.ReadAllLines(exclusionsFile))
            {
                var line = raw.Trim();
                if (line.Length == 0 || line.StartsWith('#')) continue;
                var sp = line.IndexOfAny(new[] { ' ', '\t' });
                var pat = sp < 0 ? line : line[..sp];
                var rx = "^" + System.Text.RegularExpressions.Regex.Escape(pat).Replace("\\*\\*", "\u0001").Replace("\\*", "[^/]*").Replace("\u0001", ".*") + "$";
                extra.Add((new System.Text.RegularExpressions.Regex(rx), sp < 0 ? "" : line[sp..].Trim()));
            }
        checkout = Path.GetFullPath(checkout).TrimEnd('/');
        var testsDir = Path.Combine(checkout, "src", "tests");
        var projects = Directory.EnumerateFiles(testsDir, "*.*proj", SearchOption.AllDirectories)
            .Where(p => p.EndsWith(".csproj") || p.EndsWith(".ilproj"))
            .Select(Path.GetFullPath).Order(StringComparer.Ordinal).ToList();
        string Rel(string p) => Path.GetRelativePath(testsDir, p).Replace('\\', '/');
        string IdOf(string p) => Rel(p)[..Rel(p).LastIndexOf('.')];

        var cases = new Dictionary<string, Case>(StringComparer.Ordinal);
        int runners = 0, infra = 0;
        foreach (var proj in projects)
        {
            var rel = Rel(proj);
            // the test tree's own infrastructure (the runners' generators, the wrapper library, xharness): not tests
            if (rel.StartsWith("Common/", StringComparison.Ordinal)) { infra++; continue; }
            var m = new MsbuildLite(testsDir, Globals(checkout));
            m.EvaluateProject(proj);
            // a merged runner (MergedWrapperProjectReference, HasMergedInTests without sources of its own): upstream's grouping
            if (m.Items.ContainsKey("MergedWrapperProjectReference")) { runners++; continue; }
            var c = new Case { Id = IdOf(proj), Project = proj, Kind = proj.EndsWith(".ilproj") ? "il" : "cs" };
            c.AssemblyName = m.Prop("AssemblyName") is { Length: > 0 } an ? an : Path.GetFileNameWithoutExtension(proj);
            var ext = c.Kind == "il" ? ".il" : ".cs";
            c.Sources = (m.Items.GetValueOrDefault("Compile") ?? new()).Select(i => i.Include).Where(s => s.EndsWith(ext, StringComparison.OrdinalIgnoreCase)).Distinct().ToList();
            var missing = c.Sources.Where(s => !File.Exists(s)).ToList();
            if (missing.Count > 0) c.Notes.Add("missing sources: " + string.Join(", ", missing.Select(Rel)));
            c.Sources = c.Sources.Where(File.Exists).ToList();
            foreach (var r in m.Items.GetValueOrDefault("ProjectReference") ?? new())
            {
                var rp = r.Include.Replace('\\', '/');
                if (rp.EndsWith("CoreCLRTestLibrary.csproj", StringComparison.OrdinalIgnoreCase)) { c.TestLibrary = true; continue; }
                if (rp.Contains("/Common/XUnitWrapper", StringComparison.OrdinalIgnoreCase)) continue;
                if (r.Metadata.GetValueOrDefault("OutputItemType") == "Analyzer") continue;
                if (!File.Exists(rp)) { c.Notes.Add("missing project reference: " + rp); continue; }
                if (!rp.StartsWith(testsDir + "/")) { c.Notes.Add("project reference outside src/tests: " + rp); continue; }
                c.References.Add(IdOf(rp));
            }
            c.OutputType = m.Prop("OutputType");
            var kind = m.Prop("CLRTestKind");
            c.Helper = kind is "BuildOnly" or "SharedLibrary" || c.OutputType.Equals("Library", StringComparison.OrdinalIgnoreCase);
            c.AllowUnsafe = m.Prop("AllowUnsafeBlocks").Equals("true", StringComparison.OrdinalIgnoreCase);
            c.Optimize = m.Prop("Optimize");
            c.DebugType = m.Prop("DebugType");
            c.DefineConstants = m.Prop("DefineConstants");
            c.NoWarn = m.Prop("NoWarn");
            c.Features = m.Prop("Features");
            c.Arguments = m.Prop("CLRTestExecutionArguments");
            c.ProcessIsolation = m.Prop("RequiresProcessIsolation").Equals("true", StringComparison.OrdinalIgnoreCase);
            foreach (var e in m.Items.GetValueOrDefault("CLRTestEnvironmentVariable") ?? new())
                c.Environment[Path.GetFileName(e.Include)] = e.Metadata.GetValueOrDefault("Value") ?? "";
            c.Native = (m.Items.GetValueOrDefault("CMakeProjectReference") ?? new()).Select(i => Rel(i.Include)).ToList();
            c.EmbeddedResources = (m.Items.GetValueOrDefault("EmbeddedResource") ?? new()).Select(i => i.Include).Where(File.Exists).ToList();
            c.PackageReferences = (m.Items.GetValueOrDefault("PackageReference") ?? new()).Select(i => i.Include + "/" + (i.Metadata.GetValueOrDefault("Version") ?? "")).ToList();
            if (c.Sources.Count == 0) c.Notes.Add("no sources");
            var text = string.Concat(c.Sources.Select(File.ReadAllText));
            c.Mode = c.Kind == "il"
                ? (text.Contains("Xunit.FactAttribute") || text.Contains("Xunit.ConditionalFactAttribute") ? "facts" : text.Contains(".entrypoint") ? "main" : "")
                : (System.Text.RegularExpressions.Regex.IsMatch(text, @"\[\s*(Xunit\.)?(Fact|Theory|ConditionalFact|ConditionalTheory)\b") ? "facts"
                   : System.Text.RegularExpressions.Regex.IsMatch(text, @"\bstatic\s+(async\s+)?(int|void|Task|Task<int>)\s+Main\s*\(") ? "main" : "");

            // upstream's own statement, per browser configuration
            var reasons = new List<string>();
            bool everyConfig = true;
            foreach (var (name, props) in Configs)
            {
                var mc = new MsbuildLite(testsDir, Globals(checkout).Concat(props).GroupBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.Last().Value, StringComparer.OrdinalIgnoreCase));
                mc.EvaluateProject(proj);
                var why = new List<string>();
                if (mc.Prop("CLRTestTargetUnsupported").Equals("true", StringComparison.OrdinalIgnoreCase)) why.Add("CLRTestTargetUnsupported");
                if (mc.Prop("DisableProjectBuild").Equals("true", StringComparison.OrdinalIgnoreCase)) why.Add("DisableProjectBuild");
                if (name == "nativeaot" && mc.Prop("NativeAotIncompatible").Equals("true", StringComparison.OrdinalIgnoreCase)) why.Add("NativeAotIncompatible");
                if (why.Count == 0) { everyConfig = false; break; }
                reasons.Add($"{name}: {string.Join("+", why)}");
            }
            if (everyConfig) c.Excluded = "upstream marks it unsupported on the browser for every .NET runtime (" + string.Join("; ", reasons) + ")";
            foreach (var (rx, reason) in extra) if (c.Excluded == null && rx.IsMatch(c.Id)) c.Excluded = reason + " (tools/conformance/runtime-exclusions.txt)";
            cases[c.Id] = c;
        }

        // a project only referenced by others (and with no [Fact] of its own: decided by the runner step) is a helper
        var referenced = new HashSet<string>(cases.Values.SelectMany(c => c.References));
        foreach (var c in cases.Values)
        {
            if (referenced.Contains(c.Id) && c.Kind == "cs" && !c.OutputType.Equals("Exe", StringComparison.OrdinalIgnoreCase)) c.Helper = true;
            c.Hash = HashOf(c, cases);
        }

        Directory.CreateDirectory(work);
        var list = cases.Values.OrderBy(c => c.Id, StringComparer.Ordinal).ToList();
        File.WriteAllText(Path.Combine(work, "projects.json"), JsonSerializer.Serialize(list, new JsonSerializerOptions { WriteIndented = true, PropertyNamingPolicy = JsonNamingPolicy.CamelCase }));
        WriteBuild(checkout, work, list);
        Console.WriteLine($"runtime tests: {list.Count} projects ({list.Count(c => c.Kind == "cs")} C#, {list.Count(c => c.Kind == "il")} IL), "
            + $"{list.Count(c => c.Helper)} helpers, {list.Count(c => c.Excluded != null)} excluded by upstream's browser conditions, "
            + $"{list.Count(c => c.Native.Count > 0)} with native test libraries; {runners} merged runners and {infra} infrastructure projects skipped");
        return 0;
    }

    static string HashOf(Case c, Dictionary<string, Case> all)
    {
        using var h = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        void Add(string s) => h.AppendData(Encoding.UTF8.GetBytes(s + "\n"));
        var seen = new HashSet<string>();
        void Visit(Case x)
        {
            if (!seen.Add(x.Id)) return;
            Add(JsonSerializer.Serialize(NoHash(x)));
            foreach (var s in x.Sources) h.AppendData(File.ReadAllBytes(s));
            foreach (var r in x.References) if (all.TryGetValue(r, out var rc)) Visit(rc);
        }
        Visit(c);
        return Convert.ToHexString(h.GetHashAndReset())[..16].ToLowerInvariant();
    }

    static object NoHash(Case x) => new { x.Id, x.Kind, x.AssemblyName, x.Sources, x.References, x.TestLibrary, x.OutputType, x.AllowUnsafe, x.Optimize, x.DefineConstants, x.Arguments, x.Environment };

    /// <summary>The case projects: one per upstream project, in work/proj/&lt;id&gt;/, and the shared settings beside them.</summary>
    static void WriteBuild(string checkout, string work, List<Case> cases)
    {
        var proj = Path.Combine(work, "proj");
        Directory.CreateDirectory(proj);
        var byId = cases.ToDictionary(c => c.Id);
        string ProjPath(Case c) => Path.Combine(proj, c.Id, c.AssemblyName + (c.Kind == "il" ? ".ilproj" : ".csproj"));
        foreach (var c in cases)
        {
            var dir = Path.Combine(proj, c.Id);
            Directory.CreateDirectory(dir);
            var sb = new StringBuilder();
            sb.AppendLine(c.Kind == "il" ? "<Project Sdk=\"Microsoft.NET.Sdk.IL/11.0.0\">" : "<Project Sdk=\"Microsoft.NET.Sdk\">");
            sb.AppendLine($"  <!-- generated by il2native's tools/conformance from {Path.GetRelativePath(checkout, c.Project).Replace('\\', '/')} -->");
            sb.AppendLine("  <PropertyGroup>");
            sb.AppendLine($"    <AssemblyName>{Xml(c.AssemblyName)}</AssemblyName>");
            if (c.Mode == "main" && !c.Helper) sb.AppendLine("    <OutputType>Exe</OutputType>");
            if (c.AllowUnsafe) sb.AppendLine("    <AllowUnsafeBlocks>true</AllowUnsafeBlocks>");
            if (c.Optimize.Length > 0) sb.AppendLine($"    <Optimize>{Xml(c.Optimize)}</Optimize>");
            if (c.DebugType.Length > 0) sb.AppendLine($"    <DebugType>{Xml(c.DebugType)}</DebugType>");
            var defines = string.Join(";", c.DefineConstants.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Where(d => !d.StartsWith("$(")));
            if (defines.Length > 0) sb.AppendLine($"    <DefineConstants>$(DefineConstants);{Xml(defines)}</DefineConstants>");
            if (c.NoWarn.Length > 0) sb.AppendLine($"    <NoWarn>$(NoWarn);{Xml(c.NoWarn)}</NoWarn>");
            if (c.Features.Trim(';').Length > 0) sb.AppendLine($"    <Features>{Xml(c.Features.Trim(';'))}</Features>");
            sb.AppendLine("  </PropertyGroup>");
            sb.AppendLine("  <ItemGroup>");
            foreach (var s in c.Sources) sb.AppendLine($"    <Compile Include=\"{Xml(s)}\" Link=\"{Xml(Path.GetFileName(s))}\" />");
            if (c.Kind == "cs") sb.AppendLine("    <Compile Include=\"$(ConformanceShared)Ivt.cs\" Link=\"Ivt.cs\" />");
            foreach (var r in c.EmbeddedResources) sb.AppendLine($"    <EmbeddedResource Include=\"{Xml(r)}\" LogicalName=\"{Xml(Path.GetFileName(r))}\" />");
            if (c.TestLibrary || c.Kind == "cs") sb.AppendLine("    <ProjectReference Include=\"$(ConformanceShared)TestLibrary/TestLibrary.csproj\" />");
            foreach (var r in c.References) if (byId.TryGetValue(r, out var rc)) sb.AppendLine($"    <ProjectReference Include=\"{Xml(ProjPath(rc))}\" />");
            sb.AppendLine("  </ItemGroup>");
            sb.AppendLine("</Project>");
            Shared.WriteIfChanged(ProjPath(c), sb.ToString());
        }
    }

    static string Xml(string s) => System.Security.SecurityElement.Escape(s) ?? s;
}
