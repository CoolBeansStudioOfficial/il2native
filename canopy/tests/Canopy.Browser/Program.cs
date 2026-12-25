using System.Reflection;
using System.Runtime.Versioning;
using Canopy;
using Canopy.Examples.Coverage;
using Canopy.WebGpu;
using CanopyTests;

[assembly: SupportedOSPlatform("browser")]

// Runs the examples, and the random programs that the server has, on each graphics card of the browser, solved and unsolved,
// and compares what comes out with what the server says scalar gives. Everything is told to the server, one line at a time.
using var server = new HttpClient { BaseAddress = new(args[0]) };
var compared = 0;
var expected = new Dictionary<string, string>();
var failures = 0;

Task Say(string line) => server.PostAsync("log", new StringContent(line));

using var browser = await WebGpuBrowser.OpenAsync();
var cards = browser.Devices.Cast<GpuDevice>().ToList();
foreach (var card in cards)
{
    await Say($"card {card.Name}");
    // Few rounds make small programs fast, and let some of them need more.
    card.FirstRounds = 6;
}

// A run that lacks rounds or room says so, and learns from it. Whether there is another one is for whoever asked.
async Task<object> RunAsync(Type pipeline, object input, Device device, RunOptions? options)
{
    for (var short_ = 0; ;)
    {
        var started = pipeline.GetMethod("RunAsync")!.Invoke(null, [input, device, options])!;
        var task = (Task)started.GetType().GetMethod("AsTask")!.Invoke(started, null)!;
        await task;
        var result = task.GetType().GetProperty("Result")!.GetValue(task)!;
        if (Status(result) == RunStatus.NeedsMoreRounds) continue;
        if (Status(result) != RunStatus.NeedsMoreRoom || (bool)result.GetType().GetProperty("IsBeyondDevice")!.GetValue(result)! || ++short_ == 8) return result;
    }
}

static RunStatus Status(object result) => (RunStatus)result.GetType().GetProperty("Status")!.GetValue(result)!;

async Task Check(string what, Type pipeline, object input, IEnumerable<Device> devices)
{
    foreach (var device in devices)
        foreach (var options in (RunOptions?[])[null, new() { Unsolved = true }, new() { Capture = true }])
        {
            var result = await RunAsync(pipeline, input, device, options);
            var actual = Status(result) == RunStatus.Done ? Cases.Written(result) : $"{Status(result)} {result.GetType().GetProperty("Problem")!.GetValue(result)}";
            compared++;
            if (actual == expected[what]) continue;
            failures++;
            var at = expected[what].AsSpan().CommonPrefixLength(actual);
            var whole = expected[what];
            var table = whole.LastIndexOf(';', Math.Max(at - 1, 0)) + 1;
            var row = whole.LastIndexOf("(#", at, StringComparison.Ordinal);
            var line = row < 0 ? "" : whole[row..Math.Min(row + 400, whole.Length)];
            await Say($"FAIL {what} on {device.Name} with {options}: in {whole[table..(whole.IndexOf('=', table) + 1)]} row {line} field {(row < 0 ? 0 : whole[row..at].Count(c => c == ','))}; at {at}, expected {expected[what][at..Math.Min(at + 80, expected[what].Length)]}, got {actual[at..Math.Min(at + 200, actual.Length)]}");
        }
}

void Require(bool holds, string what)
{
    compared++;
    if (holds) return;
    failures++;
    _ = Say($"FAIL {what}");
}

try
{
    var programs = new List<(string, Assembly)>();
    foreach (var line in (await server.GetStringAsync("programs")).Split('\n', StringSplitOptions.RemoveEmptyEntries))
        programs.Add((line, Assembly.Load(await server.GetByteArrayAsync($"program?{line}"))));
    foreach (var line in (await server.GetStringAsync("expected")).Split('\n', StringSplitOptions.RemoveEmptyEntries))
        expected.Add(line[..line.IndexOf('\t')], line[(line.IndexOf('\t') + 1)..]);

    // The processor runs in a browser too, and the rules as written, which have to give .NET's bytes in spite of Mono.
    foreach (var (name, pipeline, input) in Cases.All(programs))
        await Check(name, pipeline, input(), [Device.Scalar, .. cards, Device.SingleCore]);

    // Preparing does not block either, takes time the first time, and leaves less for the run. Cards opened anew have nothing.
    using (var fresh = await WebGpuBrowser.OpenAsync())
        foreach (var card in fresh.Devices)
        {
            var prepared = await Nested.PrepareAsync(card);
            var run = await Nested.RunAsync(Inputs.Shapes(1), card);
            Require(run.Status == RunStatus.Done && prepared > TimeSpan.Zero && run.Preparation < prepared, $"preparing took {prepared}, and then {run.Status} {run.Preparation}");
        }

    // A heap seen through several bindings, memory that the host does not allow, and a card that is lost.
    var graph = Cases.Windows();
    foreach (var card in cards) card.WindowBits = 18;

    await Check("windows", typeof(Collapsed), graph, cards);
    foreach (var card in cards)
    {
        var short_ = await Collapsed.RunAsync(graph, card, new() { Memory = 100 });
        Require(short_.Status == RunStatus.NeedsMoreRoom && short_.Output is null, $"too little memory gave {short_.Status}");
        card.AfterSubmit = card.Lose;
        var lost = await Collapsed.RunAsync(graph, card);
        Require(lost.Status == RunStatus.DeviceLost && lost.Output is null, $"a lost card gave {lost.Status} {lost.Problem}");
        card.AfterSubmit = null;
        var again = await Collapsed.RunAsync(graph, card);
        while (again.Status == RunStatus.NeedsMoreRounds || (again.Status == RunStatus.NeedsMoreRoom && !again.IsBeyondDevice)) again = await Collapsed.RunAsync(graph, card);
        Require(again.Status == RunStatus.Done, $"after the loss: {again.Status} {again.Problem}");
        try
        {
            Collapsed.Run(graph, card);
            Require(false, "a browser was made to wait");
        }
        catch (InvalidOperationException)
        {
            Require(true, "");
        }
    }
}
catch (Exception problem)
{
    failures++;
    await Say($"FAIL {problem}");
}

await Say($"compared {compared}, failed {failures}, cards {cards.Count}");
