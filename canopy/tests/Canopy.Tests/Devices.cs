using System.Collections.Concurrent;
using System.Reflection;
using Canopy;
using Canopy.Cpu;
using Canopy.Cuda;
using Canopy.Reference;
using Canopy.WebGpu;

namespace CanopyTests;

/// <summary>The parallel devices that every program is compared on.</summary>
static class Devices
{
    /// <summary>Processor cores that are given one or a few rows at a time, so that small tables are divided too.</summary>
    static readonly Device FineGrained = new CpuDevice(new(4, Grain: 3));

    /// <summary>
    /// The same programs with nothing but "apply to every row", "total" and "running total", in another order of rows each time.
    /// </summary>
    public static IReadOnlyList<Device> References { get; } = [new ReferenceDevice(seed: 1), new ReferenceDevice(seed: 2, isSolved: false)];

    /// <summary>
    /// Whether graphics cards take part. Preparing their kernels takes most of the time, so work on the language or the
    /// CPU back end leaves them out: set CANOPY_CARDS to "no", or to "cuda" for that alone, and add --filter "Needs!=Cards" to dotnet test.
    /// </summary>
    static readonly bool HasCards = Environment.GetEnvironmentVariable("CANOPY_CARDS") != "no";

    /// <summary>Whether CUDA's kernels look at each address before they use it, which finds faults but is slow. Set CANOPY_CHECKED to "yes".</summary>
    static readonly bool IsChecked = Environment.GetEnvironmentVariable("CANOPY_CHECKED") == "yes";

    /// <summary>
    /// Section 7: work sizes and schedules do not change what comes out. Sets the cards, before their first run, to ways of working that a seed
    /// chooses, and gives a processor that divides its work by the seed too.
    /// </summary>
    public static Device Varied(WebGpuLibrary? library, int seed)
    {
        var random = new Random(seed);
        if (library is not null)
        {
            library.Features = (random.Next(3) > 0, random.Next(4) > 0, random.Next(4) > 0);
            foreach (var card in library.Devices.Cast<GpuDevice>())
            {
                card.FirstRounds = random.Next(1, 40);
                card.DigitsFrom = random.Next(2) == 0 ? 0 : card.DigitsFrom;
                card.WindowBits = random.Next(2) == 0 ? GpuBounds.NarrowWindow : card.WindowBits;

                // No run may depend on what the heap holds when it begins. Which it is is chosen apart, so that what else a seed chooses stays.
                card.Left = (HeapLeft)new Random(~seed).Next(4);
            }

            foreach (var card in (own ?? Cuda.Value).Devices.Cast<CudaDevice>()) card.Left = (HeapLeft)new Random(~seed).Next(4);

            foreach (var card in (own ?? Cuda.Value).Devices.Cast<CudaDevice>()) card.LongestKernel = random.Next(3) == 0 ? 1_000_000UL : card.LongestKernel;
        }

        return new CpuDevice(new(1 + random.Next(7), Grain: 1 + random.Next(random.Next(2) == 0 ? 8 : 5000)));
    }

    /// <summary>
    /// The devices for one random program: each with bounds of its own, from which on it goes another way, so that small tables go every
    /// way. The seed chooses for each whether all are the usual ones, all the lowest, or each one at random. A program's tables are too small
    /// for most of the usual ones.
    /// </summary>
    /// <returns>The devices, and what a failure on one says of it besides its name.</returns>
    public static (IReadOnlyList<Device> All, Func<Device, string> Told) Chosen(WebGpuLibrary? library, int seed)
    {
        var told = new Dictionary<Device, string>();
        var all = On(library).ToList();
        for (var i = 0; i < all.Count; i++)
        {
            var random = new Random(31 * seed + i);
            var mode = random.Next(3);
            string With<T>(T usual, T chosen) => string.Join(", ", typeof(T).GetProperties().Where(p => !Equals(p.GetValue(usual), p.GetValue(chosen))).Select(p => $"{p.Name} {p.GetValue(chosen)}").DefaultIfEmpty("usual bounds"));
            switch (all[i])
            {
                case CpuDevice:
                    var bounds = mode == 0 ? CpuBounds.Usual : CpuBounds.Chosen(random, mode == 1);
                    var (cores, grain) = i == 0 ? (1, int.MaxValue) : (2 + random.Next(6), mode == 1 ? 1 : 1 + random.Next(random.Next(2) == 0 ? 8 : 5000));
                    all[i] = new CpuDevice(new Workers(cores, grain) { Bounds = bounds });
                    told[all[i]] = $"grain {grain}, {With(CpuBounds.Usual, bounds)}";
                    break;
                case GpuDevice card:
                    var usual = GpuBounds.Usual(card.IsDedicated);
                    if (mode != 0) card.Bounds = GpuBounds.Chosen(random, mode == 1, card.IsDedicated);

                    // A narrow window through which a kernel sees the heap also bounds how large the heap is, so the programs with
                    // many rows keep the usual one.
                    if (seed % 10 == 3) card.WindowBits = GpuBounds.Usual(card.IsDedicated).WindowBits;
                    card.Left = (HeapLeft)new Random(~(31 * seed + i)).Next(4);
                    told[card] = $"{With(usual, card.Bounds)}, heap {card.Left}";
                    break;
                case CudaDevice card:
                    var before = card.Bounds;
                    card.Bounds = mode == 0 ? CudaBounds.Usual : CudaBounds.Chosen(random, mode == 1);
                    card.Left = (HeapLeft)new Random(~(31 * seed + i)).Next(4);
                    told[card] = $"{With(CudaBounds.Usual, card.Bounds)}, heap {card.Left}";
                    break;
            }
        }

        return (all, device => $"{device.Name} ({told.GetValueOrDefault(device, "as it is")})");
    }

