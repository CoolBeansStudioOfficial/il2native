using System.Runtime.InteropServices;
using System.Text;

namespace Canopy.WebGpu;

/// <summary>The functions of <c>webgpu.h</c> that Canopy uses, from a library the host chose. Handles are pointers.</summary>
sealed unsafe class Native : IDisposable
{
    readonly nint library;

    public Native(string path)
    {
        library = NativeLibrary.Load(path);
        CreateInstance = (delegate* unmanaged<InstanceDescriptor*, nint>)Find("wgpuCreateInstance");
        InstanceRequestAdapter = (delegate* unmanaged<nint, RequestAdapterOptions*, CallbackInfo, ulong>)Find("wgpuInstanceRequestAdapter");
        InstanceWaitAny = (delegate* unmanaged<nint, nuint, FutureWaitInfo*, ulong, int>)Find("wgpuInstanceWaitAny");
        InstanceRelease = Release("Instance");
        AdapterGetInfo = (delegate* unmanaged<nint, AdapterInfo*, int>)Find("wgpuAdapterGetInfo");
        AdapterInfoFreeMembers = (delegate* unmanaged<AdapterInfo, void>)Find("wgpuAdapterInfoFreeMembers");
        AdapterGetLimits = (delegate* unmanaged<nint, Limits*, int>)Find("wgpuAdapterGetLimits");
        AdapterHasFeature = (delegate* unmanaged<nint, int, uint>)Find("wgpuAdapterHasFeature");
        AdapterRequestDevice = (delegate* unmanaged<nint, DeviceDescriptor*, CallbackInfo, ulong>)Find("wgpuAdapterRequestDevice");
        AdapterRelease = Release("Adapter");
        DeviceGetQueue = (delegate* unmanaged<nint, nint>)Find("wgpuDeviceGetQueue");
        DeviceCreateBuffer = (delegate* unmanaged<nint, BufferDescriptor*, nint>)Find("wgpuDeviceCreateBuffer");
        DeviceCreateBindGroupLayout = (delegate* unmanaged<nint, BindGroupLayoutDescriptor*, nint>)Find("wgpuDeviceCreateBindGroupLayout");
        DeviceCreateBindGroup = (delegate* unmanaged<nint, BindGroupDescriptor*, nint>)Find("wgpuDeviceCreateBindGroup");
        DeviceCreatePipelineLayout = (delegate* unmanaged<nint, PipelineLayoutDescriptor*, nint>)Find("wgpuDeviceCreatePipelineLayout");
        DeviceCreateShaderModule = (delegate* unmanaged<nint, ShaderModuleDescriptor*, nint>)Find("wgpuDeviceCreateShaderModule");
        DeviceCreateComputePipeline = (delegate* unmanaged<nint, ComputePipelineDescriptor*, nint>)Find("wgpuDeviceCreateComputePipeline");
        DeviceCreateComputePipelineAsync =
            (delegate* unmanaged<nint, ComputePipelineDescriptor*, CallbackInfo, ulong>)Find("wgpuDeviceCreateComputePipelineAsync");
        DeviceCreateQuerySet = (delegate* unmanaged<nint, QuerySetDescriptor*, nint>)Find("wgpuDeviceCreateQuerySet");
        DeviceCreateCommandEncoder = (delegate* unmanaged<nint, void*, nint>)Find("wgpuDeviceCreateCommandEncoder");
        DeviceDestroy = Release("Device", "Destroy");
        DeviceRelease = Release("Device");
        EncoderBeginComputePass = (delegate* unmanaged<nint, ComputePassDescriptor*, nint>)Find("wgpuCommandEncoderBeginComputePass");
        EncoderCopyBuffer = (delegate* unmanaged<nint, nint, ulong, nint, ulong, ulong, void>)Find("wgpuCommandEncoderCopyBufferToBuffer");
        EncoderResolveQuerySet = (delegate* unmanaged<nint, nint, uint, uint, nint, ulong, void>)Find("wgpuCommandEncoderResolveQuerySet");
        EncoderFinish = (delegate* unmanaged<nint, void*, nint>)Find("wgpuCommandEncoderFinish");
        EncoderRelease = Release("CommandEncoder");
        CommandBufferRelease = Release("CommandBuffer");
        PassSetPipeline = (delegate* unmanaged<nint, nint, void>)Find("wgpuComputePassEncoderSetPipeline");
        PassSetBindGroup = (delegate* unmanaged<nint, uint, nint, nuint, uint*, void>)Find("wgpuComputePassEncoderSetBindGroup");
        PassDispatch = (delegate* unmanaged<nint, uint, uint, uint, void>)Find("wgpuComputePassEncoderDispatchWorkgroups");
        PassDispatchIndirect = (delegate* unmanaged<nint, nint, ulong, void>)Find("wgpuComputePassEncoderDispatchWorkgroupsIndirect");
        PassEnd = Release("ComputePassEncoder", "End");
        PassRelease = Release("ComputePassEncoder");
        QueueSubmit = (delegate* unmanaged<nint, nuint, nint*, void>)Find("wgpuQueueSubmit");
        QueueWriteBuffer = (delegate* unmanaged<nint, nint, ulong, void*, nuint, void>)Find("wgpuQueueWriteBuffer");
        QueueRelease = Release("Queue");
        QueueOnSubmittedWorkDone = (delegate* unmanaged<nint, CallbackInfo, ulong>)Find("wgpuQueueOnSubmittedWorkDone");
        BufferMapAsync = (delegate* unmanaged<nint, ulong, nuint, nuint, CallbackInfo, ulong>)Find("wgpuBufferMapAsync");
        BufferGetConstMappedRange = (delegate* unmanaged<nint, nuint, nuint, void*>)Find("wgpuBufferGetConstMappedRange");
        BufferGetMappedRange = (delegate* unmanaged<nint, nuint, nuint, void*>)Find("wgpuBufferGetMappedRange");
        BufferUnmap = Release("Buffer", "Unmap");
        BufferDestroy = Release("Buffer", "Destroy");
        BufferRelease = Release("Buffer");
        BindGroupRelease = Release("BindGroup");
        BindGroupLayoutRelease = Release("BindGroupLayout");
        PipelineLayoutRelease = Release("PipelineLayout");
        PipelineRelease = Release("ComputePipeline");
        ShaderModuleRelease = Release("ShaderModule");
        QuerySetRelease = Release("QuerySet");
    }

