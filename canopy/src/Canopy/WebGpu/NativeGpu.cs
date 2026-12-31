using Canopy.Parallel;
using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Text;

namespace Canopy.WebGpu;

/// <summary>A device of a native library.</summary>
sealed unsafe class NativeGpu : GpuApi
{
    /// <summary>What the device says at times of its own choosing.</summary>
    sealed class Signals
    {
        public volatile string? Lost;
        public volatile string? Error;
    }

    readonly WebGpuLibrary library;
    readonly Native native;
    readonly Signals signals = new();
    readonly GCHandle signalsHandle;
    readonly nint device;
    readonly nint queue;
    readonly bool takesThreads;
    readonly Canopy.Parallel.Simultaneous translating = new();
    readonly ulong maxBinding, maxBufferSize;
    readonly int maxStorageBuffers;
    readonly uint alignment;
    readonly bool hasSubgroups, hasTimes, sweepsDigits, hasWideSubgroups, isIntegrated;
    readonly string identity;

    /// <summary>Whether the driver has translated a kernel for this device that it did not know, see <see cref="Pipelines"/>.</summary>
    bool isSetUp;

    /// <summary>Under which name the folder of kernels says how those of this device are kept: 1 if each by itself, or 0.</summary>
    readonly string wayKept;

    /// <summary>
    /// Opens a device. If kernels are kept, each may be by itself, with what the driver made of it, or the driver has one place for all of them, which the library never hands out. Some drivers keep what they
    /// made themselves, and what they hand out for a kernel is mostly not about it: NVIDIA's 1.6 MB for any, so that the folder of a program with 1,900 grew to 3 GB. Others keep nothing: on an AMD chip the same
    /// program took 29 s at every start with one place for all, and 0.6 s with one for each (2026-12-29). So one that does nothing is translated first, and how much is handed out for it decides.
    /// </summary>
    public static NativeGpu Open(WebGpuLibrary library, Native native, WebGpuLibrary.AdapterChoice choice)
    {
        const int MostForNothing = 1 << 17;
        var opened = new NativeGpu(library, native, choice);
        if (library.Cache is not { } cache || cache.Recall(opened.wayKept) is not null) return opened;
        var (first, second) = (opened.Layout([]), opened.Layout([]));
        var layout = opened.PipelineLayout(first, second);
        nint nothing = 0;
        var handedOut = cache.Try(() => nothing = opened.Now(GpuCommands.Unused, layout));
        if (nothing != 0) opened.ReleasePipeline(nothing);
        opened.ReleasePipelineLayout(layout);
        opened.ReleaseLayout(first);
        opened.ReleaseLayout(second);
        var isSmall = handedOut <= MostForNothing;
        cache.Remember(opened.wayKept, [isSmall ? (byte)1 : (byte)0]);
        if (isSmall) return opened;
        opened.Dispose();
        return new(library, native, choice);
    }

