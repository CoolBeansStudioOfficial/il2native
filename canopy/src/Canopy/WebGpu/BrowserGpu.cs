using Canopy.Parallel;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.JavaScript;
using System.Runtime.Versioning;

namespace Canopy.WebGpu;

/// <summary>
/// A device of the browser that Canopy runs in as WebAssembly, asked through <c>canopy-webgpu.js</c>. Handles are numbers that
/// are given here and remembered there, so that nothing has to be answered but what takes time.
/// </summary>
[SupportedOSPlatform("browser")]
sealed partial class BrowserGpu : GpuApi
{
    const string Module = "canopy-webgpu";

    readonly int id;
    readonly ulong maxBinding, maxBufferSize;
    readonly int maxStorageBuffers;
    readonly uint alignment;
    readonly bool hasSubgroups, hasTimes, sweepsDigits, hasWideSubgroups;
    int handles;

    /// <summary>Where what was read is looked at.</summary>
    byte[] read = [];

    BrowserGpu(int id)
    {
        this.id = id;
        var limits = Script.Limits(id);
        (maxBinding, maxStorageBuffers, maxBufferSize, alignment) = ((ulong)limits[0], (int)limits[1], (ulong)limits[2], (uint)limits[3]);
        (hasSubgroups, hasTimes, sweepsDigits, hasWideSubgroups) = (limits[4] != 0, limits[5] != 0, limits[6] != 0, limits[7] != 0);
    }

    /// <summary>Loads the script, which is part of this assembly, so that a host has nothing to serve for it.</summary>
    public static async Task LoadAsync()
    {
        using var stream = typeof(BrowserGpu).Assembly.GetManifestResourceStream("canopy-webgpu.js")!;
        using var text = new StreamReader(stream);
        await JSHost.ImportAsync(Module, "data:text/javascript;charset=utf-8," + Uri.EscapeDataString(await text.ReadToEndAsync()));
    }

    /// <summary>The name of the adapter that is given for a preference, or nothing if there is none, or only one in software.</summary>
    public static Task<string> DescribeAsync(string preference) => Script.Describe(preference);

    public static async ValueTask<GpuApi> OpenAsync(string preference)
    {
        var id = Script.Next();
        var problem = await Script.Open(id, preference);
        if (problem.Length > 0) throw new DeviceLostException($"The device could not be opened. {problem}");
        return new BrowserGpu(id);
    }

    public override string? Lost => Script.Lost(id) is { Length: > 0 } lost ? lost : null;

    public override string? Error => Script.Error(id) is { Length: > 0 } error ? error : null;

    public override void ClearError() => Script.ClearError(id);

    public override bool SweepsDigits => sweepsDigits;

    public override bool HasWideSubgroups => hasWideSubgroups;

    public override bool MayBeSlow => true;

    public override ulong MaxBinding => maxBinding;

    public override int MaxStorageBuffers => maxStorageBuffers;

    public override ulong MaxBufferSize => maxBufferSize;

    public override uint Alignment => alignment;

    public override bool HasSubgroups => hasSubgroups;

    public override bool HasTimestamps => hasTimes;

    public override nint Layout((int Type, bool IsDynamic)[] bindings)
    {
        var handle = ++handles;
        Script.Layout(id, handle, [.. bindings.Select(b => b.Type)], [.. bindings.Select(b => b.IsDynamic ? 1 : 0)]);
        return handle;
    }

    public override nint PipelineLayout(nint first, nint second)
    {
        var handle = ++handles;
        Script.PipelineLayout(id, handle, (int)first, (int)second);
        return handle;
    }

    public override async ValueTask<nint[]> Pipelines(IReadOnlyList<string> texts, nint layout)
    {
        var first = handles + 1;
        handles += texts.Count;
        var problem = await Script.Pipelines(id, first, [.. texts], (int)layout);
        ThrowIfLost();
        if (problem.Length > 0) throw new InvalidOperationException($"A kernel was rejected. {problem}");
        return [.. Enumerable.Range(first, texts.Count).Select(h => (nint)h)];
    }

    public override nint NewBuffer(ulong size, ulong usage)
    {
        var handle = ++handles;
        Script.Buffer(id, handle, size, (int)usage);
        return handle;
    }

    public override void DestroyBuffer(nint buffer) => Script.DestroyBuffer(id, (int)buffer);

    public override void Write(nint buffer, ulong offset, ReadOnlySpan<byte> bytes) =>
        // The script only reads them.
        Script.Write(id, (int)buffer, offset, MemoryMarshal.CreateSpan(ref MemoryMarshal.GetReference(bytes), bytes.Length));

    public override nint Group(nint layout, ReadOnlySpan<(nint Buffer, ulong Offset, ulong Size)> buffers)
    {
        var handle = ++handles;
        var of = new int[buffers.Length];
        var places = new double[2 * buffers.Length];
        for (var i = 0; i < buffers.Length; i++) (of[i], places[2 * i], places[2 * i + 1]) = ((int)buffers[i].Buffer, buffers[i].Offset, buffers[i].Size);
        Script.Group(id, handle, (int)layout, of, places);
        return handle;
    }

