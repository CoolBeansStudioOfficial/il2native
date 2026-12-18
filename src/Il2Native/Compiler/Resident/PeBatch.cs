using System.Buffers.Binary;

namespace Il2Native.Compiler.Resident;

internal sealed record ImportResult(uint[] Headers, uint[] Metadata, uint[] Bodies, uint[] Ssa,
    uint[] Dependencies, uint[] ModuleBodies, uint[] OwnerBodies, uint[] Closure, uint[] Diagnostics, uint[] Graph, int GraphWidth,
    uint[] MethodDependencies, int DependencyWidth, uint[] Publication, uint[] Modules, int ModuleWords)
{
    internal byte[] Artifact(int lane)
    {
        uint status = Publication[2 * lane];
        if (status != 0) throw new NotSupportedException($"Resident compilation failed with status {status}");
        int length = checked((int)Publication[2 * lane + 1]);
        byte[] bytes = new byte[length];
        for (int i = 0; i < length; i++)
            bytes[i] = (byte)(Modules[lane * ModuleWords + i / 4] >> (8 * (i % 4)));
        return bytes;
    }
}

// One immutable upload. The directory contains only byte offsets and lengths.
// The executor discovers every PE-specific fact from the bytes on its own.
internal sealed class PeBatch
{
    internal int Count { get; }
    internal ReadOnlyMemory<byte> Bytes { get; }
    internal Compaction Diagnostics { get; }

    private static readonly RowSlot Headers = new(0, 8, "headers");
    private static readonly RowSlot Methods = new(1, 8, "methods");
    private static readonly RowSlot Signatures = new(2, 37, "signatures");
    private static readonly RowSlot Raw = new(3, 8, "raw");
    private static readonly RowSlot Bodies = new(4, 8, "bodies");
    private static readonly RowSlot Ssa = new(5, 8, "ssa");
    private static readonly RowSlot Dependencies = new(6, 4, "dependencies");
    private static readonly RowSlot Initializer = new(7, 8, "initializer");
    private static readonly RowSlot ModuleBodies = new(8, 8, "moduleBodies");
    private static readonly RowSlot OwnerBodies = new(9, 8, "ownerBodies");
    private static readonly RowSlot Closure = new(10, 8, "closure");
    private static readonly RowSlot Marks = new(11, 1, "marks");

    private readonly RowSlot graph, methodDependencies, registers, modules, live, exports;
    private static readonly RowSlot Lowered = new(15, 2, "lowered");
    private static readonly RowSlot Publication = new(17, 2, "publication");
    private readonly WasmTarget? target;
    private readonly int graphCapacity;

    private RowSlot[] Slots() => [Headers, Methods, Signatures, Raw, Bodies, Ssa, Dependencies,
        Initializer, ModuleBodies, OwnerBodies, Closure, Marks, graph, methodDependencies,
        ..(target is null ? Array.Empty<RowSlot>() : [registers, Lowered, modules, Publication, live, exports])];

    private PeBatch(int count, byte[] bytes, int capacity, int maxImage, WasmTarget? target, int? outputBytes)
    {
        if (capacity < 1) throw new ArgumentOutOfRangeException(nameof(capacity));
        graphCapacity = capacity;
        graph = new(12, MethodQueue.Width(capacity, maxImage), "graph");
        // Export roots need no call site. Every MethodDef requires at least 14 bytes.
        int directory = target is null ? 1 + capacity / 5 : Math.Min(capacity, 1 + maxImage / 14);
        methodDependencies = new(13, checked(directory * DependencyMap.Width), "methodDependencies");
        this.target = target;
        if (target is not null)
        {
            target.Validate();
            int budget = outputBytes ?? checked(capacity * 128 + 256);
            if (budget < 4 || budget % 4 != 0) throw new ArgumentOutOfRangeException(nameof(outputBytes));
            registers = new(14, RegisterPlan.Width(capacity), "registers");
            exports = new(19, checked(ExportRoots.Header + (directory - 1) * ExportRoots.Stride), "exports");
            live = new(18, capacity, "live");
            modules = new(16, budget / 4, "modules");
        }
        Count = count;
        Bytes = bytes;
        Diagnostics = Compaction.Create(count);
    }

