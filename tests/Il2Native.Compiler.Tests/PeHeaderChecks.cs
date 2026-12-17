using System.Buffers.Binary;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using System.Text.Json;
using Il2Native.Compiler.Resident;

internal static class PeHeaderChecks
{
    private sealed record Vector(byte[] Image, uint[] Expected);

    internal static void Run(string? outputPath)
    {
        var valid = new[]
        {
            typeof(Fixture).Assembly.Location,
            typeof(Multi).Assembly.Location,
            typeof(Samples.Arithmetic).Assembly.Location
        }.Distinct(StringComparer.OrdinalIgnoreCase).Select(File.ReadAllBytes).Append(BuildPe32Plus()).ToArray();
        var vectors = valid.Select(image => new Vector(image, Oracle(image))).ToList();
        vectors.Add(Invalid([], 1));
        for (int i = 0; i < 257; i++) vectors.Add(Invalid([unchecked((byte)i)], 1));

        foreach (var image in valid)
        {
            int pe = checked((int)BinaryPrimitives.ReadUInt32LittleEndian(image.AsSpan(0x3c)));
            int optional = pe + 24;
            int optionalSize = BinaryPrimitives.ReadUInt16LittleEndian(image.AsSpan(pe + 20));
            int magic = BinaryPrimitives.ReadUInt16LittleEndian(image.AsSpan(optional));
            int directories = optional + (magic == 0x20b ? 112 : 96);
            int cliDirectory = directories + 14 * 8;

            byte[] truncated = image[..Math.Min(image.Length, pe + 10)];
            vectors.Add(Invalid(truncated, 1));

            byte[] badDos = (byte[])image.Clone();
            badDos[0] = 0;
            vectors.Add(Invalid(badDos, 1));

            byte[] badCoff = (byte[])image.Clone();
            badCoff[pe] ^= 0xff;
            vectors.Add(Invalid(badCoff, 1));

            byte[] badSection = (byte[])image.Clone();
            int sectionStart = pe + 24 + optionalSize;
            BinaryPrimitives.WriteUInt32LittleEndian(badSection.AsSpan(sectionStart + 20), uint.MaxValue);
            vectors.Add(Invalid(badSection, 2));

            byte[] badCli = (byte[])image.Clone();
            BinaryPrimitives.WriteUInt32LittleEndian(badCli.AsSpan(cliDirectory), uint.MaxValue);
            vectors.Add(Invalid(badCli, 2));

            byte[] badMetadata = (byte[])image.Clone();
            int cli = (int)Oracle(image)[3];
            vectors.Add(Invalid(image[..(cli + 71)], 2));
            vectors.Add(new(image, Oracle(image)));
            byte[] badLength = (byte[])image.Clone();
            BinaryPrimitives.WriteUInt32LittleEndian(badLength.AsSpan(cli), 71);
            vectors.Add(Invalid(badLength, 2));
            byte[] noSections = (byte[])image.Clone();
            BinaryPrimitives.WriteUInt16LittleEndian(noSections.AsSpan(pe + 6), 0);
            vectors.Add(Invalid(noSections, 2));
            int metadata = (int)Oracle(image)[4];
            byte[] invalidSignature = (byte[])image.Clone();
            invalidSignature[metadata] ^= 1;
            vectors.Add(Invalid(invalidSignature, 3));
            vectors.Add(Invalid(image[..(metadata + 19)], 3));
            BinaryPrimitives.WriteUInt32LittleEndian(badMetadata.AsSpan(cli + 8), uint.MaxValue);
            vectors.Add(Invalid(badMetadata, 3));

            // Directory end arithmetic must reject wraparound as an invalid metadata directory.
            byte[] overflowingMetadata = (byte[])image.Clone();
            BinaryPrimitives.WriteUInt32LittleEndian(overflowingMetadata.AsSpan(cli + 8), 0xfffffff0);
            BinaryPrimitives.WriteUInt32LittleEndian(overflowingMetadata.AsSpan(cli + 12), 0x100);
            vectors.Add(Invalid(overflowingMetadata, 3));

            if (optionalSize < 96) throw new Exception("Unexpected short optional header in fixture");
        }

        var expected = vectors.SelectMany(vector => vector.Expected).ToArray();
        var batch = PeBatch.Pack(vectors.Select(vector => vector.Image).ToArray());
        if (batch.Count != vectors.Count || batch.Bytes.Length == 0)
            throw new Exception("PE arena has an invalid packed layout");
        var actual = batch.ExecuteScalar();
        if (!actual.SequenceEqual(expected))
        {
            int mismatch = Enumerable.Range(0, expected.Length).First(i => actual[i] != expected[i]);
            throw new Exception($"PE header row {mismatch / 8}, word {mismatch % 8}: expected {expected[mismatch]}, got {actual[mismatch]}");
        }

        var failed = Enumerable.Range(0, batch.Count).Where(i => expected[i * 8] != 0).Select(i => (uint)i).ToArray();
        uint[] diagnostics = new uint[batch.Count + 1];
        diagnostics[0] = (uint)failed.Length;
        failed.CopyTo(diagnostics, 1);
        if (!batch.CompactDiagnostics(actual).SequenceEqual(diagnostics))
            throw new Exception("Header errors lost their source order");
        Console.WriteLine($"PASS: {batch.Count} PE/CLI rows, {failed.Length} ordered diagnostics.");
        if (outputPath is not null)
        {
            var options = new JsonSerializerOptions(JsonSerializerDefaults.Web);
            options.Converters.Add(new System.Text.Json.Serialization.JsonStringEnumConverter());
            var d = batch.Diagnostics;
            var plan = new { d.Count, d.WordCount, d.Result, d.Steps };
            var vector = new { plan, arena = batch.Bytes.ToArray(), expected, diagnostics };
            File.WriteAllText(outputPath, JsonSerializer.Serialize(vector, options));
        }
    }

