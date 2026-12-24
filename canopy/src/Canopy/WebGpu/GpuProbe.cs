using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace Canopy.WebGpu;

/// <summary>
/// Whether a device computes right what it sees through many bindings. One NVIDIA driver (610.71, Vulkan, on an RTX 5070 Laptop) gives
/// wrong running totals in a fold then, whatever <see cref="Windows.In"/> writes: branches, a choice without them or both. So before the first
/// run of a device that would need more than one window, it runs the kernel that showed it, as it was generated, on 65 rows whose right answer
/// is known. A device that fails gets one window.
/// </summary>
sealed partial class GpuSession
{
    const int ProbeBits = 19, ProbeRows = 65;

    // Where the words of the probe are in its heap: what is carried to it, its two columns, and its two results.
    const int Carried = 0, Kinds = 8, Protected = 32, Rows = 128, Before = 256, End = Before + 2 * ProbeRows;

    static readonly string Probe = ReadProbe();

    bool? seesWindows;

    /// <summary>For tests: the card computes the probe wrong. Set it before the first run.</summary>
    public bool FailsProbe { get; set; }

    /// <summary>What the probe said, if the card has run it.</summary>
    public bool? Probed => seesWindows;

    static string ReadProbe()
    {
        using var stream = typeof(GpuSession).Assembly.GetManifestResourceStream("probe.wgsl")!;
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    /// <summary>Whether the device may have more than one window. The answer is found once, and kept where kernels are kept.</summary>
    public async ValueTask<bool> SeesWindows()
    {
        if (FailsProbe) return (seesWindows = false).Value;
        if (seesWindows is { } known) return known;
        var name = api.Identity is { } identity ? $"windows-{Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(identity + Probe)))}" : null;
        if (name is not null && api.Recall(name) is [var kept]) return (seesWindows = kept != 0).Value;
        var answer = await RunProbe();
        if (name is not null) api.Remember(name, [(byte)(answer ? 1 : 0)]);
        return (seesWindows = answer).Value;
    }

    async ValueTask<bool> RunProbe()
    {
        var windows = Math.Min(Windows.Most, api.MaxStorageBuffers - Windows.FirstBinding);
        const ulong Window = 4UL << ProbeBits;

        // What the kinds do to a row, and so what every row has before it: three bytes if the row before is inside, or else one.
        var (words, expected) = (new int[End], new int[End - Rows]);
        var (inside, total) = (false, 0);
        for (var i = 0; i < ProbeRows; i++)
        {
            var kind = i * 7 / 3 % 3;
            words[Kinds + i / 4] |= kind << (8 * (i % 4));
            words[Protected + i] = -1;
            expected[i] = i;
            expected[Before - Rows + 2 * i] = total;
            total += inside ? 3 : 1;
            inside = kind == 1 || (kind != 2 && inside);
        }

        // The state says how many rows there are and where the columns are, and the script where the state says what is carried.
        var state = new uint[64];
        (state[19], state[29], state[41], state[43], state[45], state[50]) = (ProbeRows, Kinds, Protected, Rows, Before, Carried);
        uint[] script = [0, 50];
        var layout = api.Layout([(GpuBinding.Storage, false), (GpuBinding.Storage, false), (GpuBinding.ReadOnlyStorage, true), .. Enumerable.Repeat((GpuBinding.Storage, false), windows - 1)]);
        var pipelineLayout = api.PipelineLayout(layout, secondLayout);
        var pipeline = (await api.Pipelines([Windows.In(Probe, windows, ProbeBits)], pipelineLayout))[0];
        var buffers = new List<nint>();
        nint Made(ulong size, ulong usage)
        {
            var buffer = api.NewBuffer(size, usage);
            buffers.Add(buffer);
            return buffer;
        }

        var heapBuffer = Made(Window * (ulong)windows, Storage | CopySource | CopyTarget);
        var (stateBuffer, scriptBuffer) = (Made((ulong)state.Length * 4, Storage | CopyTarget), Made(256, Storage | CopyTarget));
        var (other, target) = (Made(256, Storage), Made((ulong)expected.Length * 4, MapRead | CopyTarget));
        api.Write(heapBuffer, 0, MemoryMarshal.AsBytes(words.AsSpan()));
        api.Write(stateBuffer, 0, MemoryMarshal.AsBytes(state.AsSpan()));
        api.Write(scriptBuffer, 0, MemoryMarshal.AsBytes(script.AsSpan()));
        var first = api.Group(layout,
        [
            (heapBuffer, 0, Window), (stateBuffer, 0, (ulong)state.Length * 4), (scriptBuffer, 0, 8),
            .. Enumerable.Range(1, windows - 1).Select(i => (heapBuffer, (ulong)i * Window, Window)),
        ]);
        var second = api.Group(secondLayout, [(other, 0, 256)]);
        recorded.Clear();
        Record(GpuOp.BeginPass, -1, times);
        Record(GpuOp.Pipeline, pipeline);
        Record(GpuOp.First, first, 0);
        Record(GpuOp.Second, second);
        Record(GpuOp.Dispatch);
        Record(GpuOp.EndPass);
        Record(GpuOp.Copy, heapBuffer, Rows, target, 0, expected.Length);
        api.Submit(CollectionsMarshal.AsSpan(recorded));
        recorded.Clear();
        var right = await api.Read(target, (ulong)expected.Length * 4, bytes => Matches(bytes, expected));
        api.ReleaseGroup(first);
        api.ReleaseGroup(second);
        api.ReleasePipeline(pipeline);
        api.ReleasePipelineLayout(pipelineLayout);
        api.ReleaseLayout(layout);
        foreach (var buffer in buffers) api.DestroyBuffer(buffer);
        return right;
    }

    static unsafe bool Matches(nint bytes, int[] expected) => new ReadOnlySpan<int>((void*)bytes, expected.Length).SequenceEqual(expected);
}
