using System.Diagnostics;
using System.Globalization;
using System.Runtime.CompilerServices;
using Canopy;
using Canopy.Cuda;
using Canopy.Examples.Calls;
using Canopy.WebGpu;
using CanopyTests;
using IL2Native.Front;
using IL2Native.Tests;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

/// <summary>
/// Section 8.4 of SPEC.md: the division into kernels is chosen from measurements on real programs for each kind of device. This tries
/// the values of canopy/src/Canopy.Compiler/Division/Measured.txt that hang together in pairs. For each pair it builds the compiler,
/// has that build itself and the programs, and times them whole: building the examples, which runs the compiler's own pipelines, and
/// the first and the later runs of the front end and the examples on each kind of device. A kind gets the pair with the smallest
/// product of time ratios to what is recorded, among those where no program loses more than 3 %. The file then says what was measured.
/// No build does any of this.
///   dotnet run -c Release --project tests/Canopy.Timing choose
/// </summary>
static class Choosing
{
    const double MostLost = 1.03;
    const int Warm = 9;
    static readonly int[] Columns = [6, 10, 16, 24], Lines = [10, 20, 40, 80];
    static readonly string[] Kinds = ["cpu", "webgpu", "cuda"];

    // A compiler server would keep the compiler of the build before.
    const string Alone = "-p:UseSharedCompilation=false -nodeReuse:false";

    public static void Choose()
    {
        var root = Path.GetFullPath(Path.Combine(Folder(), "..", ".."));
        var table = Path.Combine(root, "src", "Canopy.Compiler", "Division", "Measured.txt");
        var recorded = File.ReadAllLines(table);
        int Recorded(string kind, string name) => int.Parse(recorded.First(l => l.StartsWith($"{kind} {name} ")).Split(' ')[2], CultureInfo.InvariantCulture);
        var baseline = (Columns: Recorded("cpu", "columns-per-loop"), Lines: Recorded("cpu", "shared-part-lines"));
        var measured = new Dictionary<(int, int), Dictionary<(string Kind, string Program), double>>();
        try
        {
            foreach (var pair in Columns.SelectMany(c => Lines.Select(l => (c, l))).Append(baseline).Distinct())
            {
                File.WriteAllLines(table, Table(Kinds.ToDictionary(k => k, _ => pair), []));
                measured[pair] = Measure(root);
                foreach (var (program, time) in measured[pair]) Console.WriteLine($"{pair.Item1} {pair.Item2}  {program.Kind,-7} {program.Program,-40} {time,10:N2} ms");
            }
        }
        finally
        {
            File.WriteAllLines(table, recorded);
        }

        var chosen = new Dictionary<string, (int, int)>();
        var said = new List<string> { $"# Chosen on {Environment.MachineName} at commit {Commit()}, {DateTime.UtcNow:u}. Ratios are to {baseline.Columns} columns and {baseline.Lines} lines." };
        foreach (var kind in Kinds)
        {
            var before = measured[baseline];
            var ratios = measured.ToDictionary(p => p.Key, p => p.Value.Where(t => t.Key.Kind == kind).Select(t => t.Value / before[t.Key]).ToList());
            var best = ratios.Where(p => p.Value.Count > 0 && p.Value.Max() <= MostLost).OrderBy(p => p.Value.Sum(Math.Log)).Select(p => ((int, int)?)p.Key).FirstOrDefault() ?? baseline;
            chosen[kind] = best;
            said.Add($"# {kind}: {best.Item1} columns, {best.Item2} lines; times {(ratios[best].Count == 0 ? 1 : Math.Exp(ratios[best].Average(Math.Log))):F3} of those before, at worst {(ratios[best].Count == 0 ? 1 : ratios[best].Max()):F3}:");
            said.AddRange(measured[best].Where(t => t.Key.Kind == kind).Select(t => $"#   {t.Key.Program}: {before[t.Key]:F2} ms before, {t.Value:F2} ms"));
        }

        File.WriteAllLines(table, Table(chosen, said));
        foreach (var line in said) Console.WriteLine(line);
    }

    static IEnumerable<string> Table(IReadOnlyDictionary<string, (int Columns, int Lines)> values, IEnumerable<string> said) =>
    [
        "# How steps are put into kernels where that cannot be proven best: one line for each kind of device and number, \"kind name value\".",
        "# Written by \"dotnet run -c Release --project tests/Canopy.Timing choose\", never by a build. Only the CPU's loops read columns-per-loop.",
        .. said,
        .. values.Select(v => $"{v.Key} columns-per-loop {v.Value.Columns}"),
        .. values.Select(v => $"{v.Key} shared-part-lines {v.Value.Lines}"),
    ];