    public readonly delegate* unmanaged<InstanceDescriptor*, nint> CreateInstance;
    public readonly delegate* unmanaged<nint, RequestAdapterOptions*, CallbackInfo, ulong> InstanceRequestAdapter;
    public readonly delegate* unmanaged<nint, nuint, FutureWaitInfo*, ulong, int> InstanceWaitAny;
    public readonly delegate* unmanaged<nint, void> InstanceRelease;
    public readonly delegate* unmanaged<nint, AdapterInfo*, int> AdapterGetInfo;
    public readonly delegate* unmanaged<AdapterInfo, void> AdapterInfoFreeMembers;
    public readonly delegate* unmanaged<nint, Limits*, int> AdapterGetLimits;
    public readonly delegate* unmanaged<nint, int, uint> AdapterHasFeature;
    public readonly delegate* unmanaged<nint, DeviceDescriptor*, CallbackInfo, ulong> AdapterRequestDevice;
    public readonly delegate* unmanaged<nint, void> AdapterRelease;
    public readonly delegate* unmanaged<nint, nint> DeviceGetQueue;
    public readonly delegate* unmanaged<nint, BufferDescriptor*, nint> DeviceCreateBuffer;
    public readonly delegate* unmanaged<nint, BindGroupLayoutDescriptor*, nint> DeviceCreateBindGroupLayout;
    public readonly delegate* unmanaged<nint, BindGroupDescriptor*, nint> DeviceCreateBindGroup;
    public readonly delegate* unmanaged<nint, PipelineLayoutDescriptor*, nint> DeviceCreatePipelineLayout;
    public readonly delegate* unmanaged<nint, ShaderModuleDescriptor*, nint> DeviceCreateShaderModule;
    public readonly delegate* unmanaged<nint, ComputePipelineDescriptor*, nint> DeviceCreateComputePipeline;
    public readonly delegate* unmanaged<nint, ComputePipelineDescriptor*, CallbackInfo, ulong> DeviceCreateComputePipelineAsync;
    public readonly delegate* unmanaged<nint, QuerySetDescriptor*, nint> DeviceCreateQuerySet;
    public readonly delegate* unmanaged<nint, void*, nint> DeviceCreateCommandEncoder;
    public readonly delegate* unmanaged<nint, void> DeviceDestroy;
    public readonly delegate* unmanaged<nint, void> DeviceRelease;
    public readonly delegate* unmanaged<nint, ComputePassDescriptor*, nint> EncoderBeginComputePass;
    public readonly delegate* unmanaged<nint, nint, ulong, nint, ulong, ulong, void> EncoderCopyBuffer;
    public readonly delegate* unmanaged<nint, nint, uint, uint, nint, ulong, void> EncoderResolveQuerySet;
    public readonly delegate* unmanaged<nint, void*, nint> EncoderFinish;
    public readonly delegate* unmanaged<nint, void> EncoderRelease;
    public readonly delegate* unmanaged<nint, void> CommandBufferRelease;
    public readonly delegate* unmanaged<nint, nint, void> PassSetPipeline;
    public readonly delegate* unmanaged<nint, uint, nint, nuint, uint*, void> PassSetBindGroup;
    public readonly delegate* unmanaged<nint, uint, uint, uint, void> PassDispatch;
    public readonly delegate* unmanaged<nint, nint, ulong, void> PassDispatchIndirect;
    public readonly delegate* unmanaged<nint, void> PassEnd;
    public readonly delegate* unmanaged<nint, void> PassRelease;
    public readonly delegate* unmanaged<nint, nuint, nint*, void> QueueSubmit;
    public readonly delegate* unmanaged<nint, nint, ulong, void*, nuint, void> QueueWriteBuffer;
    public readonly delegate* unmanaged<nint, void> QueueRelease;
    public readonly delegate* unmanaged<nint, ulong, nuint, nuint, CallbackInfo, ulong> BufferMapAsync;
    public readonly delegate* unmanaged<nint, CallbackInfo, ulong> QueueOnSubmittedWorkDone;
    public readonly delegate* unmanaged<nint, nuint, nuint, void*> BufferGetConstMappedRange;
    public readonly delegate* unmanaged<nint, nuint, nuint, void*> BufferGetMappedRange;
    public readonly delegate* unmanaged<nint, void> BufferUnmap;
    public readonly delegate* unmanaged<nint, void> BufferDestroy;
    public readonly delegate* unmanaged<nint, void> BufferRelease;
    public readonly delegate* unmanaged<nint, void> BindGroupRelease;
    public readonly delegate* unmanaged<nint, void> BindGroupLayoutRelease;
    public readonly delegate* unmanaged<nint, void> PipelineLayoutRelease;
    public readonly delegate* unmanaged<nint, void> PipelineRelease;
    public readonly delegate* unmanaged<nint, void> ShaderModuleRelease;
    public readonly delegate* unmanaged<nint, void> QuerySetRelease;

