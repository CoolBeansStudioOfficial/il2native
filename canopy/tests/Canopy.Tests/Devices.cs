using System.Reflection;
using Canopy;
using Canopy.Cpu;
using Canopy.Cuda;
using Canopy.WebGpu;

namespace CanopyTests;

/// <summary>The parallel devices that every program is compared on.</summary>
static class Devices
{
    /// <summary>Processor cores that are given one or a few rows at a time, so that small tables are divided too.</summary>
    static readonly Device FineGrained = new CpuDevice(new(4, Grain: 3));

    /// <summary>
    /// Whether graphics cards take part. Preparing their kernels takes most of the time, so work on the language or the
    /// CPU back end leaves them out: set CANOPY_CARDS to "no", or to "cuda" for that alone, and add --filter "Needs!=Cards" to dotnet test.
    /// </summary>
    static readonly bool HasCards = Environment.GetEnvironmentVariable("CANOPY_CARDS") != "no";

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
            using var cuda = own = OpenCuda();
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

        // Few rounds make small programs fast, and let some of them need more.
        foreach (var gpu in library.Devices.Cast<GpuDevice>()) gpu.FirstRounds = 6;
        return library;
    }

    static string Find()
    {
        var path = typeof(Devices).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>().Single(a => a.Key == "WebGpu").Value!;
        return File.Exists(path) ? path : throw new FileNotFoundException($"{path} is missing. Run tools/dawn/get-dawn.ps1 once to make it.");
    }

    public static IReadOnlyList<Device> Gpus => Found(Library.Value);

    static IReadOnlyList<Device> Found(WebGpuLibrary library) =>
        library.Devices is { Count: > 0 } found ? found : throw new InvalidOperationException("WebGPU found no graphics card.");

    public static IEnumerable<Device> Parallel => On(HasCards ? Library.Value : null);

    /// <summary>The same devices, with the cards as this library opened them, if they take part.</summary>
    public static IEnumerable<Device> On(WebGpuLibrary? library) =>
        [Device.SingleCore, FineGrained, .. library is null || Environment.GetEnvironmentVariable("CANOPY_CARDS") == "cuda" ? [] : Found(library), .. library is not null ? (own ?? Cuda.Value).Devices : []];

    /// <summary>NVIDIA's cards through their own driver, if there are any.</summary>
    static readonly Lazy<CudaDriver> Cuda = new(OpenCuda);

    static CudaDriver OpenCuda()
    {
        var driver = CudaDriver.Open();
        foreach (var card in driver.Devices.Cast<CudaDevice>()) card.FirstRounds = 6;
        return driver;
    }
}
