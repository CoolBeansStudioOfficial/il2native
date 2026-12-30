using System.Diagnostics;
using System.Runtime.CompilerServices;
using Canopy;
using Canopy.Cuda;
using Canopy.Examples;
using Canopy.Examples.Calls;
using Canopy.Examples.Coverage;
using Canopy.WebGpu;
using CanopyTests;

// Section 9 of CANOPY.md: limits and gains, recorded. Times reachability and ownership over Roslyn's call graph, from giving the inputs
// to having the outputs, solved and unsolved, and every answer is compared with the one found one step at a time. Cards run everything
// twice: with an empty folder of translated kernels, and with the folder the first pass filled. On CUDA the warm runs are also paired
// with and without the report. Everything that is printed goes into results/<machine>.txt beside this file.
// The first runs of a pipeline in a process are mostly the JIT's, so the first is reported by itself and not with those after it.
//   dotnet run -c Release --project tests/Canopy.Timing [the number of warm runs] [cpu, cards, cuda or parallel] [the number of copies of the graph] [commit=what is measured]
// "choose" measures the numbers that decide how steps are put into kernels and records them, see Choosing.cs.
if (args is ["choose", ..])
{
    Choosing.Choose();
    return;
}

var warm = args.Length > 0 && int.TryParse(args[0], out var asked) ? asked : 9;
var copies = args.Length > 2 && int.TryParse(args[2], out var times_) ? times_ : 1;

// Otherwise the driver keeps kernels too, and a first run is not what it says.
Environment.SetEnvironmentVariable("CUDA_CACHE_DISABLE", "1");
var results = Directory.CreateDirectory(Path.Combine(Folder(), "results")).FullName;
using var file = new StreamWriter(Path.Combine(results, $"{Environment.MachineName}.txt")) { AutoFlush = true };
Console.SetOut(new Both(Console.Out, file));
var commit = args.FirstOrDefault(a => a.StartsWith("commit="))?[7..] ?? Commit();
Console.WriteLine($"{DateTime.UtcNow:u}  {Environment.MachineName}, {Environment.ProcessorCount} threads, commit {commit}, {warm} warm runs, {copies} copies of the graph");
var graph = new CallGraphRuns();
Console.WriteLine(graph.Size);
var (reachable, inRounds, byTree, byGroup) = (graph.Reachable(copies), graph.InRounds(copies), graph.ByTree(copies), graph.ByGroup(copies));
var chain = CallGraphRuns.Chain(1_000_000);
// Ten million operations with their results are more than a graphics card gives a run unasked.
const long Large = 1L << 30;
var (encoded, places) = Encoding(10_000_000);
int[] reached = [], owned = [];
Simple("reachability", () => reached = Copied(graph.Reach().Reached, graph.Methods));
Simple("ownership", () => owned = Copied(graph.Own(), graph.Parameters));
var cases = new List<Action<Device, int, bool>>();
var ready = new Dictionary<string, Func<double>>();
foreach (var unsolved in (bool[])[false, true])
{
    var way = unsolved ? "unsolved" : "solved";
    Case($"reachability {way}", unsolved, 0, (d, o) => Reachable.Run(reachable, d, o), (d, o, past) => Reachable.Estimate(reachable, d, past, o), o => o.Reached.Select(r => r.Method.Index), () => reached);
    Case($"ownership in rounds {way}", unsolved, 0, (d, o) => OwnedInRounds.Run(inRounds, d, o), (d, o, past) => OwnedInRounds.Estimate(inRounds, d, past, o), o => o.Owned.Select(r => r.Parameter.Index), () => owned);
    Case($"ownership by tree {way}", unsolved, 0, (d, o) => OwnedByTree.Run(byTree, d, o), (d, o, past) => OwnedByTree.Estimate(byTree, d, past, o), o => o.Owned.Select(r => r.Parameter.Index), () => owned);
    Case($"ownership by group {way}", unsolved, 0, (d, o) => OwnedByGroup.Run(byGroup, d, o), (d, o, past) => OwnedByGroup.Estimate(byGroup, d, past, o), o => o.Owned.Select(r => r.Parameter.Index), () => owned);
    Case($"one chain of 1M {way}", unsolved, 0, (d, o) => OwnedByTree.Run(chain, d, o), (d, o, past) => OwnedByTree.Estimate(chain, d, past, o), o => o.Owned.Select(r => r.Parameter.Index), () => Enumerable.Range(0, 1_000_000).ToArray());
    Case($"10M ops {way}", unsolved, Large, (d, o) => Encoded.Run(encoded, d, o), (d, o, past) => Encoded.Estimate(encoded, d, past, o), o => o.EncodedAt.Select(e => (int)e.Offset), () => places);
}

