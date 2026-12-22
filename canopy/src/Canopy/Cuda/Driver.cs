using System.Runtime.InteropServices;

namespace Canopy.Cuda;

/// <summary>What Canopy uses of NVIDIA's driver, which every computer with such a card has.</summary>
static unsafe partial class Driver
{
    const string Name = "nvcuda";

    /// <summary>One step of a graph.</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct KernelNode
    {
        public nint Function;
        public uint BlocksX, BlocksY, BlocksZ, ThreadsX, ThreadsY, ThreadsZ, SharedBytes;
        public void** Parameters;
        public void** Extra;
        public nint Kernel, Context;
    }

    public const int NoMemory = 2, SmCount = 16;

    [LibraryImport(Name, EntryPoint = "cuInit")]
    public static partial int Init(uint flags);

    [LibraryImport(Name, EntryPoint = "cuDeviceGetCount")]
    public static partial int DeviceGetCount(int* count);

    [LibraryImport(Name, EntryPoint = "cuDeviceGet")]
    public static partial int DeviceGet(int* device, int number);

    [LibraryImport(Name, EntryPoint = "cuDeviceGetName")]
    public static partial int DeviceGetName(byte* name, int length, int device);

    [LibraryImport(Name, EntryPoint = "cuDeviceGetAttribute")]
    public static partial int DeviceGetAttribute(int* value, int attribute, int device);

    [LibraryImport(Name, EntryPoint = "cuDeviceTotalMem_v2")]
    public static partial int DeviceTotalMemory(nuint* bytes, int device);

    [LibraryImport(Name, EntryPoint = "cuCtxCreate_v2")]
    public static partial int ContextCreate(nint* context, uint flags, int device);

    [LibraryImport(Name, EntryPoint = "cuCtxDestroy_v2")]
    public static partial int ContextDestroy(nint context);

    [LibraryImport(Name, EntryPoint = "cuCtxSetCurrent")]
    public static partial int ContextSetCurrent(nint context);

    [LibraryImport(Name, EntryPoint = "cuCtxSynchronize")]
    public static partial int ContextSynchronize();

    [LibraryImport(Name, EntryPoint = "cuModuleLoadDataEx")]
    public static partial int ModuleLoad(nint* module, byte* image, uint options, int* names, void** values);

    [LibraryImport(Name, EntryPoint = "cuModuleUnload")]
    public static partial int ModuleUnload(nint module);

    [LibraryImport(Name, EntryPoint = "cuModuleGetFunction")]
    public static partial int ModuleGetFunction(nint* function, nint module, byte* name);

    [LibraryImport(Name, EntryPoint = "cuMemAlloc_v2")]
    public static partial int Allocate(ulong* address, nuint bytes);

    [LibraryImport(Name, EntryPoint = "cuMemFree_v2")]
    public static partial int Free(ulong address);

    [LibraryImport(Name, EntryPoint = "cuMemcpyHtoD_v2")]
    public static partial int CopyToDevice(ulong to, void* from, nuint bytes);

    [LibraryImport(Name, EntryPoint = "cuMemcpyDtoH_v2")]
    public static partial int CopyToHost(void* to, ulong from, nuint bytes);

    [LibraryImport(Name, EntryPoint = "cuGraphCreate")]
    public static partial int GraphCreate(nint* graph, uint flags);

    [LibraryImport(Name, EntryPoint = "cuGraphDestroy")]
    public static partial int GraphDestroy(nint graph);

    [LibraryImport(Name, EntryPoint = "cuGraphAddKernelNode_v2")]
    public static partial int GraphAddKernel(nint* node, nint graph, nint* after, nuint count, KernelNode* what);

    [LibraryImport(Name, EntryPoint = "cuGraphAddEventRecordNode")]
    public static partial int GraphAddMark(nint* node, nint graph, nint* after, nuint count, nint when);

    [LibraryImport(Name, EntryPoint = "cuGraphInstantiateWithFlags")]
    public static partial int GraphInstantiate(nint* run, nint graph, ulong flags);

    [LibraryImport(Name, EntryPoint = "cuGraphExecDestroy")]
    public static partial int GraphRunDestroy(nint run);

    [LibraryImport(Name, EntryPoint = "cuGraphLaunch")]
    public static partial int GraphLaunch(nint run, nint stream);

    [LibraryImport(Name, EntryPoint = "cuEventCreate")]
    public static partial int EventCreate(nint* made, uint flags);

    [LibraryImport(Name, EntryPoint = "cuEventDestroy_v2")]
    public static partial int EventDestroy(nint when);

    [LibraryImport(Name, EntryPoint = "cuEventElapsedTime")]
    public static partial int EventElapsed(float* milliseconds, nint start, nint end);
}
