using System.Diagnostics;
using System.Globalization;
using System.IO.Compression;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;
using System.Text;
using System.Text.RegularExpressions;
using Canopy;
using Canopy.Compiler;
using Canopy.Compiler.Division;
using Canopy.Compiler.Rules;
using Canopy.Cuda;
using Canopy.WebGpu;
using CanopyTests;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

/// <summary>
/// Section 8.4 of SPEC.md: the division into kernels is chosen from measurements on real programs for each kind of device. The numbers
/// are data that the rules read, so the compiler is built once, with this tool: the tool hands the generator one table after another in
/// its own process, has it write the programs of <see cref="Timed"/>, and compiles them in memory.
///
/// One number is moved at a time, to the value below or above the present one, until no move gains anything. A program is timed only on
/// the kinds of device whose code of it differs between the two tables, the two in turns. A move is made if the product of the time
/// ratios says it gains and no program loses more than 3 %. No build does any of this.
///   dotnet run -c Release --project tests/Canopy.Timing choose
/// </summary>
static class Choosing
{
    const double MostLost = 1.03, LeastGained = 0.97;
    const int Later = 9, Firsts = 3;

    static readonly (string Name, int[] Values)[] Numbers = [("columns-per-loop", [6, 10, 16, 24]), ("shared-part-lines", [10, 20, 40, 80])];
    static readonly Target[] Kinds = [Target.Cpu, Target.WebGpu, Target.Cuda];

    /// <summary>The programs as one table of numbers gives them.</summary>
    /// <param name="Code">For each class of a pipeline, what each kind of device has of it.</param>
    sealed record Built(byte[] Image, Dictionary<string, string[]> Code);

    static readonly Stopwatch Clock = Stopwatch.StartNew();

    public static void Choose()
    {
        Environment.SetEnvironmentVariable("CUDA_CACHE_DISABLE", "1");
        var root = Path.GetFullPath(Path.Combine(Folder(), "..", ".."));
        var table = Path.Combine(root, "src", "Canopy.Compiler", "Division", "Measured.txt");
        var compilation = Programs(root);
        var built = new Dictionary<string, Built>();
        var present = Kinds.Select(k => Measured.All.Single(c => c.Target == k)).Select(c => new[] { c.ColumnsPerLoop, c.SharedPartLines }).ToArray();
        var before = present.Select(v => v.ToArray()).ToArray();
        var said = new List<string>();

        Built Of(int[][] values)
        {
            var key = string.Join(";", values.Select(v => string.Join(",", v)));
            if (built.TryGetValue(key, out var known)) return known;
            var made = Make(compilation, [.. Kinds.Select((k, i) => new Chosen(k, values[i][0], values[i][1]))], [.. Timed.Programs.Select(p => p.Pipeline)]);
            Say($"generated and compiled {key}");
            return built[key] = made;
        }

        said.AddRange(Curves());
        var hasMoved = true;
        var tried = new HashSet<string>();
        while (hasMoved)
        {
            hasMoved = false;
            foreach (var (number, (name, values)) in Numbers.Index())
                foreach (var direction in (int[])[-1, 1])
                {
                    var next = present.Select(v => v.ToArray()).ToArray();
                    foreach (var kind in next)
                        if (Array.IndexOf(values, kind[number]) + direction is var at && at >= 0 && at < values.Length)
                            kind[number] = values[at];
                    var (current, moved) = (Of(present), Of(next));
                    var kinds = present.Select(v => v.ToArray()).ToArray();
                    foreach (var (i, kind) in Kinds.Index())
                    {
                        var what = $"{kind} {name} {present[i][number]} to {next[i][number]}";
                        if (next[i][number] == present[i][number] || !tried.Add(what + " beside " + string.Join(",", present[i]))) continue;
                        var differ = Timed.Programs.Where(p => current.Code[p.Pipeline][i] != moved.Code[p.Pipeline][i]).ToList();
                        if (differ.Count == 0)
                        {
                            Say($"{what}: the code of no program differs");
                            continue;
                        }

                        var ratios = Compare(kind, current, moved, [.. differ.Select(p => p.Name)]);
                        var (mean, worst) = (Math.Exp(ratios.Average(Math.Log)), ratios.Max());
                        var gains = mean < LeastGained && worst <= MostLost;
                        said.Add($"# {what}: {differ.Count} programs differ, times {mean:F3} of those before, at worst {worst:F3}{(gains ? ", taken" : "")}");
                        Say(said[^1]);
                        if (!gains) continue;
                        kinds[i][number] = next[i][number];
                        hasMoved = true;
                    }

                    present = kinds;
                }
        }

        var lines = new List<string>
        {
            "# How steps are put into kernels where that cannot be proven best: one line for each kind of device and number, \"kind name value\".",
            "# Written by \"dotnet run -c Release --project tests/Canopy.Timing choose\", never by a build. Only the CPU's loops read columns-per-loop.",
            $"# Chosen on {Environment.MachineName} at commit {Commit()}, {DateTime.UtcNow:u}, from {string.Join(", ", before.Select((v, i) => $"{Kinds[i]} {v[0]} and {v[1]}"))}.",
        };
        lines.AddRange(said);
        foreach (var (number, (name, _)) in Numbers.Index()) lines.AddRange(Kinds.Select((k, i) => $"{k.ToString().ToLowerInvariant()} {name} {present[i][number]}"));
        File.WriteAllLines(table, lines);
        foreach (var line in lines) Console.WriteLine(line);
        Say("done");
    }