if (!args.Contains("cards") && !args.Contains("cuda"))
    foreach (var device in (Device[])[.. args.Contains("parallel") ? (Device[])[] : [Device.Scalar], Device.SingleCore, Device.Cores])
        On(device, device == Device.Scalar ? 1 : warm, false, "");
if (args.Contains("cpu")) return;
var kernels = Directory.CreateTempSubdirectory("canopy-timing").FullName;
try
{
    foreach (var cache in (string[])["empty", "filled"])
    {
        using var cuda = CudaDriver.Open(cache: kernels);
        using var library = args.Contains("cuda") ? null : WebGpuLibrary.Open(Devices.LibraryPath, cache: kernels);
        foreach (var device in (Device[])[.. library?.Devices ?? [], .. cuda.Devices])
            On(device, cache == "empty" ? 0 : warm, cache == "filled" && cuda.Devices.Contains(device), $", {cache} cache");
    }
}
finally
{
    Directory.Delete(kernels, recursive: true);
}

return;

void On(Device device, int runs, bool isPaired, string note)
{
    Console.WriteLine($"\n{device.Name}{note}");
    Begin(device);
    ready.Clear();
    foreach (var one in cases) one(device, runs, isPaired);
    if (runs > 1) InTurn(runs);
}

// Solving never makes a program slower. A card gets faster while it works, so whichever form comes second looks better: they take turns, and who begins
// takes turns too.
void InTurn(int runs)
{
    const string Solved = " solved", Unsolved = " unsolved";
    Console.WriteLine("  solved and unsolved in turn, least and middle:");
    foreach (var (name, solved) in ready.Where(r => r.Key.EndsWith(Solved, StringComparison.Ordinal)))
    {
        var program = name[..^Solved.Length];
        if (!ready.TryGetValue(program + Unsolved, out var unsolved)) continue;
        var (one, other) = (new List<double>(), new List<double>());
        for (var i = 0; i < 2 * Math.Max(runs, 9); i++)
        {
            if (i % 2 == 0) one.Add(solved());
            other.Add(unsolved());
            if (i % 2 != 0) one.Add(solved());
        }

        // The least of many times differs by a few percent even where both forms are the same code, so the middle one has to say the same.
        one.Sort();
        other.Sort();
        var (middle, otherMiddle) = (one[one.Count / 2], other[other.Count / 2]);
        Console.WriteLine($"    {program,-26} {one[0],8:N2} and {other[0],8:N2} ms, {middle,8:N2} and {otherMiddle,8:N2} ms{(one[0] > 1.02 * other[0] || middle > 1.02 * otherMiddle ? "   SOLVED IS SLOWER" : "")}");
    }
}

// Starting a driver, and the runtime's first use of what every run needs, are no part of the first case's first run. So a pipeline that is not timed goes ahead.
void Begin(Device device)
{
    var start = Stopwatch.GetTimestamp();
    var ring = new Collapsed.Input();
    var nodes = ring.Node.AddRange([.. Enumerable.Range(0, 100).Select(i => new Node(null, Kind.Leaf, i, Canopy.Range<byte>.Empty))]);
    ring.Link.AddRange([.. Enumerable.Range(0, 100).Select(i => new Link(nodes[i], nodes[(i + 1) % 100], true))]);
    foreach (var unsolved in (bool[])[false, true])
    {
        RunResult<Collapsed.Output> result;
        var tries = 0;
        var options = new RunOptions { Unsolved = unsolved };
        do
        {
            (result, tries) = (Collapsed.Run(ring, device, options), tries + 1);
            options = result.Next ?? options;
        }
        while (result.Status is RunStatus.NeedsMoreRounds or RunStatus.NeedsMoreRoom && tries < 20);
    }

    Console.WriteLine($"  {"starting the device",-30}       {Stopwatch.GetElapsedTime(start).TotalMilliseconds,8:N1} ms");
}

void Case<O>(string name, bool unsolved, long memory, Func<Device, RunOptions, RunResult<O>> run, Func<Device, RunOptions, IEnumerable<RunResult<O>>?, Estimate> estimate, Func<O, IEnumerable<int>> answer, Func<int[]> expected) where O : class
{
    var options = new RunOptions { Unsolved = unsolved, Memory = memory == 0 ? null : memory };
    cases.Add((device, runs, isPaired) =>
    {
        // The scalar run has one form only: the rules as they are written.
        if (unsolved && device == Device.Scalar) return;
        Time(name, device, options, run, estimate, runs, isPaired, answer, expected());
    });
}

// The answer for every copy of the graph.
int[] Copied(int[] rows, int size) => [.. Enumerable.Range(0, copies).SelectMany(i => rows.Select(r => i * size + r))];

static string Folder([CallerFilePath] string path = "") => Path.GetDirectoryName(path)!;