    NativeGpu(WebGpuLibrary library, Native native, WebGpuLibrary.AdapterChoice choice)
    {
        (this.library, this.native) = (library, native);
        signalsHandle = GCHandle.Alloc(signals);
        var adapter = library.RequestAdapter(choice);
        if (adapter == 0) throw new DeviceLostException("The device is no longer there.");
        var limits = new Native.Limits();
        native.AdapterGetLimits(adapter, &limits);
        limits.Next = null;
        // Several threads may use the device at once, if the library lets them.
        // Threads of a subgroup can work together, if there are enough of them for a group to have room for all of its subgroups.
        const int Times = 9, Subgroups = 0x12, ManyThreads = 0x50004, FewestInSubgroup = 8;
        var info = new Native.AdapterInfo();
        native.AdapterGetInfo(adapter, &info);
        hasSubgroups = library.Features.Subgroups && info.SubgroupMinSize >= FewestInSubgroup && native.AdapterHasFeature(adapter, Subgroups) != 0;
        hasWideSubgroups = info.SubgroupMinSize >= 16 && info.SubgroupMaxSize is > 32 and <= 64;
        sweepsDigits = hasSubgroups && limits.MaxComputeWorkgroupStorageSize >= 20 * 1024;
        const int Integrated = 2;
        isIntegrated = info.AdapterType == Integrated;
        identity = $"{info.VendorId}/{info.DeviceId}/{info.Device}/{info.Description}/{info.BackendType}";
        native.AdapterInfoFreeMembers(info);
        wayKept = KernelFiles.NameOf(Encoding.UTF8.GetBytes($"way {identity}"));
        var keepsEach = library.Cache is { } folder && folder.Recall(wayKept) is not [0];
        hasTimes = library.Features.Timestamps && native.AdapterHasFeature(adapter, Times) != 0;
        takesThreads = library.Features.Threads && native.AdapterHasFeature(adapter, ManyThreads) != 0;
        var features = stackalloc int[3];
        var count = 0u;
        if (hasTimes) features[count++] = Times;
        if (takesThreads) features[count++] = ManyThreads;
        if (hasSubgroups) features[count++] = Subgroups;
        var description = new Native.DeviceDescriptor
        {
            FeatureCount = count,
            Features = features,
            Limits = &limits,
            Lost = new()
            {
                Mode = Native.AllowSpontaneous,
                Callback = (nint)(delegate* unmanaged<nint*, int, Native.StringView, void*, void*, void>)&OnLost,
                First = (void*)GCHandle.ToIntPtr(signalsHandle),
            },
            Error = new()
            {
                Callback = (nint)(delegate* unmanaged<nint*, int, Native.StringView, void*, void*, void>)&OnError,
                First = (void*)GCHandle.ToIntPtr(signalsHandle),
            },
        };
        Native.Completion opened;
        fixed (byte* oneCache = "vulkan_monolithic_pipeline_cache\0"u8, unchecked_ = "skip_validation\0"u8, rounded = "timestamp_quantization\0"u8,
            zeroed = "use_vulkan_zero_initialize_workgroup_memory_extension\0"u8)
        {
            // A library that is not Dawn may refuse a switch that it does not know, and then gets none.
            // Dawn rounds times to a tenth of a millisecond unless it is told not to. A run, and more so a rule of it, can take less.
            // Through Vulkan it also keeps what the driver made of each pipeline, unless told to have one such cache for the device: see Open.
            // Memory of a workgroup begins as zero. AMD's driver, asked to see to that, takes longer for it than a tile of a sort takes for all else
            // (262,144 rows by one digit: 1.10 ms, and 0.70 where Dawn has the threads of the group do it). On NVIDIA it is the same.
            var on = stackalloc byte*[] { oneCache, unchecked_ };
            var off = stackalloc byte*[] { rounded, zeroed };
            var switches = new Native.Switches { Chain = new() { Type = Native.Switches.Type }, OnCount = (library.IsChecked ? 1u : 2u) - (keepsEach ? 1u : 0u), On = keepsEach ? on + 1 : on, OffCount = 2, Off = off };
            var cache = library.Cache?.Descriptor ?? default;
            void* kept = library.Cache is null ? null : &cache;
            switches.Chain.Next = kept;
            description.Next = &switches;
            opened = Ask(&description);
            if (opened.Status != Native.Success)
            {
                description.Next = null;
                opened = Ask(&description);
            }
        }

        native.AdapterRelease(adapter);
        if (opened.Status != Native.Success) throw new DeviceLostException($"The device could not be opened. {opened.Message}");
        device = opened.Handle;
        queue = native.DeviceGetQueue(device);
        (maxBinding, maxBufferSize) = (limits.MaxStorageBufferBindingSize, limits.MaxBufferSize);
        maxStorageBuffers = (int)limits.MaxStorageBuffersPerShaderStage;
        alignment = limits.MinStorageBufferOffsetAlignment;

        Native.Completion Ask(Native.DeviceDescriptor* description) =>
            library.Complete(1, handle => library.Wait(native.AdapterRequestDevice(adapter, description, Native.Gives(handle, 0))))[0];
    }

    public override string? Lost => signals.Lost;

    public override string? Error => signals.Error;

    public override void ClearError() => signals.Error = null;

    public override ulong MaxBinding => maxBinding;

    public override int MaxStorageBuffers => maxStorageBuffers;

    public override ulong MaxBufferSize => maxBufferSize;

    public override uint Alignment => alignment;

    public override bool HasSubgroups => hasSubgroups;

    public override bool SweepsDigits => sweepsDigits;

    public override bool HasWideSubgroups => hasWideSubgroups;

    public override bool IsIntegrated => isIntegrated;

    public override string? Identity => library.Cache is null ? null : identity;

    public override byte[]? Recall(string name) => library.Cache?.Recall(name);

    public override void Remember(string name, byte[] value) => library.Cache?.Remember(name, value);

    public override bool HasTimestamps => hasTimes;

    public override int MostTranslatedAtOnce => translating.Most;

    [UnmanagedCallersOnly]
    static void OnLost(nint* device, int reason, Native.StringView message, void* signals, void* _) =>
        ((Signals)GCHandle.FromIntPtr((nint)signals).Target!).Lost = $"The device was lost. {message}";