    /// <summary>
    /// The made programs of <see cref="Borders"/>: how long each takes with each value of its number on each kind of device, with the
    /// kernels translated anew and later. What is said is what the best value is for each size of the program, and for all sizes together.
    /// </summary>
    static List<string> Curves()
    {
        (string Name, int Number, Func<int, string> Program, int[] Sizes, int[] Values, Target[] Kinds)[] curves =
        [
            ("columns-per-loop", 0, Borders.Columns, [8, 12, 16, 24, 32, 40], [4, 6, 8, 10, 16, 24, 1000], [Target.Cpu]),
            ("shared-part-lines", 1, Borders.Shared, [3, 6, 12, 24, 40], [1, 1000], Kinds),
        ];
        var said = new List<string>();
        var parsing = new CSharpParseOptions(LanguageVersion.CSharp14);
        var once = CSharpSyntaxTree.ParseText(File.ReadAllText(Path.Combine(Folder(), "Once.cs")), parsing);
        foreach (var curve in curves)
        {
            // For each kind, device and whether it is the first run: the time of each value, over that of the best, for every size.
            var all = new Dictionary<string, List<double[]>>();
            foreach (var size in curve.Sizes)
            {
                var project = Project([CSharpSyntaxTree.ParseText(curve.Program(size), parsing), once]);
                var builds = curve.Values.Select(value => Make(project, [.. Measured.All.Select(c => curve.Number == 0 ? c with { ColumnsPerLoop = value } : c with { SharedPartLines = value })], ["P"])).ToList();
                foreach (var (i, kind) in Kinds.Index())
                {
                    if (!curve.Kinds.Contains(kind)) continue;
                    if (builds.Select(b => b.Code["P"][i]).Distinct().Count() == 1)
                    {
                        Say($"{curve.Name}, {size}, {kind}: every value gives the same code");
                        continue;
                    }

                    for (var which = 0; which < (kind == Target.Cpu ? 2 : 1); which++)
                    {
                        var (device, first, later) = Turns(kind, which, builds);
                        foreach (var (label, times) in (IEnumerable<(string, double[])>)[("first", first), ("later", later)])
                        {
                            Say($"{curve.Name}, {size}, {label}, {device}: " + string.Join(", ", curve.Values.Zip(times, (v, t) => $"{v}: {t:F2} ms")));
                            var key = $"{kind.ToString().ToLowerInvariant()}, {label}, {device}";
                            if (!all.TryGetValue(key, out var known)) all[key] = known = [];
                            known.Add([.. times.Select(t => t / times.Min())]);
                        }
                    }
                }
            }

            foreach (var (key, ratios) in all)
            {
                var together = curve.Values.Select((v, j) => Math.Exp(ratios.Average(r => Math.Log(r[j])))).ToArray();
                said.Add($"# {curve.Name} on made programs, {key}: {curve.Values[Array.IndexOf(together, together.Min())]} is best over all sizes; times of the best of each size: "
                    + string.Join(", ", curve.Values.Zip(together, (v, t) => $"{v}: {t:F3}")));
                Say(said[^1]);
            }
        }

        return said;
    }

