using System.Runtime.InteropServices;

namespace Canopy.WebGpu;

/// <summary>
/// An implementation of <c>webgpu.h</c>, such as Dawn, and the graphics cards it can use. The host says where the
/// library is, because Canopy does not search the machine.
/// </summary>
public sealed class WebGpuLibrary : IDisposable
{
    readonly Native native;
    readonly nint instance;
    readonly List<GpuDevice> devices = [];

    unsafe WebGpuLibrary(string path, bool isChecked, string? cache)
    {
        IsChecked = isChecked;
        Cache = cache is null ? null : new(cache);
        native = new(path);
        var timedWait = 1;
        var limits = new Native.InstanceLimits { TimedWaitAnyMaxCount = 64 };
        var description = new Native.InstanceDescriptor { FeatureCount = 1, Features = &timedWait, Limits = &limits };
        instance = native.CreateInstance(&description);
        if (instance == 0) throw new InvalidOperationException($"{path} could not start WebGPU.");

        const int LowPower = 1, HighPerformance = 2, Vulkan = 6, Software = 3;
        var known = new HashSet<(uint, uint)>();
        foreach (var preference in (int[])[HighPerformance, LowPower])
        {
            var choice = new AdapterChoice(preference, OperatingSystem.IsWindows() ? Vulkan : 0);
            var adapter = RequestAdapter(choice);
            if (adapter == 0) continue;
            var info = new Native.AdapterInfo();
            native.AdapterGetInfo(adapter, &info);
            if (info.AdapterType != Software && known.Add((info.VendorId, info.DeviceId)))
                devices.Add(new(this, native, choice, info.Device.ToString(), info.VendorId));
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
        return new(path, isChecked, cache);
    }

    internal bool IsChecked { get; }

    internal KernelCache? Cache { get; }

    /// <summary>The graphics cards, the fastest first.</summary>
    public IReadOnlyList<Device> Devices => devices;

    internal unsafe nint RequestAdapter(AdapterChoice choice)
    {
        const int Core = 2;
        var options = new Native.RequestAdapterOptions { FeatureLevel = Core, PowerPreference = choice.PowerPreference, BackendType = choice.Backend };
        var completions = new Native.Completion[1];
        var handle = GCHandle.Alloc(completions);
        try
        {
            Wait(native.InstanceRequestAdapter(instance, &options, Native.Gives(handle, 0)));
        }
        finally
        {
            handle.Free();
        }

        return completions[0].Status == Native.Success ? completions[0].Handle : 0;
    }

    internal unsafe void Wait(ulong future)
    {
        var info = new Native.FutureWaitInfo { Future = future };
        if (native.InstanceWaitAny(instance, 1, &info, ulong.MaxValue) != Native.Success || info.Completed == 0)
            throw new InvalidOperationException("WebGPU could not wait for its device.");
    }

    public unsafe void Dispose()
    {
        foreach (var device in devices) device.Dispose();
        native.InstanceRelease(instance);
        native.Dispose();
        Cache?.Dispose();
    }
}
