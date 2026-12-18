using System.Buffers.Binary;

namespace Il2Native.Compiler.Resident;

internal sealed record ImportResult(uint[] Headers, uint[] Metadata, uint[] Bodies, uint[] Ssa,
    uint[] Dependencies, uint[] ModuleBodies, uint[] OwnerBodies, uint[] Closure, uint[] Diagnostics, uint[] Graph, int GraphWidth,
    uint[] MethodDependencies, int DependencyWidth, uint[] Publication, uint[] Modules, int ModuleWords,
    uint[] Signatures, uint[] Origins, ReadOnlyMemory<byte> Input, uint[] MethodIds, int MethodIdWidth)
{
    internal ResidentDiagnostic? Diagnostic(int lane)
    {
        uint status = Publication[2 * lane];
        if (status == 0) return null;
        var diagnostic = ResidentDiagnostics.Catalog.GetValueOrDefault(status, ResidentDiagnostics.Unknown);
        int at = DiagnosticNames.Width * lane;
        uint token = Origins[at + 1];
        if (token == 0) return diagnostic;
        var image = PeBatch.Image(Input.Span, lane);
        return diagnostic with
        {
            Origin = new(Origins[at], token, Name(image, Origins[at + 2], Origins[at + 3]),
                Name(image, Origins[at + 4], Origins[at + 5])),
            DependencyMiss = status == ResidentFreeze.UndeclaredCall ? new(
                Origins[at + 6], Origins[at + 7], Origins[at + 8], Origins[at + 9], Origins[at + 10]) : null
        };
    }

    private static readonly System.Text.UTF8Encoding Names = new(false, true);

    private static string? Name(ReadOnlySpan<byte> image, uint start, uint length)
    {
        if (length == 0) return null;
        if ((ulong)start + length > (uint)image.Length) throw new InvalidOperationException("Invalid diagnostic name range");
        try { return Names.GetString(image.Slice((int)start, (int)length)); }
        catch (System.Text.DecoderFallbackException) { return null; }
    }

    internal byte[] Artifact(int lane)
    {
        if (Diagnostic(lane) is { } diagnostic) throw new ResidentCompilationException(diagnostic);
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
    internal const int GenericStart = 38;
    private const int EntryStatusAt = GenericStart + MetadataRows.GenericWords;
    internal const int SignatureWords = EntryStatusAt + 1;
    private static readonly RowSlot Signatures = new(2, SignatureWords, "signatures");
    private static readonly RowSlot Raw = new(3, 8, "raw");
    private static readonly RowSlot Bodies = new(4, 8, "bodies");
    private static readonly RowSlot Ssa = new(5, 8, "ssa");
    private static readonly RowSlot Dependencies = new(6, 4, "dependencies");
    private static readonly RowSlot Initializer = new(7, 8, "initializer");
    private static readonly RowSlot ModuleBodies = new(8, 8, "moduleBodies");
    private static readonly RowSlot OwnerBodies = new(9, 8, "ownerBodies");
    private static readonly RowSlot Closure = new(10, 8, "closure");
    private static readonly RowSlot Marks = new(11, 1, "marks");

    private readonly RowSlot graph, methodDependencies, registers, modules, live, exports, catalog, origins, solution, frozen, semanticIds, moduleOrder, jobs, encoded;
    private readonly int assemblyCount;
    private static readonly RowSlot Lowered = new(15, 2, "lowered");
    private static readonly RowSlot Publication = new(17, 2, "publication");
    private readonly WasmTarget? target;
    private readonly int graphCapacity, exportSlots, exportImageWords;

    private RowSlot[] Slots() => [Headers, Methods, Signatures, Raw, Bodies, Ssa, Dependencies,
        Initializer, ModuleBodies, OwnerBodies, Closure, Marks, graph, methodDependencies,
        ..(target is null ? Array.Empty<RowSlot>() : [registers, Lowered, modules, Publication, live, exports]),
        ..(assemblyCount == 0 ? Array.Empty<RowSlot>() : [catalog]),
        ..(target is null ? Array.Empty<RowSlot>() : [origins, solution, frozen, semanticIds, jobs, encoded]),
        ..(target is not null && assemblyCount != 0 ? [moduleOrder] : Array.Empty<RowSlot>())];

    private PeBatch(int count, byte[] bytes, int capacity, int maxImage, WasmTarget? target, int? outputBytes, int assemblyCount = 0)
    {
        this.assemblyCount = assemblyCount;
        if (assemblyCount != 0) catalog = new(20, checked(assemblyCount * ImageCatalog.Width), "catalog");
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
            origins = new(assemblyCount == 0 ? 20 : 21, DiagnosticNames.Width, "diagnosticOrigins");
            solution = new(origins.Id + 1, ResidentSolution.Width(capacity), "solution");
            frozen = new(solution.Id + 1, ResidentFreeze.Width, "frozen");
            semanticIds = new(frozen.Id + 1, ResidentMethodIds.Width(capacity), "semanticIds");
            jobs = new(semanticIds.Id + 1, ResidentJobs.Width, "jobs");
            encoded = new(jobs.Id + 1, ResidentWasm.FragmentWords, "encoded");
            if (assemblyCount != 0) moduleOrder = new(encoded.Id + 1,
                checked(assemblyCount * ModuleRanks.Width), "moduleOrder");
            int budget = outputBytes ?? checked(capacity * 128 + 256);
            if (budget < 4 || budget % 4 != 0) throw new ArgumentOutOfRangeException(nameof(outputBytes));
            registers = new(14, RegisterPlan.Width(capacity), "registers");
            exportSlots = directory - 1;
            exportImageWords = checked((maxImage + 3) / 4);
            exports = new(19, checked(ExportDirectory<uint, ScalarWords>.Header +
                exportSlots * ExportDirectory<uint, ScalarWords>.Stride + exportImageWords + (exportImageWords + 3) / 4), "exports");
            live = new(18, capacity, "live");
            modules = new(16, budget / 4, "modules");
        }
        Count = count;
        Bytes = bytes;
        Diagnostics = Compaction.Create(count);
    }

    internal static PeBatch Pack(byte[][] images, int? capacity = null, WasmTarget? target = null, int? outputBytes = null, int assemblyCount = 0)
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
        return new(images.Length, bytes, capacity ?? Math.Max(1, maxImage), maxImage, target, outputBytes, assemblyCount);
    }

    internal static PeBatch Link(byte[] root, IReadOnlyList<byte[]> references, WasmTarget target)
    {
        ArgumentNullException.ThrowIfNull(root);
        ArgumentNullException.ThrowIfNull(references);
        if (references.Count == 0) return Pack([root], target: target);
        return LinkBatch([[root, .. references]], target);
    }

    private static byte[] Bundle(byte[][] images)
    {
        foreach (var image in images) ArgumentNullException.ThrowIfNull(image);
        int length = images.Sum(image => image.Length);
        if (length / 14 > 0xffffff) throw new ArgumentException("Assembly set exceeds resident method key range");
        byte[] bytes = new byte[checked(length + images.Length * 12)];
        int start = 0, first = 0, directory = length;
        foreach (byte[] image in images)
        {
            image.CopyTo(bytes, start);
            BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(directory), start);
            BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(directory + 4), image.Length);
            BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(directory + 8), first);
            directory += 12;
            start += image.Length;
            first += image.Length / 14;
        }
        return bytes;
    }

    internal static PeBatch LinkBatch(byte[][][] programs, WasmTarget target)
    {
        if (programs.Length == 0 || programs[0].Length == 0 ||
            programs.Any(p => p.Length != programs[0].Length))
            throw new ArgumentException("Each lane requires a root and the same number of reference slots");
        return Pack(programs.Select(Bundle).ToArray(), target: target, assemblyCount: programs[0].Length);
    }

    internal static ReadOnlySpan<byte> Image(ReadOnlySpan<byte> arena, int lane)
    {
        int offset = BinaryPrimitives.ReadInt32LittleEndian(arena[(lane * 8)..]);
        int size = BinaryPrimitives.ReadInt32LittleEndian(arena[(lane * 8 + 4)..]);
        return arena.Slice(offset, size);
    }

    private ImageWindow<T, TOps, TSource> Root<T, TOps, TSource>(TOps op, TSource source, T zero)
        where TOps : IWordOps<T> where TSource : IByteSlice<T>, allows ref struct =>
        ImageCatalog.Window(op, source, assemblyCount, zero);

    // The only definition of import order, arguments, results and scratch reuse.
    private void Define<T, TOps, TSource, TFrame>(TFrame frame)
        where TOps : IQueueWords<T> where TSource : IByteSlice<T>, allows ref struct
        where TFrame : IRowFrame<T, TOps, TSource>, allows ref struct
    {
        if (assemblyCount != 0)
        {
            for (int i = 0; i < frame.Iterations(assemblyCount); i++)
            {
                var row = frame.WritePart(catalog, assemblyCount, i, out T part);
                ImageCatalog.Decode(frame.Words, frame.Image, assemblyCount, part, row);
            }
            frame.EndMap();
            if (target is not null)
            {
                for (int i = 0; i < frame.Iterations(assemblyCount); i++)
                {
                    var row = frame.WritePart(moduleOrder, assemblyCount, i, out T part);
                    CanonicalModules.Define(frame.Words, frame.Source(catalog), frame.Image, assemblyCount, part, row);
                }
                frame.EndMap();
            }
        }
        PeHeaders.Define(frame.Words, Root(frame.Words, frame.Image, frame.Words.Literal(0)), frame.Write(Headers));
        frame.EndMap();
        Span<T> info = frame.Write(Signatures);
        // Carry headers with metadata to keep cooperative import at eight bindings.
        var headers = frame.Read(Headers);
        headers.CopyTo(info[30..GenericStart]);
        var rootImage = Root(frame.Words, frame.Image, frame.Words.Literal(0));
        var methods = frame.Write(Methods);
        MetadataRows.Define(frame.Words, rootImage, headers, methods,
            info[..8], info[8..30], generics: info[GenericStart..EntryStatusAt]);
        info[EntryStatusAt] = TemplateImporter.EntryStatus<T, TOps, ImageWindow<T, TOps, TSource>>(
            frame.Words, rootImage, methods, info[..4]);
        frame.EndMap();
        if (target is not null)
        {
            ExportRoots.Define(frame.Workspace(exports), Root(frame.Words, frame.Image, frame.Words.Literal(0)), frame.Read(Methods), frame.Read(Signatures), exportSlots, exportImageWords);
            frame.EndMap();
        }
        EntryBody.Define(frame.Words, Root(frame.Words, frame.Image, frame.Words.Literal(0)), frame.Read(Headers), frame.Read(Methods), frame.Write(Raw));
        frame.EndMap();
        var data = frame.Read(Signatures);
        bool linked = assemblyCount != 0;
        TOps library = linked ? frame.Source(catalog) : default!;
        ImageCatalog.Record<T> main = default;
        if (linked) ImageCatalog.Read(library, frame.Words.Literal(0), main);
        var workspace = frame.Workspace(graph);
        EntrySsa.Define(workspace, graphCapacity, data[EntryStatusAt], linked ? main[ImageCatalog.Methods..ImageCatalog.Info] : frame.Read(Methods),
            data[..30], data[30..GenericStart], data[GenericStart..EntryStatusAt], frame.Read(Raw), frame.Write(Bodies), frame.Write(Ssa), target is not null,
            target is null ? default! : frame.Source(exports), frame.Image, linked, library);
        frame.EndMap();
        int parts = methodDependencies.Width / DependencyMap.Width;
        for (int i = 0; i < frame.Iterations(parts); i++)
        {
            var output = frame.WritePart(methodDependencies, parts, i, out T part);
            if (linked)
                DependencyMap.ResolveLinked(frame.Source(graph), frame.Source(catalog), frame.Image, graph.Width, part, output);
            else
                DependencyMap.Resolve(frame.Source(graph), Root(frame.Words, frame.Image, frame.Words.Literal(0)), frame.Read(Methods),
                    frame.Read(Signatures)[8..16], graph.Width, part, output);
        }
        frame.EndMap();
        DependencyMap.Join<T, TOps>(frame.Source(methodDependencies), frame.Write(Dependencies));
        frame.EndMap();

        // Each initializer lookup consumes the previous scan. Reuse the temporary
        // MethodDef slot only after its body has been decoded.
        for (int slot = 1; slot <= 2; slot++)
        {
            DependencyMethod.Define(frame.Words, Root(frame.Words, frame.Image, frame.Words.Literal(0)), frame.Read(Methods), frame.Read(Dependencies)[slot],
                frame.Write(Initializer));
            frame.EndMap();
            EntryBody.Define(frame.Words, Root(frame.Words, frame.Image, frame.Words.Literal(0)), frame.Read(Headers), frame.Read(Initializer),
                frame.Write(slot == 1 ? ModuleBodies : OwnerBodies));
            frame.EndMap();
        }
        EntryClosure.Define(frame.Words, frame.Read(Signatures)[..4], frame.Read(Bodies), frame.Read(Ssa),
            frame.Read(Dependencies), frame.Read(ModuleBodies), frame.Read(OwnerBodies), frame.Write(Closure));
        frame.EndMap();
        if (target is not null)
        {
            ResidentFreeze.Define(frame.Workspace(semanticIds), frame.Source(graph),
                linked ? frame.Source(moduleOrder) : default!, assemblyCount,
                graphCapacity, frame.Read(Closure), frame.Write(frozen));
            frame.EndMap();
            // Finish looking up diagnostic source facts before analysis.
            // Only their checked byte ranges leave the device at publication.
            var words = frame.Words;
            var source = frame.Source(graph);
            T zero = words.Literal(0), token = source.Load(words.Literal((uint)MethodDirectory.DiagnosticMethodIndex(graphCapacity)));
            var freeze = frame.Read(frozen);
            token = words.IfEqual(freeze[4], zero, token, freeze[4]);
            var identities = linked ? frame.Source(catalog) : default!;
            var (part, local) = linked ? ImageCatalog.Origin(identities, token) : (zero, token);
            var origin = frame.Write(origins);
            origin[0] = words.IfEqual(token, zero, zero, part);
            origin[1] = words.IfEqual(token, zero, zero, local);
            if (linked)
            {
                ImageCatalog.Record<T> image = default;
                ImageCatalog.Read(identities, words.Multiply(part, words.Literal(ImageCatalog.Width)), image);
                var view = new ImageWindow<T, TOps, TSource>(words, frame.Image, image[0], image[1]);
                DiagnosticNames.Define(words, view, image[0], origin[1],
                    image[ImageCatalog.Methods..ImageCatalog.Info], image[ImageCatalog.Info..ImageCatalog.Nesting], origin[2..DiagnosticNames.NameWidth]);
            }
            else
            {
                DiagnosticNames.Define(words, frame.Image, zero, origin[1],
                    frame.Read(Methods), frame.Read(Signatures)[..30], origin[2..DiagnosticNames.NameWidth]);
            }
            var (requestedAssembly, requested) = linked ? ImageCatalog.Origin(identities, freeze[6]) : (zero, freeze[6]);
            origin[6] = freeze[5];
            origin[7] = requestedAssembly;
            origin[8] = requested;
            origin[9] = freeze[7];
            origin[10] = freeze[8];
            frame.EndMap();
            ReferenceLiveness.Define(frame.Workspace(live),
                new ResidentFreeze.View<T, TOps>(frame.Source(graph), frame.Read(frozen)));
            frame.EndMap();
            ResidentSolution.Define(frame.Workspace(solution),
                new ResidentFreeze.View<T, TOps>(frame.Source(graph), frame.Read(frozen)), frame.Source(live),
                frame.Source(semanticIds));
            frame.EndMap();
            var jobRows = frame.Words;
            var selectedRoots = new ExportDirectory<T, TOps>(frame.Source(exports));
            ResidentJobs.Define(jobRows, new ResidentFreeze.View<T, TOps>(frame.Source(graph), frame.Read(frozen)),
                new ResidentSolution.View<T, TOps>(frame.Source(solution), frame.Source(semanticIds)),
                jobRows.Add(selectedRoots.HasMain, selectedRoots.Count), frame.Write(jobs));
            frame.EndMap();
            MemoryPlacement.Define(frame.Workspace(registers),
                new ResidentFreeze.View<T, TOps>(frame.Source(graph), frame.Read(frozen)), frame.Source(live),
                new ResidentSolution.View<T, TOps>(frame.Source(solution), frame.Source(semanticIds)),
                new ResidentJobs.View<T, TOps>(frame.Read(jobs)));
            frame.EndMap();
            RegisterPlan.Define(frame.Update(registers),
                new ResidentFreeze.View<T, TOps>(frame.Source(graph), frame.Read(frozen)),
                new ResidentSolution.View<T, TOps>(frame.Source(solution), frame.Source(semanticIds)),
                new ResidentJobs.View<T, TOps>(frame.Read(jobs)), frame.Write(Lowered), target.Width == AddressWidth.Bits64);
            frame.EndMap();
            WasmLayout layout = new(target.Width == AddressWidth.Bits64, target.InitialPages, target.MaximumPages,
                target.StackBase, target.StackBytes, target.Memory64 == FeaturePolicy.Required,
                target.BulkMemory == FeaturePolicy.Required, target.Exceptions == FeaturePolicy.Required);
            ResidentWasm.Encode(frame.Workspace(modules),
                new LowModule<T, TOps>(frame.Source(registers), new(frame.Source(exports)), frame.Read(Lowered)),
                layout, frame.Write(encoded));
            frame.EndMap();
            ResidentWasm.Link(frame.Update(modules), frame.Read(encoded), layout, frame.Write(Publication));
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
            Define<uint, ScalarWords, ScalarSlice, ScalarFrame>(new ScalarFrame(buffers, lane, Image(Bytes.Span, lane)));

        var scratch = buffers[Marks.Id];
        Compaction.ExecuteScalar(Diagnostics, scratch);
        return new(buffers[Headers.Id], buffers[Methods.Id], buffers[Bodies.Id], buffers[Ssa.Id],
            buffers[Dependencies.Id], buffers[ModuleBodies.Id], buffers[OwnerBodies.Id], buffers[Closure.Id],
            scratch[Diagnostics.Result..], buffers[graph.Id], graph.Width, buffers[methodDependencies.Id], methodDependencies.Width,
            target is null ? [] : buffers[Publication.Id], target is null ? [] : buffers[modules.Id], modules.Width, buffers[Signatures.Id],
            target is null ? [] : buffers[origins.Id], Bytes, target is null ? [] : buffers[semanticIds.Id], semanticIds.Width);
    }
}