    [UnmanagedCallersOnly]
    static void OnError(nint* device, int type, Native.StringView message, void* signals, void* _)
    {
        const int OutOfMemory = 3;
        var target = (Signals)GCHandle.FromIntPtr((nint)signals).Target!;

        // Other programs use the card too. Giving up everything on it is the best chance for the next run.
        if (type == OutOfMemory) target.Lost ??= $"{DeviceLostException.NoMemory} {message}";
        else target.Error ??= message.ToString();
    }

    public override nint Layout((int Type, bool IsDynamic)[] bindings)
    {
        var entries = stackalloc Native.BindGroupLayoutEntry[bindings.Length];
        for (var i = 0; i < bindings.Length; i++)
            entries[i] = new()
            {
                Binding = (uint)i,
                Visibility = 4,
                Buffer = new() { Type = bindings[i].Type, HasDynamicOffset = bindings[i].IsDynamic ? 1u : 0 },
            };
        var description = new Native.BindGroupLayoutDescriptor { EntryCount = (nuint)bindings.Length, Entries = entries };
        return native.DeviceCreateBindGroupLayout(device, &description);
    }

    public override nint PipelineLayout(nint first, nint second)
    {
        var layouts = stackalloc nint[2] { first, second };
        var layout = new Native.PipelineLayoutDescriptor { LayoutCount = 2, Layouts = layouts };
        return native.DeviceCreatePipelineLayout(device, &layout);
    }

    /// <summary>
    /// Has the driver translate kernels, over all cores if the library lets threads use the device together. Asked for
    /// later answers it would do so itself, but Dawn gives that few threads.
    ///
    /// One kernel is translated alone before several are at the same time. NVIDIA's Vulkan driver (610.71 and 617.42) sets
    /// up a part of itself (nvrtum64.dll) for each device when it translates the device's first kernel, and does not lock all
    /// of that: a second thread that does it at the same time clears the pointer that the first one goes through, and the
    /// process ends with a read of address 8. That also holds for the threads of Dawn's that answer later. It has to be a kernel that
    /// the driver has never seen: one that it has kept on disk it only reads, and sets up nothing. So was the first one of every device, which had the same text each time.
    /// </summary>
    public override ValueTask<nint[]> Pipelines(IReadOnlyList<string> texts, nint layout)
    {
        var made = new nint[texts.Count];
        signals.Error = null;
        if (!isSetUp && texts.Count > 1)
        {
            SetUp(layout);
            ThrowIfLost();
            signals.Error = null;
        }

        // If that one could not be made, the driver may not be set up yet, and threads must still not come together.
        if (takesThreads && (isSetUp || texts.Count == 1))
        {
            // Some take a hundred times as long as others, so threads take one at a time.
            var each = Partitioner.Create(Enumerable.Range(0, texts.Count).Where(i => made[i] == 0), EnumerablePartitionerOptions.NoBuffering);
            System.Threading.Tasks.Parallel.ForEach(each, i => made[i] = translating.Do(() => Now(texts[i], layout)));
            ThrowIfLost();
            if (signals.Error is null && !made.Contains(0)) return new(made);
        }

        // Asked for later answers, the library says which kernel it rejects.
        foreach (var pipeline in made.Where(m => m != 0)) native.PipelineRelease(pipeline);
        var oneByOne = !isSetUp;
        var completions = library.Complete(texts.Count, handle =>
        {
            var futures = new ulong[texts.Count];
            for (var i = 0; i < texts.Count; i++)
            {
                Translate(texts[i], layout, description => futures[i] = native.DeviceCreateComputePipelineAsync(device, (Native.ComputePipelineDescriptor*)description, Native.Gives(handle, i)));
                if (oneByOne) library.Wait(futures[i]);
            }

            if (!oneByOne) foreach (var future in futures) library.Wait(future);
        });
        ThrowIfLost();
        for (var i = 0; i < texts.Count; i++)
            if (completions[i].Status != Native.Success)
                throw new InvalidOperationException($"A kernel was rejected. {signals.Error} {completions[i].Message}\n{texts[i]}");
        return new(completions.Select(c => c.Handle).ToArray());
    }

    /// <summary>Has the driver translate a kernel that it cannot know, so that all of it is there that translating needs. Nothing of that is kept.</summary>
    void SetUp(nint layout)
    {
        nint made = 0;
        var text = GpuCommands.UnusedNew((uint)HashCode.Combine(Environment.ProcessId, System.Diagnostics.Stopwatch.GetTimestamp()));
        void Make() => made = Now(text, layout);
        if (library.Cache is { } cache) cache.Try(Make);
        else Make();
        if (made != 0) native.PipelineRelease(made);
        isSetUp = made != 0 && signals.Error is null;
    }