    nint Find(string name) => NativeLibrary.GetExport(library, name);

    delegate* unmanaged<nint, void> Release(string type, string action = "Release") =>
        (delegate* unmanaged<nint, void>)Find($"wgpu{type}{action}");

    public void Dispose() => NativeLibrary.Free(library);

    /// <summary>What a callback was given.</summary>
    public struct Completion
    {
        public int Status;
        public nint Handle;
        public string? Message;
    }

    public const int Success = 1;

    /// <summary>What waiting says if the time is over before the answer is there.</summary>
    public const int TimedOut = 2;
    const int WaitAnyOnly = 1;
    public const int AllowSpontaneous = 3;

    /// <summary>For callbacks that give an object: an adapter, a device or a pipeline.</summary>
    public static CallbackInfo Gives(GCHandle completions, int index) =>
        new() { Mode = WaitAnyOnly, Callback = (nint)(delegate* unmanaged<int, nint, StringView, void*, void*, void>)&OnObject, First = (void*)GCHandle.ToIntPtr(completions), Second = (void*)index };

    /// <summary>For callbacks that only say how it went.</summary>
    public static CallbackInfo Finishes(GCHandle completions) =>
        new() { Mode = WaitAnyOnly, Callback = (nint)(delegate* unmanaged<int, StringView, void*, void*, void>)&OnStatus, First = (void*)GCHandle.ToIntPtr(completions) };

