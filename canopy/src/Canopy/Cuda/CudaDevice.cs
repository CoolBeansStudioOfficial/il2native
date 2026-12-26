using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Canopy.Parallel;

namespace Canopy.Cuda;

/// <summary>NVIDIA's cards, used through the driver that every computer with such a card has.</summary>
public sealed class CudaDriver : IDisposable
{
    readonly List<CudaDevice> devices = [];

    CudaDriver()
    {
    }

    /// <summary>The cards that can run Canopy, or none if this computer has no such driver or only an old one.</summary>
    /// <param name="isChecked">
    /// Whether kernels look at each address before they use it, and a run fails with the place in the kernel where one is wrong. That is slow,
    /// and only for finding faults in Canopy.
    /// </param>
    /// <param name="cache">
    /// A folder for what the driver makes of kernels, so that they need not be made again at the next start. Without one nothing is
    /// kept. Whoever can write to it decides what the card runs. It only grows, and may be deleted while no driver is open.
    /// </param>
    public static unsafe CudaDriver Open(bool isChecked = false, string? cache = null)
    {
        const int VoltaMajor = 7, Major = 75;
        var result = new CudaDriver();
        if (cache is not null) Directory.CreateDirectory(cache);
        if (!NativeLibrary.TryLoad("nvcuda", out var library) && !NativeLibrary.TryLoad("libcuda.so.1", out library)) return result;
        int count, major;
        if (!NativeLibrary.TryGetExport(library, Driver.LoopEntry, out _) || Driver.Init(0) != 0 || Driver.DeviceGetCount(&count) != 0) return result;
        var name = stackalloc byte[256];
        for (var i = 0; i < count; i++)
        {
            int device;
            if (Driver.DeviceGet(&device, i) == 0 && Driver.DeviceGetAttribute(&major, Major, device) == 0 && major >= VoltaMajor && Driver.DeviceGetName(name, 256, device) == 0)
                result.devices.Add(new(device, Marshal.PtrToStringUTF8((nint)name)! + " (CUDA)", isChecked, cache));
        }

        return result;
    }

    public IReadOnlyList<Device> Devices => devices;

    public void Dispose()
    {
        foreach (var device in devices) device.Dispose();
    }
}

/// <summary>One of NVIDIA's cards. Runs on it take turns.</summary>
sealed class CudaDevice(int number, string name, bool isChecked, string? cache) : Device, IDisposable
{
    readonly Lock turn = new();
    CudaSession? session;

    public override string Name => name;

    /// <summary>From how many rows on it goes which way. Set them before a run.</summary>
    internal CudaBounds Bounds { get; set; } = CudaBounds.Usual;

    internal ulong LongestKernel
    {
        get => Bounds.LongestKernel;
        set => Bounds = Bounds with { LongestKernel = value };
    }

    internal override bool RunsSolutions => true;

    internal override Backend Backend => Backend.Cuda;

    internal override bool Has(ParallelProgram program) => program.CudaSchedule.Commands is not [Unsupported];

    /// <summary>For tests: the sum of what the last run noted as times of rules.</summary>
    internal ulong Noted => session?.Noted ?? 0;

    /// <summary>For tests: what the card has, as if it had no more.</summary>
    internal ulong MostBytes { get; set; } = ulong.MaxValue;

    /// <summary>For tests: what the heap holds when a run begins.</summary>
    internal HeapLeft Left { get; set; }

    /// <summary>For tests: called while the card's kernels are being prepared.</summary>
    internal Action? WhilePreparing { get; set; }

    /// <summary>What the card's own kernels take to prepare, and what each character of a program's takes, as measured on one computer.</summary>
    const double SecondsToOpen = 0.9, SecondsPerCharacter = 1.2e-6;

    /// <summary>Which programs are prepared. Read without waiting for a turn.</summary>
    readonly ConcurrentDictionary<ParallelProgram, bool> ready = new();

    internal override TimeSpan ExpectedPreparation(ParallelProgram program) =>
        ready.ContainsKey(program) ? default : TimeSpan.FromSeconds((ready.IsEmpty ? SecondsToOpen : 0) + program.Cuda.Sum(k => (long)k.Length) * SecondsPerCharacter);

    internal override TimeSpan Prepare(ParallelProgram program)
    {
        lock (turn)
        {
            WhilePreparing?.Invoke();
            var start = Stopwatch.GetTimestamp();
            session ??= new(number, isChecked, cache);
            if (given is not null) session.Take(given);
            given = null;
            session.Translated(program);
            ready[program] = true;
            return Stopwatch.GetElapsedTime(start);
        }
    }

    /// <summary>How often the last run gave work to the card, and how often it waited for the card.</summary>
    internal int Submissions { get; private set; }

    internal int Waits { get; private set; }

    /// <summary>The bytes of the card that the last run asked for its tables.</summary>
    internal ulong Asked { get; private set; }

    /// <summary>The session that was given up last, until the next one has taken over what it learned.</summary>
    CudaSession? given;

    /// <summary>The fewest bytes of memory that the card has refused: sessions come and go, this stays.</summary>
    ulong refused = ulong.MaxValue;
    int refusals;

    /// <summary>For tests: called after a run is launched, before its end is waited for.</summary>
    internal Action? AfterSubmit { get; set; }

    /// <summary>For tests: takes the card away.</summary>
    internal void Lose() => session!.Destroy();

    internal override DeviceResult Run(ParallelProgram program, InputColumns input, RunOptions options)
    {
        lock (turn)
        {
            try
            {
                var opened = TimeSpan.Zero;
                if (session is null)
                {
                    var start = Stopwatch.GetTimestamp();
                    session ??= new(number, isChecked, cache);
                    if (given is not null) session.Take(given);
                    given = null;
                    opened = Stopwatch.GetElapsedTime(start);
                }
                session.Preparing = default;
                (session.MostBytes, session.Left, session.Refused, session.Refusing) = (MostBytes, Left, refused, refusals);
                var result = session.Run(program, input, options, Bounds, AfterSubmit);

                // Whoever else had the memory may be gone by the next time, so a refusal counts only until a run is done.
                // So does a search that ended: the card is said to be beyond for that run, and the next one looks again.
                if (result.Status == RunStatus.Done || session.SearchEnded) (refused, refusals) = (ulong.MaxValue, 0);
                Asked = session.Asked;
                ready[program] = true;
                (Submissions, Waits) = (session.Submissions, session.Waits);
                return result with { Preparation = opened + session.Preparing };
            }
            catch (DeviceLostException lost)
            {
                var asked = (long)(session?.Asked ?? 0);
                if (lost.IsOutOfMemory && asked > 0) (refused, refusals) = (Math.Min(refused, (ulong)asked), refusals + 1);
                session?.Dispose();
                (given, session) = (session, null);
                ready.Clear();

                // Section 4.1 of CANOPY.md: memory that ran out is a run that needs more room, whoever has the rest.
                return lost.IsOutOfMemory
                    ? new(RunStatus.NeedsMoreRoom, $"The card had no memory left for the {asked} bytes asked for.", asked, [])
                    : new(RunStatus.DeviceLost, lost.Message, 0, []);
            }
        }
    }

    public void Dispose()
    {
        lock (turn) session?.Dispose();
        session = null;
    }
}