    /// <summary>The times of one made program as several tables give it, on one device, all in turns.</summary>
    static (string Device, double[] First, double[] Later) Turns(Target kind, int which, IReadOnlyList<Built> builds)
    {
        var first = builds.Select(_ => new double[Firsts]).ToList();
        var later = builds.Select(_ => new double[Later]).ToList();
        var last = new Loaded[builds.Count];
        for (var i = 0; i < Firsts; i++)
            for (var j = 0; j < builds.Count; j++)
            {
                var at = (i + j) % builds.Count;
                last[at]?.Dispose();
                last[at] = new(builds[at], kind, which, "made");
                first[at][i] = last[at].Run();
            }

        for (var i = 0; i < Later; i++)
            for (var j = 0; j < builds.Count; j++)
                later[(i + j) % builds.Count][i] = last[(i + j) % builds.Count].Run();
        var name = last[0].Device;
        foreach (var loaded in last) loaded.Dispose();
        return (name, [.. first.Select(Middle)], [.. later.Select(Middle)]);
    }

    static void Say(string what) => Console.WriteLine($"{Clock.Elapsed.TotalSeconds,7:F0} s  {what}");

    /// <summary>The sources of the programs and of what fills their inputs, as one project.</summary>
    static CSharpCompilation Programs(string root)
    {
#if FRONT
        var repository = Path.GetFullPath(Path.Combine(root, ".."));
#endif
        string[] files =
        [
            Path.Combine(root, "tests", "Canopy.Examples", "Calls.cs"),
            Path.Combine(root, "tests", "Canopy.Examples", "Specification.cs"),
#if FRONT
            .. Directory.GetFiles(Path.Combine(repository, "src", "IL2Native.Front"), "*.cs"),
            Path.Combine(repository, "tests", "IL2Native.Front.Tests", "Assemblies.cs"),
#endif
            Path.Combine(root, "tests", "Canopy.Tests", "CallGraph.cs"),
            Path.Combine(root, "tests", "Canopy.Tests", "CallGraphRuns.cs"),
            Path.Combine(root, "tests", "Canopy.Timing", "Timed.cs"),
            Path.Combine(root, "tests", "Canopy.Timing", "Once.cs"),
        ];
        var parsing = new CSharpParseOptions(LanguageVersion.CSharp14);
#if FRONT
        parsing = parsing.WithPreprocessorSymbols("FRONT");
#endif
        return Project(files.Select(f => CSharpSyntaxTree.ParseText(File.ReadAllText(f), parsing, f)));
    }

