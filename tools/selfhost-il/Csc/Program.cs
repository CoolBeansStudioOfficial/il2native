// il2native-csc <file.cs>... -r <reference.dll|dir>... -out <x.dll> [-target exe|library] [-pathmap from=to]
//             [-define:A;B] [-nullable:enable|disable|warnings|annotations] [-langversion:<v>] [-unsafe[+|-]] [-nowarn:1701;1702]
//             [-generators:<package>] [-property:<name>=<value>]
//
// Roslyn's C# compiler as the self-hosted toolchain runs it: the files are parsed (C# preview), bound against the
// references (a directory gives every *.dll in it), and emitted deterministically (the portable PDB next to the DLL).
// Single-threaded (concurrent build off), so a build is the same on every engine.
// Source generators: a module cannot load an analyzer assembly at run time, so the generators this compiler can run are linked
// into it, by package: -generators:Godot.SourceGenerators (Godot.NET.Sdk's implicit package: its seven [Generator] classes, as
// Roslyn finds them in the analyzer assembly) runs them before the emit, with each -property as the analyzer config's global
// option build_property.<name> (MSBuild's CompilerVisibleProperty, which the package's build props list).
using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Emit;

var files = new List<string>();
var refs = new List<string>();
string? output = null;
var kind = OutputKind.ConsoleApplication;
var pathMap = new List<KeyValuePair<string, string>>();
var defines = new List<string>();
var nullable = NullableContextOptions.Enable;
var langVersion = LanguageVersion.Preview;
bool unsafeCode = true;
var nowarn = new List<string>();
var generators = new List<ISourceGenerator>();
var properties = new Dictionary<string, string>();
for (int i = 0; i < args.Length; i++)
{
    switch (args[i])
    {
        case "-r": refs.Add(args[++i]); break;
        case "-out": output = args[++i]; break;
        case "-target": kind = args[++i] == "library" ? OutputKind.DynamicallyLinkedLibrary : OutputKind.ConsoleApplication; break;
        case "-pathmap":
            var m = args[++i];
            int eq = m.IndexOf('=');
            pathMap.Add(new(m[..eq], m[(eq + 1)..]));
            break;
        case var d when d.StartsWith("-define:"): defines.AddRange(d["-define:".Length..].Split(';', StringSplitOptions.RemoveEmptyEntries)); break;
        case var n when n.StartsWith("-nullable:"):
            nullable = n["-nullable:".Length..] switch
            {
                "enable" => NullableContextOptions.Enable, "disable" => NullableContextOptions.Disable,
                "warnings" => NullableContextOptions.Warnings, "annotations" => NullableContextOptions.Annotations,
                var v => throw new ArgumentException($"il2native-csc: unknown nullable context {v}"),
            };
            break;
        case var l when l.StartsWith("-langversion:"):
            if (!LanguageVersionFacts.TryParse(l["-langversion:".Length..], out langVersion)) { Console.Error.WriteLine($"il2native-csc: unknown language version {l}"); return 2; }
            break;
        case var w when w.StartsWith("-nowarn:"): nowarn.AddRange(w["-nowarn:".Length..].Split([';', ','], StringSplitOptions.RemoveEmptyEntries).Select(n => n.StartsWith("CS") ? n : "CS" + n.PadLeft(4, '0'))); break;
        case var g when g.StartsWith("-generators:"):
            switch (g["-generators:".Length..])
            {
                case "Godot.SourceGenerators":
                    generators.AddRange(new ISourceGenerator[]
                    {
                        new Godot.SourceGenerators.GodotPluginsInitializerGenerator(), new Godot.SourceGenerators.ScriptMethodsGenerator(),
                        new Godot.SourceGenerators.ScriptPathAttributeGenerator(), new Godot.SourceGenerators.ScriptPropertiesGenerator(),
                        new Godot.SourceGenerators.ScriptPropertyDefValGenerator(), new Godot.SourceGenerators.ScriptSerializationGenerator(),
                        new Godot.SourceGenerators.ScriptSignalsGenerator(),
                    });
                    break;
                case var other: Console.Error.WriteLine($"il2native-csc: no generators of {other} are linked into this compiler"); return 2;
            }
            break;
        case var pr when pr.StartsWith("-property:"):
            var kv = pr["-property:".Length..];
            int at = kv.IndexOf('=');
            properties["build_property." + kv[..at]] = kv[(at + 1)..];
            break;
        case "-unsafe": case "-unsafe+": unsafeCode = true; break;
        case "-unsafe-": unsafeCode = false; break;
        default:
            if (args[i].StartsWith('-')) { Console.Error.WriteLine($"il2native-csc: unknown option {args[i]}"); return 2; }
            files.Add(args[i]);
            break;
    }
}
if (files.Count == 0 || output == null)
{
    Console.Error.WriteLine("usage: il2native-csc <file.cs>... -r <reference.dll|dir>... -out <x.dll> [-target exe|library] [-pathmap from=to] [-define:A;B] [-nullable:<context>] [-langversion:<v>] [-unsafe[+|-]] [-nowarn:<codes>]");
    return 2;
}
var parse = new CSharpParseOptions(langVersion, preprocessorSymbols: defines);
var trees = files.Select(f => CSharpSyntaxTree.ParseText(File.ReadAllText(f), parse, path: f, encoding: System.Text.Encoding.UTF8)).ToList();
var references = new List<MetadataReference>();
foreach (var r in refs)
{
    if (Directory.Exists(r))
        foreach (var d in Directory.GetFiles(r, "*.dll").OrderBy(d => d, StringComparer.Ordinal)) references.Add(MetadataReference.CreateFromFile(d));
    else references.Add(MetadataReference.CreateFromFile(r));
}
var options = new CSharpCompilationOptions(kind, optimizationLevel: OptimizationLevel.Release, deterministic: true, concurrentBuild: false, allowUnsafe: unsafeCode, nullableContextOptions: nullable);
if (nowarn.Count > 0) options = options.WithSpecificDiagnosticOptions(nowarn.Distinct().Select(n => new KeyValuePair<string, ReportDiagnostic>(n, ReportDiagnostic.Suppress)));
if (pathMap.Count > 0) options = options.WithSourceReferenceResolver(new SourceFileResolver(ImmutableArray<string>.Empty, null, pathMap.ToImmutableArray()));
Compilation compilation = CSharpCompilation.Create(Path.GetFileNameWithoutExtension(output), trees, references, options);
if (generators.Count > 0)
{
    var driver = CSharpGeneratorDriver.Create(generators, parseOptions: parse, optionsProvider: new BuildProperties(properties));
    driver.RunGeneratorsAndUpdateCompilation(compilation, out compilation, out var generatorDiagnostics);
    foreach (var d in generatorDiagnostics) if (d.Severity >= DiagnosticSeverity.Warning) Console.Error.WriteLine(d.ToString());
    if (generatorDiagnostics.Any(d => d.Severity == DiagnosticSeverity.Error)) { Console.Error.WriteLine("il2native-csc: the generators failed"); return 1; }
}
var pdb = Path.ChangeExtension(output, ".pdb");
using var dll = new MemoryStream();
using var pdbStream = new MemoryStream();
var result = compilation.Emit(dll, pdbStream, options: new EmitOptions(debugInformationFormat: DebugInformationFormat.PortablePdb, pdbFilePath: Path.GetFileName(pdb)));
int errors = 0;
foreach (var d in result.Diagnostics.OrderBy(d => d.Location.SourceSpan.Start))
{
    if (d.Severity == DiagnosticSeverity.Error) errors++;
    if (d.Severity >= DiagnosticSeverity.Warning) Console.Error.WriteLine(d.ToString());
}
if (!result.Success) { Console.Error.WriteLine($"il2native-csc: {errors} error(s)"); return 1; }
File.WriteAllBytes(output, dll.ToArray());
File.WriteAllBytes(pdb, pdbStream.ToArray());
return 0;

/// <summary>The analyzer config the generators read: the global options (build_property.*), nothing per file.</summary>
sealed class BuildProperties(Dictionary<string, string> values) : Microsoft.CodeAnalysis.Diagnostics.AnalyzerConfigOptionsProvider
{
    readonly Options _global = new(values), _none = new([]);
    public override Microsoft.CodeAnalysis.Diagnostics.AnalyzerConfigOptions GlobalOptions => _global;
    public override Microsoft.CodeAnalysis.Diagnostics.AnalyzerConfigOptions GetOptions(SyntaxTree tree) => _none;
    public override Microsoft.CodeAnalysis.Diagnostics.AnalyzerConfigOptions GetOptions(AdditionalText textFile) => _none;

    sealed class Options(Dictionary<string, string> values) : Microsoft.CodeAnalysis.Diagnostics.AnalyzerConfigOptions
    {
        public override bool TryGetValue(string key, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out string? value) => values.TryGetValue(key, out value);
    }
}