static string Commit()
{
    try
    {
        using var git = Process.Start(new ProcessStartInfo("git", "describe --always --dirty") { RedirectStandardOutput = true, RedirectStandardError = true, WorkingDirectory = Folder() })!;
        var said = git.StandardOutput.ReadToEnd().Trim();
        git.WaitForExit();
        return git.ExitCode == 0 ? said : "unknown";
    }
    catch (System.ComponentModel.Win32Exception)
    {
        return "unknown";
    }
}

// Operations in bodies, and where each goes.
(Encoded.Input, int[]) Encoding(int size)
{
    var random = new Random(1);
    var input = new Encoded.Input();
    var kinds = new OpKind[size];
    for (var i = 0; i < size; i++) kinds[i] = random.Next(20) switch { 0 => OpKind.EnterTry, 1 => OpKind.LeaveTry, _ => OpKind.Other };
    var (at, places) = (0, new int[size]);
    for (var i = 0; i < size;)
    {
        var count = Math.Min(random.Next(100), size - i);
        input.Method.Add(new(default, input.Op.AddRange([.. kinds.AsSpan(i, count).ToArray().Select(k => new Op(k))])));
        var isInside = false;
        for (var end = i + count; i < end; i++)
        {
            (places[i], at) = (at, at + (isInside ? 3 : 1));
            isInside = kinds[i] == OpKind.EnterTry || (isInside && kinds[i] != OpKind.LeaveTry);
        }
    }

    return (input, places);
}

void Simple(string name, Action run)
{
    var start = Stopwatch.GetTimestamp();
    run();
    Console.WriteLine($"  {name,-20} one step at a time {Stopwatch.GetElapsedTime(start).TotalMilliseconds,8:N1} ms");
}

// The first run also prepares the kernels, and learns how many rounds and how much memory there must be.
void Time<O>(string name, Device device, RunOptions options, Func<Device, RunOptions, RunResult<O>> run, Func<Device, RunOptions, IEnumerable<RunResult<O>>?, Estimate> estimate, int runs, bool isPaired, Func<O, IEnumerable<int>> answer, IEnumerable<int> expected) where O : class
{
    var before = estimate(device, options, null).Time.TotalMilliseconds;
    var start = Stopwatch.GetTimestamp();
    RunResult<O> result;
    var (tries, preparing) = (0, 0.0);
    do
    {
        (result, tries) = (run(device, options), tries + 1);
        preparing += result.Preparation.TotalMilliseconds;
        options = result.Next ?? options;
    }
    while (result.Status is RunStatus.NeedsMoreRounds or RunStatus.NeedsMoreRoom && tries < 20);

    if (result.Status != RunStatus.Done)
    {
        Console.WriteLine($"  {name,-30} {result.Status}: {result.Problem}");
        return;
    }

    var first = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
    var line = $"  {name,-30} first {first,8:N1} ms in {tries} run{(tries == 1 ? " " : "s")}, {preparing,8:N1} ms preparing";
    var right = answer(result.Output!).SequenceEqual(expected);
    if (runs > 0)
    {
        var times = new double[runs];
        for (var i = 0; i < runs; i++) times[i] = Once(options);
        Array.Sort(times);
        line += $"   then {times[runs / 2],8:N1} ms ({times[0]:N1} to {times[^1]:N1})   {result.MemoryNeeded >> 20} MB   expected {before:N1} ms, and {estimate(device, options, [result]).Time.TotalMilliseconds:N1} after one run";
    }

    Console.WriteLine(line + (right ? "" : "   WRONG ANSWER"));
    ready[name] = () => Once(options);

    // Section 6 of CANOPY.md: the report costs nothing when unused. Turns are taken alternately, so that the machine treats both alike.
    if (!isPaired) return;
    var (without, with) = (double.MaxValue, double.MaxValue);
    for (var i = 0; i < Math.Max(runs, 9); i++) (without, with) = (Math.Min(without, Once(options)), Math.Min(with, Once(options with { TimeRules = true })));
    Console.WriteLine($"  {"",-30} least without the report {without:N2} ms, with it {with:N2} ms");

    double Once(RunOptions asked)
    {
        var from = Stopwatch.GetTimestamp();
        var again = run(device, asked);
        var time = Stopwatch.GetElapsedTime(from).TotalMilliseconds;
        return again.Status == RunStatus.Done ? time : throw new InvalidOperationException(again.Problem);
    }
}

/// <summary>Writes to two places.</summary>
sealed class Both(TextWriter first, TextWriter second) : TextWriter
{
    public override System.Text.Encoding Encoding => first.Encoding;

    public override void Write(char value)
    {
        first.Write(value);
        second.Write(value);
    }
}
