namespace Il2Native.Compiler.Resident;

internal readonly record struct RowSlot(int Id, int Width, string Name);
internal sealed record RowDispatch(int Kernel, int[] Buffers);
internal sealed record RowProgram(RowSlot[] Slots, RowShader[] Kernels, RowDispatch[] Dispatches, int Marks);

// A map reads immutable rows and publishes its outputs together. EndMap is a
// dependency boundary. Independent lanes can fuse across it on scalar hardware.
internal interface IRowFrame<T, TOps, TSource> where TSource : allows ref struct
{
    TOps Words { get; }
    TOps Workspace(RowSlot slot);
    TSource Image { get; }
    ReadOnlySpan<T> Read(RowSlot slot);
    Span<T> Write(RowSlot slot);
    void EndMap();
}

internal readonly ref struct ScalarFrame(uint[][] buffers, int lane, ReadOnlySpan<byte> image)
    : IRowFrame<uint, ScalarWords, ScalarSlice>
{
    public ScalarWords Words => default;
    public ScalarWords Workspace(RowSlot slot) => new(buffers[slot.Id], lane * slot.Width, slot.Width);
    public ScalarSlice Image { get; } = new(image);
    public ReadOnlySpan<uint> Read(RowSlot slot) => Write(slot);
    public Span<uint> Write(RowSlot slot) => buffers[slot.Id].AsSpan(lane * slot.Width, slot.Width);
    public void EndMap() { }
}

// Record binding order from the very same calls that evaluate a scalar lane.
// Only fixed sizes and symbolic values are available while constructing a program.
internal sealed class WgslFrame(RowSlot[] slots) : IRowFrame<string, WgslWords, WgslWords>
{
    private readonly List<RowShader> kernels = [];
    private readonly List<RowDispatch> dispatches = [];
    private readonly List<int> inputs = [];
    private readonly List<int> outputs = [];
    private readonly List<string[]> values = [];
    private readonly HashSet<int> available = [];
    public WgslWords Words { get; private set; } = new();
    public WgslWords Image => Words;

    public WgslWords Workspace(RowSlot slot)
    {
        Check(slot);
        if (outputs.Count != 0 || inputs.Contains(slot.Id))
            throw new InvalidOperationException("Indexed output must be first and independent");
        outputs.Add(slot.Id);
        values.Add([]);
        Words.Reserve(slot.Width);
        return Words;
    }

    private void Check(RowSlot slot)
    {
        if ((uint)slot.Id >= (uint)slots.Length || slot != slots[slot.Id] || slot.Width <= 0)
            throw new InvalidOperationException($"Unknown or incompatible slot {slot.Name}");
    }

    public ReadOnlySpan<string> Read(RowSlot slot)
    {
        Check(slot);
        if (!available.Contains(slot.Id) || outputs.Contains(slot.Id))
            throw new InvalidOperationException($"Missing or aliased input {slot.Name}");
        inputs.Add(slot.Id);
        return Words.Input(slot.Width);
    }

    public Span<string> Write(RowSlot slot)
    {
        Check(slot);
        if (inputs.Contains(slot.Id) || outputs.Contains(slot.Id))
            throw new InvalidOperationException($"Aliased output {slot.Name}");
        outputs.Add(slot.Id);
        var row = new string[slot.Width];
        values.Add(row);
        return row;
    }

    public void EndMap()
    {
        if (outputs.Count == 0) throw new InvalidOperationException("Map has no output");
        var shader = Words.FinishRows(values.ToArray());
        int kernel = kernels.FindIndex(k => k.Code == shader.Code &&
            k.InputWidths.SequenceEqual(shader.InputWidths) && k.OutputWidths.SequenceEqual(shader.OutputWidths));
        if (kernel < 0)
        {
            kernel = kernels.Count;
            kernels.Add(shader);
        }
        dispatches.Add(new(kernel, [..inputs, ..outputs]));
        available.UnionWith(outputs);
        inputs.Clear();
        outputs.Clear();
        values.Clear();
        Words = new();
    }

    internal RowProgram Finish(RowSlot marks)
    {
        Check(marks);
        if (inputs.Count != 0 || outputs.Count != 0 || marks.Width != 1 || !available.Contains(marks.Id))
            throw new InvalidOperationException("Incomplete row program");
        return new(slots, kernels.ToArray(), dispatches.ToArray(), marks.Id);
    }
}