    /// <summary>Has one kernel translated on this thread, and gives 0 if it could not be made.</summary>
    nint Now(string text, nint layout)
    {
        nint made = 0;
        Translate(text, layout, description => made = native.DeviceCreateComputePipeline(device, (Native.ComputePipelineDescriptor*)description));
        return made;
    }

    /// <summary>Asks for one kernel.</summary>
    void Translate(string text, nint layout, Action<nint> ask)
    {
        const int Wgsl = 2;
        var bytes = Encoding.UTF8.GetBytes(text);
        fixed (byte* main = "main"u8, code = bytes)
        {
            var source = new Native.ShaderSource { Chain = new() { Type = Wgsl }, Code = new() { Data = code, Length = (nuint)bytes.Length } };
            var module = new Native.ShaderModuleDescriptor { Next = &source };
            var shader = native.DeviceCreateShaderModule(device, &module);
            var description = new Native.ComputePipelineDescriptor { Layout = layout, Module = shader, EntryPoint = new() { Data = main, Length = 4 } };
            ask((nint)(&description));
            native.ShaderModuleRelease(shader);
        }
    }

    void ThrowIfLost()
    {
        if (signals.Lost is { } message) throw new DeviceLostException(message);
    }

    public override nint NewBuffer(ulong size, ulong usage)
    {
        var description = new Native.BufferDescriptor { Size = size, Usage = usage };
        var handle = native.DeviceCreateBuffer(device, &description);
        ThrowIfLost();
        return handle;
    }

    public override void DestroyBuffer(nint buffer)
    {
        native.BufferDestroy(buffer);
        native.BufferRelease(buffer);
    }

    public override void Write(nint buffer, ulong offset, ReadOnlySpan<byte> bytes)
    {
        fixed (byte* data = bytes)
        {
            if (bytes.Length < StagingSize) native.QueueWriteBuffer(queue, buffer, offset, data, (nuint)bytes.Length);
            else WriteInTurns(buffer, offset, data, bytes.Length);
        }
    }

    /// <summary>How large each of the buffers is that much goes to the card through, and how many there are: one is filled while the card copies the others.</summary>
    const int StagingSize = 1 << 24, StagingCount = 3;

    readonly nint[] staging = new nint[StagingCount];

    /// <summary>
    /// Writes much through a few buffers that are used again and again. Asked to write it at once, Dawn copies all of it into new memory first, and
    /// frees that while the first kernels of the run are to follow each other: for 400 MB the card then waits 16 ms.
    /// </summary>
    void WriteInTurns(nint buffer, ulong offset, byte* data, int length)
    {
        const ulong MapWrite = 0x2, CopySource = 0x4;
        const int Slice = 1 << 21;
        for (var (at, turn) = (0, 0); at < length; at += StagingSize, turn = (turn + 1) % StagingCount)
        {
            if (staging[turn] == 0) staging[turn] = NewBuffer(StagingSize, MapWrite | CopySource);
            var size = Math.Min(length - at, StagingSize);

            // That the card has copied what was in it before is what this waits for.
            var completions = library.Complete(1, handle => library.Wait(native.BufferMapAsync(staging[turn], 2, 0, (nuint)size, Native.Finishes(handle))));
            ThrowIfLost();
            if (completions[0].Status != Native.Success) throw new DeviceLostException($"The device took no input. {completions[0].Message}");
            var (from, to) = ((nint)(data + at), (nint)native.BufferGetMappedRange(staging[turn], 0, (nuint)size));
            System.Threading.Tasks.Parallel.For(0, (size + Slice - 1) / Slice, i =>
                System.Buffer.MemoryCopy((byte*)from + ((long)i * Slice), (byte*)to + ((long)i * Slice), size - ((long)i * Slice), Math.Min(Slice, size - ((long)i * Slice))));
            native.BufferUnmap(staging[turn]);
            Submit([(nint)GpuOp.Copy, staging[turn], 0, buffer, (nint)((offset + (ulong)at) / 4), size / 4]);
        }
    }

    public override nint Group(nint layout, ReadOnlySpan<(nint Buffer, ulong Offset, ulong Size)> buffers)
    {
        var entries = stackalloc Native.BindGroupEntry[buffers.Length];
        for (var i = 0; i < buffers.Length; i++) entries[i] = new() { Binding = (uint)i, Buffer = buffers[i].Buffer, Offset = buffers[i].Offset, Size = buffers[i].Size };
        var description = new Native.BindGroupDescriptor { Layout = layout, EntryCount = (nuint)buffers.Length, Entries = entries };
        return native.DeviceCreateBindGroup(device, &description);
    }