    internal static PeBatch Pack(byte[][] images, int? capacity = null, WasmTarget? target = null, int? outputBytes = null)
    {
        ArgumentNullException.ThrowIfNull(images);
        if (images.Length == 0) throw new ArgumentException("Missing root assembly", nameof(images));
        int offset = checked(images.Length * 8);
        int size = offset;
        foreach (var image in images) size = checked(size + image.Length);
        var bytes = new byte[checked(size + 3) & ~3];
        for (int i = 0; i < images.Length; i++)
        {
            var image = images[i];
            BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(i * 8), offset);
            BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(i * 8 + 4), image.Length);
            image.CopyTo(bytes, offset);
            offset = checked(offset + image.Length);
        }
        int maxImage = images.Max(x => x.Length);
        return new(images.Length, bytes, capacity ?? Math.Max(1, maxImage), maxImage, target, outputBytes);
    }

    private ReadOnlySpan<byte> Image(int lane)
    {
        var arena = Bytes.Span;
        int offset = BinaryPrimitives.ReadInt32LittleEndian(arena[(lane * 8)..]);
        int size = BinaryPrimitives.ReadInt32LittleEndian(arena[(lane * 8 + 4)..]);
        return arena.Slice(offset, size);
    }

    // The only definition of import order, arguments, results and scratch reuse.
    private void Define<T, TOps, TSource, TFrame>(TFrame frame)
        where TOps : IQueueWords<T> where TSource : IByteSlice<T>, allows ref struct
        where TFrame : IRowFrame<T, TOps, TSource>, allows ref struct
    {
        PeHeaders.Define(frame.Words, frame.Image, frame.Write(Headers));
        frame.EndMap();
        Span<T> info = frame.Write(Signatures);
        // Carry headers with metadata to keep cooperative import at eight bindings.
        var headers = frame.Read(Headers);
        headers.CopyTo(info[29..]);
        MetadataRows.Define(frame.Words, frame.Image, headers, frame.Write(Methods),
            info[..8], info[8..29]);
        frame.EndMap();
        if (target is not null)
        {
            ExportRoots.Define(frame.Workspace(exports), frame.Image, frame.Read(Methods), frame.Read(Signatures));
            frame.EndMap();
        }
        EntryBody.Define(frame.Words, frame.Image, frame.Read(Headers), frame.Read(Methods), frame.Write(Raw));
        frame.EndMap();
        var data = frame.Read(Signatures);
        EntrySsa.Define(frame.Workspace(graph), graphCapacity, frame.Image, frame.Read(Methods), data[..29],
            data[29..], frame.Read(Raw), frame.Write(Bodies), frame.Write(Ssa), target is not null,
            target is null ? default! : frame.Source(exports));
        frame.EndMap();
        int parts = methodDependencies.Width / DependencyMap.Width;
        for (int i = 0; i < frame.Iterations(parts); i++)
        {
            var output = frame.WritePart(methodDependencies, parts, i, out T part);
            DependencyMap.Resolve(frame.Source(graph), frame.Image, frame.Read(Methods),
                frame.Read(Signatures)[8..16], graph.Width, part, output);
        }
        frame.EndMap();
        DependencyMap.Join<T, TOps>(frame.Source(methodDependencies), frame.Write(Dependencies));
        frame.EndMap();

        // Each initializer lookup consumes the previous scan. Reuse the temporary
        // MethodDef slot only after its body has been decoded.
        for (int slot = 1; slot <= 2; slot++)
        {
            DependencyMethod.Define(frame.Words, frame.Image, frame.Read(Methods), frame.Read(Dependencies)[slot],
                frame.Write(Initializer));
            frame.EndMap();
            EntryBody.Define(frame.Words, frame.Image, frame.Read(Headers), frame.Read(Initializer),
                frame.Write(slot == 1 ? ModuleBodies : OwnerBodies));
            frame.EndMap();
        }
        EntryClosure.Define(frame.Words, frame.Read(Signatures)[..4], frame.Read(Bodies), frame.Read(Ssa),
            frame.Read(Dependencies), frame.Read(ModuleBodies), frame.Read(OwnerBodies), frame.Write(Closure));
        frame.EndMap();
        if (target is not null)
        {
            ReferenceLiveness.Define(frame.Workspace(live), frame.Source(graph), graph.Width, frame.Read(Closure));
            frame.EndMap();
            RegisterPlan.Define(frame.Workspace(registers), frame.Source(graph), frame.Source(live), graph.Width,
                frame.Read(Closure), frame.Write(Lowered));
            frame.EndMap();
            ResidentWasm.Define(frame.Workspace(modules), frame.Source(registers), frame.Source(exports), frame.Image, registers.Width,
                frame.Read(Lowered), target, frame.Write(Publication));
            frame.EndMap();
        }
        frame.Write(Marks)[0] = frame.Read(target is null ? Closure : Publication)[0];
        frame.EndMap();
    }

    internal RowProgram WebGpuProgram()
    {
        var frame = new WgslFrame(Slots());
        Define<string, WgslWords, WgslWords, WgslFrame>(frame);
        return frame.Finish(Marks);
    }

    internal ImportResult ExecuteScalar()
    {
        var slots = Slots();
        var buffers = new uint[slots.Length][];
        foreach (var slot in slots)
            buffers[slot.Id] = new uint[slot == Marks ? Diagnostics.WordCount : checked(Count * slot.Width)];
        for (int lane = 0; lane < Count; lane++)
            Define<uint, ScalarWords, ScalarSlice, ScalarFrame>(new ScalarFrame(buffers, lane, Image(lane)));

        var scratch = buffers[Marks.Id];
        Compaction.ExecuteScalar(Diagnostics, scratch);
        return new(buffers[Headers.Id], buffers[Methods.Id], buffers[Bodies.Id], buffers[Ssa.Id],
            buffers[Dependencies.Id], buffers[ModuleBodies.Id], buffers[OwnerBodies.Id], buffers[Closure.Id],
            scratch[Diagnostics.Result..], buffers[graph.Id], graph.Width, buffers[methodDependencies.Id], methodDependencies.Width,
            target is null ? [] : buffers[Publication.Id], target is null ? [] : buffers[modules.Id], modules.Width);
    }
}