    private static byte[] BuildPe32Plus()
    {
        var metadata = new MetadataBuilder();
        metadata.AddModule(0, metadata.GetOrAddString("Wide.dll"),
            metadata.GetOrAddGuid(new Guid("67bd104a-e83a-4ea9-94b3-a672c8ff1ab9")), default, default);
        metadata.AddAssembly(metadata.GetOrAddString("Wide"), new Version(1, 0, 0, 0),
            default, default, 0, System.Reflection.AssemblyHashAlgorithm.None);
        metadata.AddTypeDefinition(0, default, metadata.GetOrAddString("<Module>"), default,
            MetadataTokens.FieldDefinitionHandle(1), MetadataTokens.MethodDefinitionHandle(1));
        var builder = new ManagedPEBuilder(new PEHeaderBuilder(machine: Machine.Amd64,
            imageCharacteristics: Characteristics.ExecutableImage | Characteristics.Dll),
            new MetadataRootBuilder(metadata), new BlobBuilder(),
            deterministicIdProvider: _ => new BlobContentId(Guid.Empty, 1));
        var image = new BlobBuilder();
        builder.Serialize(image);
        var bytes = image.ToArray();
        using var reader = new PEReader(new MemoryStream(bytes));
        if (reader.PEHeaders.PEHeader?.Magic != PEMagic.PE32Plus)
            throw new Exception("Expected a PE32+ fixture");
        return bytes;
    }

    private static Vector Invalid(byte[] image, uint status)
    {
        var row = new uint[8];
        row[0] = status;
        return new(image, row);
    }

    private static uint[] Oracle(byte[] image)
    {
        using var pe = new PEReader(new MemoryStream(image, writable: false));
        var headers = pe.PEHeaders;
        var cli = headers.CorHeader ?? throw new BadImageFormatException("No CLI header");
        return [
            0, checked((uint)(headers.PEHeaderStartOffset + headers.CoffHeader.SizeOfOptionalHeader)),
            checked((uint)headers.CoffHeader.NumberOfSections), checked((uint)headers.CorHeaderStartOffset),
            checked((uint)headers.MetadataStartOffset), checked((uint)headers.MetadataSize),
            unchecked((uint)cli.EntryPointTokenOrRelativeVirtualAddress), (uint)cli.Flags
        ];
    }
}
