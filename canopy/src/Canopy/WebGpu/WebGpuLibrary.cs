using Canopy.Parallel;
using System.Runtime.InteropServices;

namespace Canopy.WebGpu;

/// <summary>
/// An implementation of <c>webgpu.h</c>, such as Dawn, and the graphics cards it can use. The host says where the
/// library is, because Canopy does not search the machine. A host ships the library with itself, so that its users need
/// nothing: <c>webgpu_dawn.dll</c> on Windows, <c>libwebgpu_dawn.so</c> on Linux, which <c>tools/dawn</c> makes from Dawn's
/// releases. The driver of the graphics card is all that must be on the machine. In a browser there is no library, and
/// <see cref="WebGpuBrowser"/> is used instead.
/// </summary>
public sealed class WebGpuLibrary : IDisposable
{
    readonly Native native;
    readonly nint instance;
    readonly List<GpuDevice> devices = [];

    /// <summary>Whether the library can wait until an answer is there.</summary>
    readonly bool waitsInPlace;

    /// <summary>What callbacks are given that may still come.</summary>
    readonly List<GCHandle> pending = [];

    unsafe WebGpuLibrary(string path, bool isChecked, string? cache, bool isTimedWait)
    {
        IsChecked = isChecked;
        Cache = cache is null ? null : new(cache);
        native = new(path);
        // Waiting with a limit of time is not in every library. Without it, this asks again and again whether the answer is there.
        var timedWait = 1;
        var limits = new Native.InstanceLimits { TimedWaitAnyMaxCount = 64 };
        var description = new Native.InstanceDescriptor { FeatureCount = 1, Features = &timedWait, Limits = &limits };
        if (isTimedWait) instance = native.CreateInstance(&description);
        waitsInPlace = instance != 0;
        if (instance == 0)
        {
            var plain = new Native.InstanceDescriptor();
            instance = native.CreateInstance(&plain);
        }

        if (instance == 0) throw new InvalidOperationException($"{path} could not start WebGPU.");

        const int LowPower = 1, HighPerformance = 2, Vulkan = 6, Discrete = 1, Software = 3;
        var known = new HashSet<(uint, uint)>();
        foreach (var preference in (int[])[HighPerformance, LowPower])
        {
            var choice = new AdapterChoice(preference, OperatingSystem.IsWindows() ? Vulkan : 0);
            var adapter = RequestAdapter(choice);
            if (adapter == 0) continue;
            var info = new Native.AdapterInfo();
            native.AdapterGetInfo(adapter, &info);
            if (info.AdapterType != Software && known.Add((info.VendorId, info.DeviceId)))
                devices.Add(new(info.Device.ToString(), info.VendorId, info.AdapterType == Discrete, () => new(new NativeGpu(this, native, choice)), blocks: true));
            native.AdapterInfoFreeMembers(info);
            native.AdapterRelease(adapter);
        }
    }

    /// <summary>How an adapter is asked for. A device that was lost needs a new one.</summary>
    internal sealed record AdapterChoice(int PowerPreference, int Backend);

    /// <param name="path">The full path of the library.</param>
    /// <param name="isChecked">
    /// Whether the library checks every command that Canopy gives it. That finds faults in Canopy, and takes up to a third of
    /// a run, because each amount of work that is known only on the card needs one more kernel. What kernels do to memory is
    /// always checked.
    /// </param>
    /// <param name="cache">
    /// A folder for what the library makes of kernels, so that they need not be made again at the next start. Without one nothing is
    /// kept. Whoever can write to it decides what the card runs. It only grows, and may be deleted while no library uses it.
    /// </param>
    public static WebGpuLibrary Open(string path, bool isChecked = false, string? cache = null)
    {
        ArgumentNullException.ThrowIfNull(path);
        return new(path, isChecked, cache, isTimedWait: true);
    }

    /// <summary>For tests: as a library that cannot wait with a limit of time.</summary>
    internal static WebGpuLibrary OpenWithoutTimedWait(string path) => new(path, isChecked: false, cache: null, isTimedWait: false);

    internal bool IsChecked { get; }

    internal KernelCache? Cache { get; }

    /// <summary>The graphics cards, the fastest first.</summary>
    public IReadOnlyList<Device> Devices => devices;

    internal unsafe nint RequestAdapter(AdapterChoice choice)
    {
        const int Core = 2;
        var options = new Native.RequestAdapterOptions { FeatureLevel = Core, PowerPreference = choice.PowerPreference, BackendType = choice.Backend };
        var asked = &options;
        var completion = Complete(1, handle => Wait(native.InstanceRequestAdapter(instance, asked, Native.Gives(handle, 0))))[0];
        return completion.Status == Native.Success ? completion.Handle : 0;
    }

    /// <summary>Asks for something, waits for it, and says what callbacks were given.</summary>
    internal Native.Completion[] Complete(int count, Action<GCHandle> start)
    {
        var completions = new Native.Completion[count];
        var handle = GCHandle.Alloc(completions);
        try
        {
            start(handle);
        }
        catch
        {
            FreeLater(handle);
            throw;
        }

        handle.Free();
        return completions;
    }

    /// <summary>
    /// Keeps something that a callback is given until none can come any more. If waiting fails, the library still calls back, at the latest
    /// when it ends.
    /// </summary>
    internal void FreeLater(GCHandle handle)
    {
        lock (pending) pending.Add(handle);
    }

    /// <summary>
    /// For tests: what WebGPU may add to its core, which is used where the card has it and never required. Set it before the first run.
    /// </summary>
    internal (bool Subgroups, bool Timestamps, bool Threads) Features { get; set; } = (true, true, true);

    /// <summary>Is called before each wait, so that a test can let one fail.</summary>
    internal Action? BeforeWait { get; set; }

    /// <summary>For tests: every wait ends as that for a device that is gone.</summary>
    internal bool FailsWaits { get; set; }

    internal unsafe void Wait(ulong future)
    {
        BeforeWait?.Invoke();
        var info = new Native.FutureWaitInfo { Future = future };
        var status = FailsWaits ? Native.TimedOut : native.InstanceWaitAny(instance, 1, &info, waitsInPlace ? ulong.MaxValue : 0);
        for (var spin = new SpinWait(); !waitsInPlace && !FailsWaits && (status == Native.TimedOut || (status == Native.Success && info.Completed == 0)); spin.SpinOnce())
            status = native.InstanceWaitAny(instance, 1, &info, 0);
        if (status != Native.Success || info.Completed == 0) throw new DeviceLostException($"WebGPU could not wait for its device (status {status}).");
    }

    public unsafe void Dispose()
    {
        foreach (var device in devices) device.Dispose();
        native.InstanceRelease(instance);
        foreach (var handle in pending) handle.Free();
        native.Dispose();
        Cache?.Dispose();
    }
}