    public override nint Timestamps(uint count)
    {
        var queries = new Native.QuerySetDescriptor { Type = 2, Count = count };
        return native.DeviceCreateQuerySet(device, &queries);
    }

    public override void Submit(ReadOnlySpan<nint> recorded)
    {
        var encoder = native.DeviceCreateCommandEncoder(device, null);
        nint pass = 0;
        for (var i = 0; i < recorded.Length;)
        {
            switch ((GpuOp)recorded[i++])
            {
                case GpuOp.BeginPass:
                    var (first, set) = ((int)recorded[i++], recorded[i++]);
                    var writes = new Native.TimestampWrites { QuerySet = set, Beginning = (uint)first, End = (uint)first + 1 };
                    var description = new Native.ComputePassDescriptor { Timestamps = first >= 0 ? &writes : null };
                    pass = native.EncoderBeginComputePass(encoder, &description);
                    break;
                case GpuOp.Pipeline:
                    native.PassSetPipeline(pass, recorded[i++]);
                    break;
                case GpuOp.First:
                    var group = recorded[i++];
                    var offset = (uint)recorded[i++];
                    native.PassSetBindGroup(pass, 0, group, 1, &offset);
                    break;
                case GpuOp.Second:
                    native.PassSetBindGroup(pass, 1, recorded[i++], 0, null);
                    break;
                case GpuOp.Dispatch:
                    native.PassDispatch(pass, 1, 1, 1);
                    break;
                case GpuOp.Indirect:
                    var buffer = recorded[i++];
                    native.PassDispatchIndirect(pass, buffer, (ulong)recorded[i++]);
                    break;
                case GpuOp.EndPass:
                    native.PassEnd(pass);
                    native.PassRelease(pass);
                    break;
                case GpuOp.Resolve:
                    var (queries, count, into) = (recorded[i++], (uint)recorded[i++], recorded[i++]);
                    native.EncoderResolveQuerySet(encoder, queries, 0, count, into, 0);
                    break;
                case GpuOp.Copy:
                    var (from, at, to, place, words) = (recorded[i++], (ulong)recorded[i++], recorded[i++], (ulong)recorded[i++], (ulong)recorded[i++]);
                    native.EncoderCopyBuffer(encoder, from, at * 4, to, place * 4, words * 4);
                    break;
            }
        }

        var finished = native.EncoderFinish(encoder, null);
        native.EncoderRelease(encoder);
        native.QueueSubmit(queue, 1, &finished);
        native.CommandBufferRelease(finished);
    }

    public override Func<ValueTask> Mark()
    {
        var future = native.QueueOnSubmittedWorkDone(queue, Native.Comes());
        return () =>
        {
            library.Wait(future);
            ThrowIfLost();
            return default;
        };
    }

    public override ValueTask<T> Read<T>(nint buffer, ulong size, Func<nint, T> look)
    {
        var completions = library.Complete(1, handle => library.Wait(native.BufferMapAsync(buffer, 1, 0, (nuint)size, Native.Finishes(handle))));
        ThrowIfLost();
        if (signals.Error is { } error) throw new InvalidOperationException($"WebGPU rejected the run. {error}");
        if (completions[0].Status != Native.Success) throw new DeviceLostException($"The device gave no answer. {completions[0].Message}");
        try
        {
            return new(look((nint)native.BufferGetConstMappedRange(buffer, 0, (nuint)size)));
        }
        finally
        {
            native.BufferUnmap(buffer);
        }
    }

    public override void ReleaseGroup(nint group) => native.BindGroupRelease(group);

    public override void ReleasePipeline(nint pipeline) => native.PipelineRelease(pipeline);

    public override void ReleaseLayout(nint layout) => native.BindGroupLayoutRelease(layout);

    public override void ReleasePipelineLayout(nint layout) => native.PipelineLayoutRelease(layout);

    public override void ReleaseTimestamps(nint timestamps) => native.QuerySetRelease(timestamps);

    public override void Destroy() => native.DeviceDestroy(device);

    public override void Dispose()
    {
        foreach (var one in staging)
            if (one != 0) DestroyBuffer(one);
        native.QueueRelease(queue);
        native.DeviceDestroy(device);
        native.DeviceRelease(device);

        // What the library still does for the device keeps it, and it says that it is lost when that ends.
        library.FreeLater(signalsHandle);
    }
}
