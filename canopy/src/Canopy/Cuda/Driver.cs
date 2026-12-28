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

    /// <summary>A step of a graph that is a loop over the steps of another graph, which the driver makes.</summary>
    [StructLayout(LayoutKind.Explicit, Size = 256)]
    public struct LoopNode
    {
        [FieldOffset(0)] public int Kind;
        [FieldOffset(16)] public ulong Handle;
        [FieldOffset(24)] public int Condition;
        [FieldOffset(28)] public uint Bodies;
        [FieldOffset(32)] public nint* Made;
        [FieldOffset(40)] public nint Context;
    }

    public const int NoMemory = 2, SmCount = 16;

    /// <summary>What <see cref="LoopNode"/> begins with, and that its body runs once if the condition holds, or for as long as it does.</summary>
    public const int Conditional = 13, If = 0, While = 1;

    [LibraryImport(Name, EntryPoint = "cuInit")]
    public static partial int Init(uint flags);

    [LibraryImport(Name, EntryPoint = "cuDriverGetVersion")]
    public static partial int GetVersion(int* version);

    /// <summary>The first version in which a kernel can say which others of its graph are launched.</summary>
    public const int LeavesOut = 12040;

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

    [LibraryImport(Name, EntryPoint = "cuCtxGetCurrent")]
    public static partial int ContextGetCurrent(nint* context);

    [LibraryImport(Name, EntryPoint = "cuCtxSynchronize")]
    public static partial int ContextSynchronize();

    [LibraryImport(Name, EntryPoint = "cuModuleLoadDataEx")]
    public static partial int ModuleLoad(nint* module, byte* image, uint options, int* names, void** values);

    [LibraryImport(Name, EntryPoint = "cuLinkCreate_v2")]
    public static partial int LinkCreate(uint options, int* names, void** values, nint* link);

    [LibraryImport(Name, EntryPoint = "cuLinkAddData_v2")]
    public static partial int LinkAdd(nint link, int kind, byte* text, nuint length, byte* name, uint options, int* names, void** values);

    [LibraryImport(Name, EntryPoint = "cuLinkComplete")]
    public static partial int LinkComplete(nint link, byte** image, nuint* length);

    [LibraryImport(Name, EntryPoint = "cuLinkDestroy")]
    public static partial int LinkDestroy(nint link);

    [LibraryImport(Name, EntryPoint = "cuModuleUnload")]
    public static partial int ModuleUnload(nint module);

    [LibraryImport(Name, EntryPoint = "cuModuleGetFunction")]
    public static partial int ModuleGetFunction(nint* function, nint module, byte* name);

    /// <summary>How many bytes of the memory that a block shares a kernel takes, and how many registers each of its threads.</summary>
    public const int SharedBytesTaken = 1, RegistersTaken = 4;

    /// <summary>How much of the memory that is a cache otherwise is shared memory while a kernel runs, in percent.</summary>
    public const int SharedPart = 9;

    /// <summary>The most shared memory that a processor of the card can have.</summary>
    public const int MostShared = 97;

    [LibraryImport(Name, EntryPoint = "cuFuncGetAttribute")]
    public static partial int FunctionGetAttribute(int* value, int attribute, nint function);

    [LibraryImport(Name, EntryPoint = "cuFuncSetAttribute")]
    public static partial int FunctionSetAttribute(nint function, int attribute, int value);

    [LibraryImport(Name, EntryPoint = "cuMemAlloc_v2")]
    public static partial int Allocate(ulong* address, nuint bytes);

    /// <summary>Memory of the host that kernels can use too.</summary>
    [LibraryImport(Name, EntryPoint = "cuMemHostAlloc")]
    public static partial int AllocateOnHost(void** address, nuint bytes, uint flags);

    [LibraryImport(Name, EntryPoint = "cuMemFreeHost")]
    public static partial int FreeOnHost(void* address);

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

    /// <summary>What <see cref="GraphSetAttribute"/> sets so that a kernel can say whether this one is launched.</summary>
    public const int Updatable = 13;

    /// <summary>For <see cref="Updatable"/> there are eight numbers of 64 bits. The first is 1, and the second becomes what kernels call the node.</summary>
    [LibraryImport(Name, EntryPoint = "cuGraphKernelNodeSetAttribute")]
    public static partial int GraphSetAttribute(nint node, int attribute, ulong* value);

    [LibraryImport(Name, EntryPoint = "cuGraphUpload")]
    public static partial int GraphUpload(nint run, nint stream);

    [LibraryImport(Name, EntryPoint = LoopEntry)]
    public static partial int GraphAddLoop(nint* node, nint graph, nint* after, nuint count, LoopNode* what);

    /// <summary>The newest call that Canopy needs. A driver without it cannot run loops on the card.</summary>
    public const string LoopEntry = "cuGraphAddNode";

    [LibraryImport(Name, EntryPoint = "cuGraphConditionalHandleCreate")]
    public static partial int GraphCreateHandle(ulong* handle, nint graph, nint context, uint first, uint flags);

    [LibraryImport(Name, EntryPoint = "cuMemsetD8_v2")]
    public static partial int Clear(ulong address, byte value, nuint count);

    [LibraryImport(Name, EntryPoint = "cuGraphInstantiateWithFlags")]
    public static partial int GraphInstantiate(nint* run, nint graph, ulong flags);

    [LibraryImport(Name, EntryPoint = "cuGraphExecDestroy")]
    public static partial int GraphRunDestroy(nint run);

    [LibraryImport(Name, EntryPoint = "cuGraphLaunch")]
    public static partial int GraphLaunch(nint run, nint stream);
}