    public override nint Timestamps(uint count)
    {
        var handle = ++handles;
        Script.Timestamps(id, handle, (int)count);
        return handle;
    }

    /// <summary>The whole recording goes over at once. A <see cref="nint"/> has 32 bits here.</summary>
    public override void Submit(ReadOnlySpan<nint> recorded) =>
        Script.Submit(id, MemoryMarshal.Cast<nint, int>(MemoryMarshal.CreateSpan(ref MemoryMarshal.GetReference(recorded), recorded.Length)));

    public override Func<ValueTask> Mark()
    {
        var mark = Script.Mark(id);
        return async () =>
        {
            var problem = await Script.Reached(id, mark);
            ThrowIfLost();
            if (problem.Length > 0) throw new DeviceLostException($"The device gave no answer. {problem}");
        };
    }

    public override async ValueTask<T> Read<T>(nint buffer, ulong size, Func<nint, T> look)
    {
        var problem = await Script.Map(id, (int)buffer, size);
        ThrowIfLost();
        if (Error is { } error) throw new InvalidOperationException($"WebGPU rejected the run. {error}");
        if (problem.Length > 0) throw new DeviceLostException($"The device gave no answer. {problem}");
        if (read.Length < (int)size) read = GC.AllocateUninitializedArray<byte>((int)size, pinned: true);
        Script.TakeMapped(id, (int)buffer, read.AsSpan(0, (int)size));
        return look(Marshal.UnsafeAddrOfPinnedArrayElement(read, 0));
    }

    void ThrowIfLost()
    {
        if (Lost is { } message) throw new DeviceLostException(message);
    }

    public override void ReleaseGroup(nint group) => Script.Release(id, (int)group);

    public override void ReleasePipeline(nint pipeline) => Script.Release(id, (int)pipeline);

    public override void ReleaseLayout(nint layout) => Script.Release(id, (int)layout);

    public override void ReleasePipelineLayout(nint layout) => Script.Release(id, (int)layout);

    public override void ReleaseTimestamps(nint timestamps) => Script.ReleaseTimestamps(id, (int)timestamps);

    public override void Destroy() => Script.Destroy(id);

    public override void Dispose() => Script.Close(id);

    static partial class Script
    {
        [JSImport("describe", Module)]
        public static partial Task<string> Describe(string preference);

        [JSImport("next", Module)]
        public static partial int Next();

        [JSImport("open", Module)]
        public static partial Task<string> Open(int device, string preference);

        [JSImport("limits", Module)]
        public static partial double[] Limits(int device);

        [JSImport("lost", Module)]
        public static partial string Lost(int device);

        [JSImport("error", Module)]
        public static partial string Error(int device);

        [JSImport("clearError", Module)]
        public static partial void ClearError(int device);

        [JSImport("layout", Module)]
        public static partial void Layout(int device, int handle, int[] types, int[] isDynamic);

        [JSImport("pipelineLayout", Module)]
        public static partial void PipelineLayout(int device, int handle, int first, int second);

        [JSImport("pipelines", Module)]
        public static partial Task<string> Pipelines(int device, int first, string[] texts, int layout);

        [JSImport("buffer", Module)]
        public static partial void Buffer(int device, int handle, double size, int usage);

        [JSImport("destroyBuffer", Module)]
        public static partial void DestroyBuffer(int device, int handle);

        [JSImport("write", Module)]
        public static partial void Write(int device, int buffer, double offset, [JSMarshalAs<JSType.MemoryView>] Span<byte> bytes);

        [JSImport("group", Module)]
        public static partial void Group(int device, int handle, int layout, int[] buffers, double[] places);

        [JSImport("timestamps", Module)]
        public static partial void Timestamps(int device, int handle, int count);

        [JSImport("submit", Module)]
        public static partial void Submit(int device, [JSMarshalAs<JSType.MemoryView>] Span<int> recorded);

        [JSImport("mark", Module)]
        public static partial int Mark(int device);

        [JSImport("reached", Module)]
        public static partial Task<string> Reached(int device, int mark);

        [JSImport("map", Module)]
        public static partial Task<string> Map(int device, int buffer, double size);

        [JSImport("takeMapped", Module)]
        public static partial void TakeMapped(int device, int buffer, [JSMarshalAs<JSType.MemoryView>] Span<byte> into);

        [JSImport("release", Module)]
        public static partial void Release(int device, int handle);

        [JSImport("releaseTimestamps", Module)]
        public static partial void ReleaseTimestamps(int device, int handle);

        [JSImport("destroy", Module)]
        public static partial void Destroy(int device);

        [JSImport("close", Module)]
        public static partial void Close(int device);
    }
}