    /// <summary>Sources as a project that refers to what this tool was built with.</summary>
    static CSharpCompilation Project(IEnumerable<SyntaxTree> sources)
    {
        var parsing = new CSharpParseOptions(LanguageVersion.CSharp14);
        const string usings = "global using System; global using System.Collections.Generic; global using System.IO; global using System.Linq; "
            + "global using System.Numerics; global using System.Threading; global using System.Threading.Tasks; global using Canopy;";

        // What this tool was built with, but for the programs themselves, which are here as sources.
        string[] own = ["Canopy.Examples", "IL2Native.Front", "Canopy.Timing", "Canopy.Compiler"];
        var references = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator)
            .Where(path => !own.Contains(Path.GetFileNameWithoutExtension(path)))
            .Select(path => MetadataReference.CreateFromFile(path));
        return CSharpCompilation.Create(
            "Chosen.Programs",
            [.. sources, CSharpSyntaxTree.ParseText(usings, parsing)],
            references,
            new(OutputKind.DynamicallyLinkedLibrary, optimizationLevel: OptimizationLevel.Release, allowUnsafe: true, nullableContextOptions: NullableContextOptions.Enable));
    }

    static Built Make(CSharpCompilation compilation, IReadOnlyList<Chosen> values, IReadOnlyList<string> pipelines)
    {
        var options = (CSharpParseOptions)compilation.SyntaxTrees.First().Options;
        var driver = CSharpGeneratorDriver.Create([new CanopyGenerator { Measured = values }.AsSourceGenerator()], parseOptions: options)
            .RunGeneratorsAndUpdateCompilation(compilation, out var generated, out var reported);
        using var image = new MemoryStream();
        var emitted = generated.Emit(image);
        var errors = reported.Concat(emitted.Diagnostics).Where(d => d.Severity == DiagnosticSeverity.Error).ToList();
        if (errors.Count > 0) throw new InvalidOperationException(string.Join("\n", errors.Take(10)));
        var trees = driver.GetRunResult().GeneratedTrees;
        return new(image.ToArray(), pipelines.ToDictionary(p => p, p => Parts(trees.Single(t => t.FilePath.EndsWith($"{p}.Pipeline.g.cs", StringComparison.Ordinal)).ToString())));
    }

    static readonly Regex Packed = new("\"([A-Za-z0-9+/=]{200,})\"", RegexOptions.Compiled);

    /// <summary>Of a written pipeline, the C# that processors run, and the kernels of each language for cards, which are packed in it.</summary>
    static string[] Parts(string code)
    {
        var (webGpu, cuda) = (new StringBuilder(), new StringBuilder());
        var processors = Packed.Replace(code, packed =>
        {
            var kernel = Unpack(packed.Groups[1].Value);
            if (!kernel.Contains("@compute", StringComparison.Ordinal)) cuda.Append(kernel);
            if (!kernel.Contains(".entry", StringComparison.Ordinal)) webGpu.Append(kernel);
            return "\"\"";
        });
        return [processors, webGpu.ToString(), cuda.ToString()];
    }

    static string Unpack(string packed)
    {
        try
        {
            using var unpacked = new DeflateStream(new MemoryStream(Convert.FromBase64String(packed)), CompressionMode.Decompress);
            return new StreamReader(unpacked).ReadToEnd();
        }
        catch (Exception problem) when (problem is FormatException or InvalidDataException)
        {
            return packed;
        }
    }

    /// <summary>
    /// The times of one table against those of another on one kind of device: for each program and device, the ratio of the first runs,
    /// which have the kernels translated, and that of later runs. The two tables are timed in turns.
    /// </summary>
    static List<double> Compare(Target kind, Built one, Built other, IReadOnlyList<string> programs)
    {
        var ratios = new List<double>();
        foreach (var program in programs)
        {
            var devices = kind == Target.Cpu ? 2 : 1;
            for (var which = 0; which < devices; which++)
            {
                double[][] first = [new double[Firsts], new double[Firsts]], later = [new double[Later], new double[Later]];
                var name = "";
                var last = new Loaded[2];
                for (var i = 0; i < Firsts; i++)
                    foreach (var side in (int[])[i % 2, 1 - i % 2])
                    {
                        last[side]?.Dispose();
                        last[side] = new(side == 0 ? one : other, kind, which, program);
                        name = last[side].Device;
                        first[side][i] = last[side].Run();
                    }

                for (var i = 0; i < Later; i++)
                    foreach (var side in (int[])[i % 2, 1 - i % 2])
                        later[side][i] = last[side].Run();
                foreach (var loaded in last) loaded.Dispose();
                foreach (var (label, times) in (IEnumerable<(string, double[][])>)[("first", first), ("later", later)])
                {
                    var (a, b) = (Middle(times[0]), Middle(times[1]));
                    Say($"  {program}, {label}, {name}: {a:F2} ms and {b:F2} ms");
                    ratios.Add(b / a);
                }
            }
        }

        return ratios;
    }

    static double Middle(double[] times) => times.Order().ElementAt(times.Length / 2);

    /// <summary>One program of one build on one device, loaded anew with a folder of translated kernels of its own that is empty.</summary>
    sealed class Loaded : IDisposable
    {
        readonly string folder = Directory.CreateTempSubdirectory("canopy-choose").FullName;
        readonly AssemblyLoadContext context = new(null, isCollectible: true);
        readonly IDisposable? driver;

        public Func<double> Run { get; }
        public string Device { get; }

        public Loaded(Built build, Target kind, int which, string program)
        {
            Canopy.Device device;
            if (kind == Target.Cuda)
            {
                var cuda = CudaDriver.Open(cache: folder);
                (driver, device) = (cuda, cuda.Devices[0]);
            }
            else if (kind == Target.WebGpu)
            {
                var library = WebGpuLibrary.Open(Devices.LibraryPath, cache: folder);
                (driver, device) = (library, library.Devices[0]);
            }
            else device = which == 0 ? Canopy.Device.Cores : Canopy.Device.SingleCore;

            Device = device.Name;
            var assembly = context.LoadFromStream(new MemoryStream(build.Image));
            Run = (Func<double>)assembly.GetType("Timed")!.GetMethod(nameof(Timed.On))!.Invoke(null, [program, device])!;
        }

        public void Dispose()
        {
            driver?.Dispose();
            context.Unload();
            try
            {
                Directory.Delete(folder, recursive: true);
            }
            catch (IOException)
            {
                // A driver that still holds a file leaves it to the system's cleaning.
            }
        }
    }

    static string Folder([CallerFilePath] string path = "") => Path.GetDirectoryName(path)!;

    static string Commit()
    {
        using var git = Process.Start(new ProcessStartInfo("git", "describe --always --dirty") { RedirectStandardOutput = true, RedirectStandardError = true, WorkingDirectory = Folder() })!;
        var told = git.StandardOutput.ReadToEnd().Trim();
        git.WaitForExit();
        return told.Length > 0 ? told : "unknown";
    }
}
