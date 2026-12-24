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
    public static unsafe CudaDriver Open(bool isChecked = false)
    {
        const int VoltaMajor = 7, Major = 75;
        var result = new CudaDriver();
        if (!NativeLibrary.TryLoad("nvcuda", out var library) && !NativeLibrary.TryLoad("libcuda.so.1", out library)) return result;
        int count, major;
        if (!NativeLibrary.TryGetExport(library, Driver.LoopEntry, out _) || Driver.Init(0) != 0 || Driver.DeviceGetCount(&count) != 0) return result;
        var name = stackalloc byte[256];
        for (var i = 0; i < count; i++)
        {
            int device;
            if (Driver.DeviceGet(&device, i) == 0 && Driver.DeviceGetAttribute(&major, Major, device) == 0 && major >= VoltaMajor && Driver.DeviceGetName(name, 256, device) == 0)
                result.devices.Add(new(device, Marshal.PtrToStringUTF8((nint)name)! + " (CUDA)", isChecked));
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
sealed class CudaDevice(int number, string name, bool isChecked) : Device, IDisposable
{
    readonly Lock turn = new();
    CudaSession? session;

    public override string Name => name;

    /// <summary>
    /// For how many nanoseconds a kernel goes on that ends only when nothing is left to do. Then another one goes on. An operating system that shows something
    /// with the card stops a kernel that takes two seconds, and does not show anything until it ends.
    /// </summary>
    internal ulong LongestKernel { get; set; } = 200_000_000;

    internal override bool RunsSolutions => true;

    internal override Backend Backend => Backend.Cuda;

    internal override bool Has(ParallelProgram program) => program.CudaSchedule.Commands is not [Unsupported];

    internal override DeviceResult Run(ParallelProgram program, InputColumns input, RunOptions options)
    {
        lock (turn)
        {
            try
            {
                session ??= new(number, isChecked);
                return session.Run(program, input, options, LongestKernel);
            }
            catch (DeviceLostException lost)
            {
                session?.Dispose();
                session = null;
                return new(RunStatus.DeviceLost, lost.Message, 0, []);
            }
        }
    }

    public void Dispose()
    {
        lock (turn) session?.Dispose();
        session = null;
    }
}