    /// <summary>
    /// For a callback that only has to come: whoever waits for it learns from the wait how it went. It takes nothing of what it is
    /// given.
    /// </summary>
    public static CallbackInfo Comes() => new() { Mode = WaitAnyOnly, Callback = (nint)(delegate* unmanaged<void>)&OnCome };

    [UnmanagedCallersOnly]
    static void OnCome()
    {
    }

    [UnmanagedCallersOnly]
    static void OnObject(int status, nint handle, StringView message, void* completions, void* index) =>
        ((Completion[])GCHandle.FromIntPtr((nint)completions).Target!)[(int)index] = new() { Status = status, Handle = handle, Message = message.ToString() };

    [UnmanagedCallersOnly]
    static void OnStatus(int status, StringView message, void* completions, void* _) =>
        ((Completion[])GCHandle.FromIntPtr((nint)completions).Target!)[0] = new() { Status = status, Message = message.ToString() };

    [StructLayout(LayoutKind.Sequential)]
    public struct StringView
    {
        public byte* Data;
        public nuint Length;

        public override readonly string ToString() =>
            Data == null ? "" : Length == nuint.MaxValue ? Marshal.PtrToStringUTF8((nint)Data)! : Encoding.UTF8.GetString(Data, (int)Length);
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct Chain
    {
        public void* Next;
        public int Type;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct CallbackInfo
    {
        public void* Next;
        public int Mode;
        public nint Callback;
        public void* First;
        public void* Second;
    }

    /// <summary>As <see cref="CallbackInfo"/>, but these may always come at any time.</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct ErrorCallbackInfo
    {
        public void* Next;
        public nint Callback;
        public void* First;
        public void* Second;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct InstanceLimits
    {
        public void* Next;
        public nuint TimedWaitAnyMaxCount;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct InstanceDescriptor
    {
        public void* Next;
        public nuint FeatureCount;
        public int* Features;
        public InstanceLimits* Limits;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct FutureWaitInfo
    {
        public ulong Future;
        public uint Completed;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct RequestAdapterOptions
    {
        public void* Next;
        public int FeatureLevel;
        public int PowerPreference;
        public uint ForceFallbackAdapter;
        public int BackendType;
        public nint CompatibleSurface;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct AdapterInfo
    {
        public void* Next;
        public StringView Vendor, Architecture, Device, Description;
        public int BackendType, AdapterType;
        public uint VendorId, DeviceId, SubgroupMinSize, SubgroupMaxSize;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct Limits
    {
        public void* Next;
        public uint MaxTextureDimension1D, MaxTextureDimension2D, MaxTextureDimension3D, MaxTextureArrayLayers;
        public uint MaxBindGroups, MaxBindGroupsPlusVertexBuffers, MaxBindingsPerBindGroup;
        public uint MaxDynamicUniformBuffersPerPipelineLayout, MaxDynamicStorageBuffersPerPipelineLayout;
        public uint MaxSampledTexturesPerShaderStage, MaxSamplersPerShaderStage, MaxStorageBuffersPerShaderStage;
        public uint MaxStorageTexturesPerShaderStage, MaxUniformBuffersPerShaderStage;
        public ulong MaxUniformBufferBindingSize, MaxStorageBufferBindingSize;
        public uint MinUniformBufferOffsetAlignment, MinStorageBufferOffsetAlignment, MaxVertexBuffers;
        public ulong MaxBufferSize;
        public uint MaxVertexAttributes, MaxVertexBufferArrayStride, MaxInterStageShaderVariables;
        public uint MaxColorAttachments, MaxColorAttachmentBytesPerSample, MaxComputeWorkgroupStorageSize;
        public uint MaxComputeInvocationsPerWorkgroup, MaxComputeWorkgroupSizeX, MaxComputeWorkgroupSizeY;
        public uint MaxComputeWorkgroupSizeZ, MaxComputeWorkgroupsPerDimension, MaxImmediateSize;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct LabelDescriptor
    {
        public void* Next;
        public StringView Label;
    }

    /// <summary>Which of Dawn's own switches a device has. Another library does not know it, and ignores it.</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct Switches
    {
        public const int Type = 0x0005000A;

        public Chain Chain;
        public nuint OnCount;
        public byte** On;
        public nuint OffCount;
        public byte** Off;
    }

    /// <summary>What Dawn calls to keep what it made of kernels, and to find it again. Another library does not know it, and ignores it.</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct CacheDescriptor
    {
        public const int Type = 0x00050007;

        public Chain Chain;
        public StringView Isolation;
        public ErrorCallbackInfo Load, Store;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct DeviceDescriptor
    {
        public void* Next;
        public StringView Label;
        public nuint FeatureCount;
        public int* Features;
        public Limits* Limits;
        public LabelDescriptor Queue;
        public CallbackInfo Lost;
        public ErrorCallbackInfo Error;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct BufferDescriptor
    {
        public void* Next;
        public StringView Label;
        public ulong Usage;
        public ulong Size;
        public uint MappedAtCreation;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct BindGroupLayoutEntry
    {
        public void* Next;
        public uint Binding;
        public ulong Visibility;
        public uint ArraySize;
        public BufferLayout Buffer;
        public SamplerLayout Sampler;
        public TextureLayout Texture;
        public TextureLayout StorageTexture;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct BufferLayout
    {
        public void* Next;
        public int Type;
        public uint HasDynamicOffset;
        public ulong MinBindingSize;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct SamplerLayout
    {
        public void* Next;
        public int Type;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct TextureLayout
    {
        public void* Next;
        public int First, Second, Third;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct BindGroupLayoutDescriptor
    {
        public void* Next;
        public StringView Label;
        public nuint EntryCount;
        public BindGroupLayoutEntry* Entries;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct BindGroupEntry
    {
        public void* Next;
        public uint Binding;
        public nint Buffer;
        public ulong Offset, Size;
        public nint Sampler, TextureView;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct BindGroupDescriptor
    {
        public void* Next;
        public StringView Label;
        public nint Layout;
        public nuint EntryCount;
        public BindGroupEntry* Entries;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct PipelineLayoutDescriptor
    {
        public void* Next;
        public StringView Label;
        public nuint LayoutCount;
        public nint* Layouts;
        public uint ImmediateSize;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct ShaderSource
    {
        public Chain Chain;
        public StringView Code;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct ShaderModuleDescriptor
    {
        public void* Next;
        public StringView Label;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct ComputePipelineDescriptor
    {
        public void* Next;
        public StringView Label;
        public nint Layout;
        public void* StageNext;
        public nint Module;
        public StringView EntryPoint;
        public nuint ConstantCount;
        public void* Constants;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct QuerySetDescriptor
    {
        public void* Next;
        public StringView Label;
        public int Type;
        public uint Count;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct TimestampWrites
    {
        public void* Next;
        public nint QuerySet;
        public uint Beginning, End;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct ComputePassDescriptor
    {
        public void* Next;
        public StringView Label;
        public TimestampWrites* Timestamps;
    }
}
