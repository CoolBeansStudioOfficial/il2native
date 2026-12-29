namespace Canopy.WebGpu;

/// <summary>
/// What the back end asks of one opened WebGPU device. A native library answers it (<see cref="NativeGpu"/>), and so does a
/// browser (<see cref="BrowserGpu"/>). What takes time is asked for as a task, which a native library has finished when it
/// returns it. Handles stand for objects of the device and mean nothing to anyone else.
/// </summary>
abstract class GpuApi : IDisposable
{
    /// <summary>What the device said, at times of its own choosing, when it was lost.</summary>
    public abstract string? Lost { get; }

    /// <summary>What the device last found wrong, since <see cref="ClearError"/>.</summary>
    public abstract string? Error { get; }

    public abstract void ClearError();

    /// <summary>The most bytes that one binding may show of a buffer.</summary>
    public abstract ulong MaxBinding { get; }

    /// <summary>How many storage buffers one kernel may have.</summary>
    public abstract int MaxStorageBuffers { get; }

    public abstract ulong MaxBufferSize { get; }

    /// <summary>What a binding's place in a buffer must be a multiple of, in bytes.</summary>
    public abstract uint Alignment { get; }

    /// <summary>Whether the threads of a subgroup can work together, and there are enough of them.</summary>
    public abstract bool HasSubgroups { get; }

    /// <summary>Whether it can sort by a digit in one pass: subgroups and enough workgroup memory.</summary>
    public virtual bool SweepsDigits => false;

    /// <summary>
    /// Whether the sort takes the form for subgroups of 16 to 64 threads. Through Vulkan it is that where a subgroup may have more than 32: on an RTX 4070 SUPER, whose have 32, the other
    /// one takes 1.60 ms for four passes over 10 million rows and this one 1.75. Through D3D12, which browsers on Windows use, it is the other way around: 1.97 and 1.43 (2026-12-28).
    /// </summary>
    public virtual bool HasWideSubgroups => false;

    /// <summary>Whether the adapter says that it shares the processor's memory. Browsers do not say.</summary>
    public virtual bool IsIntegrated => false;

    /// <summary>The same, or that nobody knows. A browser does not say what kind of card it has.</summary>
    public virtual bool MayBeSlow => IsIntegrated;

    public abstract bool HasTimestamps { get; }

    /// <summary>For tests: how many kernels were translated at the same time by threads of Canopy's own, at the most.</summary>
    public virtual int MostTranslatedAtOnce => 0;

    /// <summary>What tells this card and its driver from others, if answers about them may be kept.</summary>
    public virtual string? Identity => null;

    /// <summary>What was remembered under a name, or nothing.</summary>
    public virtual byte[]? Recall(string name) => null;

    public virtual void Remember(string name, byte[] value) { }

    /// <summary>A layout of storage buffers, each written or only read, at a fixed place or one given with each use.</summary>
    public abstract nint Layout((int Type, bool IsDynamic)[] bindings);

    public abstract nint PipelineLayout(nint first, nint second);

    /// <summary>Has the driver translate kernels. Throws if one is rejected.</summary>
    public abstract ValueTask<nint[]> Pipelines(IReadOnlyList<string> texts, nint layout);

    public abstract nint NewBuffer(ulong size, ulong usage);

    public abstract void DestroyBuffer(nint buffer);

    /// <summary>Writes whole words, before anything that is submitted later.</summary>
    public abstract void Write(nint buffer, ulong offset, ReadOnlySpan<byte> bytes);

    public abstract nint Group(nint layout, ReadOnlySpan<(nint Buffer, ulong Offset, ulong Size)> buffers);

    public abstract nint Timestamps(uint count);

    /// <summary>Records what <see cref="GpuOp"/>s say and gives it to the queue, all at once.</summary>
    public abstract void Submit(ReadOnlySpan<nint> recorded);

    /// <summary>What to wait with until the card has done all that the queue has been given so far.</summary>
    public abstract Func<ValueTask> Mark();

    /// <summary>Waits for a buffer that was made to be read, and looks at its bytes, which are there only while looking.</summary>
    public abstract ValueTask<T> Read<T>(nint buffer, ulong size, Func<nint, T> look);

    public abstract void ReleaseGroup(nint group);

    public abstract void ReleasePipeline(nint pipeline);

    public abstract void ReleaseLayout(nint layout);

    public abstract void ReleasePipelineLayout(nint layout);

    public abstract void ReleaseTimestamps(nint timestamps);

    /// <summary>Takes the device away, as if it were lost.</summary>
    public abstract void Destroy();

    public abstract void Dispose();
}

/// <summary>
/// What is recorded for one submission: each operation followed by what it needs. Both implementations read it, and the browser
/// gets it in one message, as words of 32 bits. So <c>canopy-webgpu.js</c> has the same numbers.
/// </summary>
enum GpuOp
{
    /// <summary>The first of the two timestamps written around the pass, or -1, and the set they are in.</summary>
    BeginPass,

    /// <summary>A pipeline.</summary>
    Pipeline,

    /// <summary>The first group, and the place in bytes of the binding whose place is given with each use.</summary>
    First,

    /// <summary>The second group.</summary>
    Second,

    /// <summary>One group of threads.</summary>
    Dispatch,

    /// <summary>A buffer, and the place in bytes in it that says how many groups of threads.</summary>
    Indirect,

    EndPass,

    /// <summary>A set of timestamps, how many of them, and the buffer they go to.</summary>
    Resolve,

    /// <summary>A buffer and a word in it, another buffer and a word in it, and how many words.</summary>
    Copy,
}

/// <summary>Kinds of bindings, as <c>webgpu.h</c> numbers them.</summary>
static class GpuBinding
{
    public const int Storage = 3, ReadOnlyStorage = 4;
}