    /// <summary>Builds with what the file says now, and times all programs.</summary>
    static Dictionary<(string, string), double> Measure(string root)
    {
        var work = Directory.CreateTempSubdirectory("canopy-choose").FullName;
        try
        {
            var compiler = Path.Combine(root, "src", "Canopy.Compiler");
            Dotnet(root, $"build \"{compiler}\" -c Release --no-incremental -v q --nologo {Alone}");
            foreach (var file in Directory.GetFiles(Path.Combine(compiler, "bin", "Release", "net10.0"), "*.dll")) File.Copy(file, Path.Combine(work, Path.GetFileName(file)));
            var by = $"\"-p:CanopyBuiltBy={work}\"";
            var timing = Path.Combine(root, "tests", "Canopy.Timing");
            Dotnet(root, $"build \"{timing}\" -c Release --no-incremental -v q --nologo {Alone} {by}");

            // The compiler that is in use now was built by what has the values of the file, so its rules run with their kernels.
            var start = Stopwatch.GetTimestamp();
            Dotnet(root, $"build \"{Path.Combine(root, "tests", "Canopy.Examples")}\" -c Release --no-incremental -p:BuildProjectReferences=false -v q --nologo {Alone} {by}");
            var times = new Dictionary<(string, string), double> { [("cpu", "the compiler on the examples")] = Stopwatch.GetElapsedTime(start).TotalMilliseconds };
            foreach (var line in Dotnet(root, $"\"{Path.Combine(timing, "bin", "Release", "net10.0", "Canopy.Timing.dll")}\" programs").Split('\n'))
                if (line.TrimEnd().Split('\t') is [var kind, var program, var time]) times[(kind, program)] = double.Parse(time, CultureInfo.InvariantCulture);
            return times;
        }
        finally
        {
            Directory.Delete(work, recursive: true);
        }
    }

    static string Dotnet(string folder, string arguments)
    {
        using var process = Process.Start(new ProcessStartInfo("dotnet", arguments) { RedirectStandardOutput = true, WorkingDirectory = folder })!;
        var said = process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        return process.ExitCode == 0 ? said : throw new InvalidOperationException($"dotnet {arguments} failed: {said}");
    }

    /// <summary>Times every program on every kind of device: one line each, "kind tab program tab milliseconds".</summary>
    public static void Programs()
    {
        var graph = new CallGraphRuns();
        var front = new Assemblies([typeof(Compilation).Assembly.Location, typeof(CSharpCompilation).Assembly.Location]);
        var (inRounds, byTree) = (graph.InRounds(1), graph.ByTree(1));
        var kernels = Directory.CreateTempSubdirectory("canopy-choose").FullName;
        try
        {
            Environment.SetEnvironmentVariable("CUDA_CACHE_DISABLE", "1");
            using var cuda = CudaDriver.Open(cache: kernels);
            using var library = WebGpuLibrary.Open(Devices.LibraryPath, cache: kernels);
            (string Kind, Device Device)[] devices = [("cpu", Device.Cores), ("cpu", Device.SingleCore), .. library.Devices.Select(d => ("webgpu", (Device)d)), .. cuda.Devices.Select(d => ("cuda", (Device)d))];
            foreach (var (kind, device) in devices)
            {
                Time(kind, device, "front", o => FrontEnd.Run(front.Input, device, o));
                Time(kind, device, "reachability", o => Reachable.Run(graph.Reachable(1), device, o));
                Time(kind, device, "ownership in rounds", o => OwnedInRounds.Run(inRounds, device, o));
                Time(kind, device, "ownership by tree", o => OwnedByTree.Run(byTree, device, o));
            }
        }
        finally
        {
            Directory.Delete(kernels, recursive: true);
        }
    }

    // The first run has the kernels translated, and so counts what a division costs before it saves anything.
    static void Time<O>(string kind, Device device, string name, Func<RunOptions, RunResult<O>> run) where O : class
    {
        var options = new RunOptions();
        var start = Stopwatch.GetTimestamp();
        RunResult<O> result;
        var tries = 0;
        do
        {
            (result, tries) = (run(options), tries + 1);
            options = result.Next ?? options;
        }
        while (result.Status is RunStatus.NeedsMoreRounds or RunStatus.NeedsMoreRoom && tries < 20);
        if (result.Status != RunStatus.Done) throw new InvalidOperationException($"{name} on {device.Name}: {result.Status} {result.Problem}");
        var first = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        var times = new double[Warm];
        for (var i = 0; i < Warm; i++)
        {
            var from = Stopwatch.GetTimestamp();
            run(options);
            times[i] = Stopwatch.GetElapsedTime(from).TotalMilliseconds;
        }

        Array.Sort(times);
        Console.WriteLine(string.Create(CultureInfo.InvariantCulture, $"{kind}\t{name}, first, {device.Name}\t{first}"));
        Console.WriteLine(string.Create(CultureInfo.InvariantCulture, $"{kind}\t{name}, {device.Name}\t{times[Warm / 2]}"));
    }

    static string Folder([CallerFilePath] string path = "") => Path.GetDirectoryName(path)!;

    static string Commit()
    {
        using var git = Process.Start(new ProcessStartInfo("git", "describe --always --dirty") { RedirectStandardOutput = true, WorkingDirectory = Folder() })!;
        var said = git.StandardOutput.ReadToEnd().Trim();
        git.WaitForExit();
        return said.Length > 0 ? said : "unknown";
    }
}