    public static string LibraryPath { get; } = Find();

    static readonly Lazy<WebGpuLibrary> Library = new(Open);

    static readonly SemaphoreSlim Turns = new(2);

    /// <summary>
    /// Opens the graphics cards for one program, and closes them after it. A card keeps the kernels and the memory of
    /// every program it has run, so many programs on one opened card, or many opened cards, would fill its memory.
    /// </summary>
    public static void WithOwn(Action<WebGpuLibrary?> run)
    {
        if (!HasCards)
        {
            run(null);
            return;
        }

        Turns.Wait();
        try
        {
            using var library = Open();
            using var cuda = own = CudaDriver.Open(IsChecked);
            run(library);
        }
        finally
        {
            own = null;
            Turns.Release();
        }
    }

    [ThreadStatic]
    static CudaDriver? own;

    static WebGpuLibrary Open()
    {
        var library = WebGpuLibrary.Open(LibraryPath, isChecked: true);

        // Few rounds make small programs fast, and let some of them need more. Totals are found in one pass also on short inputs.
        foreach (var gpu in library.Devices.Cast<GpuDevice>()) (gpu.FirstRounds, gpu.AtOnceFrom, gpu.SubmissionEnded) = (6, 0, Submitted);
        return library;
    }

    /// <summary>The longest that a submission of the test process took on each card of WebGPU.</summary>
    static readonly ConcurrentDictionary<string, double> Longest = new();

    static void Submitted(string card, double seconds) => Longest.AddOrUpdate(card, seconds, (_, longest) => Math.Max(longest, seconds));

    // A driver gives up on a submission after about 2 s. So that a run that comes near that shows even when all goes well, the
    // process says at its end what the longest one took, in a line of a file beside the tests.
    static Devices() => AppDomain.CurrentDomain.ProcessExit += (_, _) =>
    {
        if (Longest.IsEmpty) return;
        var line = string.Join(", ", Longest.OrderBy(c => c.Key).Select(c => FormattableString.Invariant($"{c.Key} {c.Value:F2} s")));
        File.AppendAllText(
            Path.Combine(AppContext.BaseDirectory, "longest-submissions.txt"),
            FormattableString.Invariant($"{DateTime.Now:yyyy-MM-dd HH:mm:ss} process {Environment.ProcessId}: {line}\n"));
    };

    static string Find()
    {
        var path = typeof(Devices).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>().Single(a => a.Key == "WebGpu").Value!;
        return File.Exists(path) ? path : throw new FileNotFoundException($"{path} is missing. Run tools/dawn/get-dawn.ps1, or get-dawn.sh on Linux, once to make it.");
    }

    public static IReadOnlyList<Device> Gpus => Found(Library.Value);

    static IReadOnlyList<Device> Found(WebGpuLibrary library) =>
        library.Devices is { Count: > 0 } found ? found : throw new InvalidOperationException("WebGPU found no graphics card.");

    public static IEnumerable<Device> Parallel => On(HasCards ? Library.Value : null);

    /// <summary>The same, and the reference if the input has few enough rows for it.</summary>
    public static IEnumerable<Device> For(int rows) => rows > MostForReference ? Parallel : [.. References, .. Parallel];

    /// <summary>The reference goes over rows for each bit that it sorts by.</summary>
    const int MostForReference = 3000;

    /// <summary>The same devices, with the cards as this library opened them, if they take part.</summary>
    public static IEnumerable<Device> On(WebGpuLibrary? library) =>
        [Device.SingleCore, FineGrained, .. library is null || Environment.GetEnvironmentVariable("CANOPY_CARDS") == "cuda" ? [] : Found(library), .. library is not null ? (own ?? Cuda.Value).Devices : []];

    /// <summary>NVIDIA's cards through their own driver, if there are any.</summary>
    static readonly Lazy<CudaDriver> Cuda = new(() => CudaDriver.Open(IsChecked));
}
