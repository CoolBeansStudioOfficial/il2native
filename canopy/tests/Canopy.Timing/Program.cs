using System.Diagnostics;
using Canopy;
using Canopy.Examples;
using Canopy.Examples.Calls;
using Canopy.WebGpu;
using CanopyTests;

// Times reachability and ownership over Roslyn's call graph, from giving the inputs to having the outputs. Every answer is
// compared with the one found one step at a time. The example of CANOPY.md section 3.2 runs solved and unsolved.
//   dotnet run -c Release --project tests/Canopy.Timing [the number of warm runs] [cpu, to leave out scalar and the graphics cards, cards, to have only those, or parallel, to leave out scalar only] [the number of copies of the graph] [out=a file for the results, instead of timing.txt]
// Everything that is printed goes to that file too. Before the runs, what preparing the kernels of each pipeline takes is measured on
// each card, with an empty and with a filled cache.
var warm = args.Length > 0 ? int.Parse(args[0]) : 9;
var copies = args.Length > 2 && !args[2].StartsWith("out=") ? int.Parse(args[2]) : 1;
using var results = new StreamWriter(args.FirstOrDefault(a => a.StartsWith("out="))?[4..] ?? "timing.txt") { AutoFlush = true };
Console.SetOut(new Both(Console.Out, results));
Console.WriteLine($"{DateTime.UtcNow:u}  {Environment.MachineName}, {Environment.ProcessorCount} threads");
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
if (!args.Contains("cpu")) Prepared(args.Contains("cuda"));
using var cuda = args.Contains("cpu") ? null : Canopy.Cuda.CudaDriver.Open();
using var library = args.Contains("cpu") || args.Contains("cuda") ? null : WebGpuLibrary.Open(Devices.LibraryPath);
foreach (var device in (Device[])[.. args.Contains("parallel") || args.Contains("cards") || args.Contains("cuda") || library is null ? (Device[])[] : [Device.Scalar], .. args.Contains("cards") || args.Contains("cuda") ? (Device[])[] : [Device.SingleCore, Device.Cores], .. library?.Devices ?? [], .. cuda?.Devices ?? []])
{
    Console.WriteLine($"\n{device.Name}");
    var runs = device == Device.Scalar ? 1 : warm;
    Time("reachability", () => Reachable.Run(reachable, device), past => Reachable.Estimate(reachable, device, past), runs, o => o.Reached.Select(r => r.Method.Index), reached);
    Time("ownership in rounds", () => OwnedInRounds.Run(inRounds, device), past => OwnedInRounds.Estimate(inRounds, device, past), runs, o => o.Owned.Select(r => r.Parameter.Index), owned);
    Time("ownership by tree", () => OwnedByTree.Run(byTree, device), past => OwnedByTree.Estimate(byTree, device, past), runs, o => o.Owned.Select(r => r.Parameter.Index), owned);
    Time("ownership by group", () => OwnedByGroup.Run(byGroup, device), past => OwnedByGroup.Estimate(byGroup, device, past), runs, o => o.Owned.Select(r => r.Parameter.Index), owned);
    Time("one chain of 1M", () => OwnedByTree.Run(chain, device), past => OwnedByTree.Estimate(chain, device, past), runs, o => o.Owned.Select(r => r.Parameter.Index), Enumerable.Range(0, 1_000_000));
    Time("10M ops unsolved", () => Encoded.Run(encoded, device, new() { Unsolved = true, Memory = Large }), past => Encoded.Estimate(encoded, device, past, new() { Unsolved = true }), Math.Min(runs, 5), o => o.EncodedAt.Select(e => (int)e.Offset), places);
    Time("10M ops solved", () => Encoded.Run(encoded, device, new() { Memory = Large }), past => Encoded.Estimate(encoded, device, past), runs, o => o.EncodedAt.Select(e => (int)e.Offset), places);
}

// What preparing takes, on cards opened anew. The second time they find what the first left in the folder.
void Prepared(bool cudaOnly)
{
    var folder = Directory.CreateTempSubdirectory("canopy-timing").FullName;
    try
    {
        foreach (var cache in (string[])["empty", "filled"])
        {
            using var cuda = Canopy.Cuda.CudaDriver.Open(cache: folder);
            using var library = cudaOnly ? null : WebGpuLibrary.Open(Devices.LibraryPath, cache: folder);
            foreach (var device in (Device[])[.. library?.Devices ?? [], .. cuda.Devices])
            {
                Console.WriteLine($"\n{device.Name}: preparing with an {cache} cache");
                foreach (var (name, prepare) in (ReadOnlySpan<(string, Func<TimeSpan>)>)[
                    ("reachability", () => Reachable.Prepare(device)), ("ownership in rounds", () => OwnedInRounds.Prepare(device)),
                    ("ownership by tree", () => OwnedByTree.Prepare(device)), ("ownership by group", () => OwnedByGroup.Prepare(device)),
                    ("encoding", () => Encoded.Prepare(device))])
                    Console.WriteLine($"  {name,-20} {prepare().TotalMilliseconds,8:N1} ms");
            }
        }
    }
    finally
    {
        Directory.Delete(folder, recursive: true);
    }
}

// The answer for every copy of the graph.
int[] Copied(int[] rows, int size) => [.. Enumerable.Range(0, copies).SelectMany(i => rows.Select(r => i * size + r))];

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
void Time<O>(string name, Func<RunResult<O>> run, Func<IEnumerable<RunResult<O>>?, Estimate> estimate, int runs, Func<O, IEnumerable<int>> answer, IEnumerable<int> expected) where O : class
{
    var start = Stopwatch.GetTimestamp();
    RunResult<O> result;
    var tries = 0;
    var preparing = 0.0;
    do
    {
        (result, tries) = (run(), tries + 1);
        preparing += result.Preparation.TotalMilliseconds;
    }
    while (result.Status is RunStatus.NeedsMoreRounds);

    if (result.Status != RunStatus.Done)
    {
        Console.WriteLine($"  {name,-20} {result.Status}: {result.Problem}");
        return;
    }

    var first = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
    var times = new double[runs];
    var computing = new double[runs];
    for (var i = 0; i < runs; i++)
    {
        start = Stopwatch.GetTimestamp();
        result = run();
        times[i] = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        computing[i] = result.Computation.TotalMilliseconds;
        if (result.Status != RunStatus.Done) throw new InvalidOperationException(result.Problem);
    }

    var isRight = answer(result.Output!).SequenceEqual(expected);
    Array.Sort(times);
    Array.Sort(computing);
    Console.WriteLine(
        $"  {name,-20} first {first,8:N1} ms in {tries} run{(tries == 1 ? " " : "s")}, {preparing:N1} ms preparing   then {times[runs / 2],8:N1} ms ({times[0]:N1} to {times[^1]:N1})   computing {computing[runs / 2],7:N2} ms   "
        + (isRight ? "" : "WRONG ANSWER   ")
        + $"{result.Costs.Max(c => c.Rounds)} rounds, {result.MemoryNeeded >> 20} MB   expected {estimate(null).Time.TotalMilliseconds:N1} ms, and {estimate([result]).Time.TotalMilliseconds:N1} after one run");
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
