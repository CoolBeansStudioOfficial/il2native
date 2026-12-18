using System.Buffers.Binary;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using System.Text.Json;
using Il2Native.Compiler.Resident;

internal static class PeHeaderChecks
{
    internal const int GraphBudget = 1024;
    private sealed record Vector(byte[] Image, uint[] Expected, uint[] Metadata, uint[] Bodies,
        uint[] Dependencies, uint[] Closure, uint[] ModuleBodies, uint[] OwnerBodies, uint[]? Summary = null);

    internal static void Run(string? outputPath)
    {
        var maps = RowMapChecks.Run();
        var valid = new[]
        {
            typeof(Fixture).Assembly.Location,
            typeof(Multi).Assembly.Location,
            typeof(Samples.Arithmetic).Assembly.Location
        }.Distinct(StringComparer.OrdinalIgnoreCase).Select(File.ReadAllBytes).Append(BuildPe32Plus()).ToArray();
        var vectors = valid.Select(FixtureVector).ToList();
        vectors.Add(Valid(EntryImages.Build(42, false)));
        var genericLanes = new Dictionary<int, byte[]>();
        foreach (bool wide in new[] { false, true })
        {
            var image = EntryImages.Build(42, wide, genericMetadata: true);
            genericLanes.Add(vectors.Count, image);
            vectors.Add(Valid(image));
        }
        foreach (var (rid, instantiation, status) in new (byte, byte[], uint)[]
        {
            (1, [0x0a, 1, 8], IntegerGraph.Unsupported), // Local MethodDef parent.
            (2, [0x0a, 1, 8], IntegerGraph.Unsupported), // MemberRef parent.
            (3, [0x0a, 1, 8], IntegerGraph.Unsupported), // Same local definition, different substitution.
            (4, [0x0a, 1, 8], IntegerGraph.Invalid),     // Absent MethodSpec row.
            (1, [0x07, 1, 8], IntegerGraph.Invalid),     // Non-instantiation signature.
            (1, [0x0a, 2, 8], IntegerGraph.Invalid),     // Truncated argument sequence.
            (1, [0x0a, 2, 8, 10], IntegerGraph.Invalid), // Definition has only one type parameter.
            (1, [0x0a, 1], IntegerGraph.Invalid),        // No argument bytes.
            (1, [0x0a, 1, 1], IntegerGraph.Invalid),     // Void is not an argument.
            (1, [0x0a, 1, 8, 10], IntegerGraph.Invalid), // Trailing type after a complete unary substitution.
            (1, [0x0a, 1, 0x1d, 8], IntegerGraph.Unsupported), // Array binding remains symbolic.
            (1, [0x0a, 1, 0x1e, 0], IntegerGraph.Unsupported), // No method parameter in the caller.
            (1, [0x0a, 0x80, 1, 8], IntegerGraph.Invalid) // Noncanonical encoded arity.
        })
            vectors.Add(Rejected(Valid(EntryImages.Build(42, wideHeaps: rid == 2,
                instructions: [0x28, rid, 0, 0, 0x2b, 0x2a], genericMetadata: true, methodSpec: instantiation)), status));
        vectors.Add(Rejected(Valid(EntryImages.Build(42, false,
            instructions: [0x28, 1, 0, 0, 0x2b, 0x2a], genericMetadata: true,
            useNonGenericOwner: true)), IntegerGraph.Invalid));
        var exceptionInputs = new List<byte[]>();
        var exceptionArgs = new List<uint>();
        var exceptionAnswers = new List<uint>();
        foreach (int padding in new[] { 0, 260 })
        foreach (var kind in Enum.GetValues<ExceptionRegionKind>())
        {
            var image = EntryImages.Build(42, false, exceptionPadding: padding, exceptionKind: kind);
            var sample = Valid(image);
            using var pe = new PEReader(new MemoryStream(image));
            var md = pe.GetMetadataReader();
            var entry = md.GetMethodDefinition(MetadataTokens.MethodDefinitionHandle((int)(sample.Expected[6] & 0xffffff)));
            var section = pe.GetMethodBody(entry.RelativeVirtualAddress).ExceptionRegions.Single();
            int aligned = (int)((sample.Bodies[2] + sample.Bodies[3] + 3) & ~3u);
            bool fat = (image[aligned] & 0x40) != 0;
            if (fat != (padding != 0) || section.Kind != kind || section.TryLength <= padding)
                throw new Exception("Unexpected exception region fixture");
            uint argument = kind switch
            {
                ExceptionRegionKind.Catch => (uint)MetadataTokens.GetToken(section.CatchType),
                ExceptionRegionKind.Filter => (uint)section.FilterOffset,
                _ => 0
            };
            var region = MethodSections.ReadClause<uint, ScalarWords, ScalarSlice>(default,
                new ScalarSlice(image), (uint)(aligned + 4), fat ? 1u : 0u);
            if (region != ((uint)kind, (uint)section.TryOffset, (uint)section.TryLength,
                (uint)section.HandlerOffset, (uint)section.HandlerLength, argument))
                throw new Exception("Resident exception clause disagreed with PEReader");
            var runtime = new System.Runtime.Loader.AssemblyLoadContext(null, isCollectible: true);
            try
            {
                using var stream = new MemoryStream(image, writable: false);
                var method = runtime.LoadFromStream(stream).EntryPoint ?? throw new Exception("Missing exception fixture entry");
                if (method.Invoke(null, null) is not int executionResult || executionResult != 42)
                    throw new Exception("Exception fixture did not execute correctly under .NET");
            }
            finally { runtime.Unload(); }
            if (kind == ExceptionRegionKind.Finally)
            {
                uint instructions = (uint)padding + 5, last = sample.Bodies[3] - 1;
                vectors.Add(sample with
                {
                    Summary = [0, 3, 1, instructions, 0, instructions, instructions - 1, last],
                    Dependencies = [0, 0, 0, 0x02000001],
                    Closure = [0, 3, sample.Expected[6], 0x02000001, 1, instructions, 0, last]
                });
            }
            else vectors.Add(Rejected(sample, IntegerSignatures.Unsupported));
            exceptionInputs.Add(image);
            exceptionArgs.AddRange([(uint)(aligned + 4), fat ? 1u : 0u]);
            exceptionAnswers.AddRange([(uint)kind, (uint)section.TryOffset, (uint)section.TryLength,
                (uint)section.HandlerOffset, (uint)section.HandlerLength, argument]);

            var brokenChain = image.ToArray();
            brokenChain[aligned] |= 0x80; // The next header exists but has zero size.
            vectors.Add(Rejected(sample with { Image = brokenChain, Bodies = [7, 0, 0, 0, 0, 0, 0, 0] }, 7));
            var shortSection = image.ToArray();
            shortSection[aligned + 1]--;
            vectors.Add(Rejected(sample with { Image = shortSection, Bodies = [7, 0, 0, 0, 0, 0, 0, 0] }, 7));
            var longHandler = image.ToArray();
            if (fat) BinaryPrimitives.WriteUInt32LittleEndian(longHandler.AsSpan(aligned + 20), uint.MaxValue);
            else longHandler[aligned + 11] = byte.MaxValue;
            vectors.Add(Rejected(sample with { Image = longHandler, Bodies = [7, 0, 0, 0, 0, 0, 0, 0] }, 7));
            var overlap = image.ToArray();
            if (fat) BinaryPrimitives.WriteUInt32LittleEndian(overlap.AsSpan(aligned + 16), (uint)section.TryOffset);
            else BinaryPrimitives.WriteUInt16LittleEndian(overlap.AsSpan(aligned + 9), (ushort)section.TryOffset);
            vectors.Add(Rejected(sample with { Image = overlap, Bodies = [7, 0, 0, 0, 0, 0, 0, 0] }, 7));
            if (kind == ExceptionRegionKind.Filter)
            {
                foreach (int endpoint in new[] { section.HandlerOffset, section.TryOffset })
                {
                    var badFilter = image.ToArray();
                    BinaryPrimitives.WriteUInt32LittleEndian(badFilter.AsSpan(aligned + (fat ? 24 : 12)), (uint)endpoint);
                    vectors.Add(Rejected(sample with { Image = badFilter, Bodies = [7, 0, 0, 0, 0, 0, 0, 0] }, 7));
                }
            }
        }
        vectors.Add(Valid(EntryImages.Build(42, true)));
        vectors.Add(Valid(EntryImages.Build(42, false, moduleInitializer: true)));
        vectors.Add(Valid(EntryImages.Build(42, false, separateOwner: true)));
        vectors.Add(Valid(EntryImages.Build(42, true, moduleInitializer: true, separateOwner: true)));
        foreach (ushort nameIndex in new ushort[] { 0, ushort.MaxValue })
        {
            var invalidName = Valid(EntryImages.Build(42, false));
            BinaryPrimitives.WriteUInt16LittleEndian(invalidName.Image.AsSpan((int)invalidName.Metadata[6] + 8), nameIndex);
            vectors.Add(invalidName with { Dependencies = [10, 0, 0, 0], Closure = [10, 0, 0, 0, 0, 0, 0, 0] });
        }
        vectors.Add(Valid(EntryImages.Build(42, false, ownerInitializer: true)));
        vectors.Add(Valid(EntryImages.Build(42, false, moduleInitializer: true, ownerInitializer: true)));
        foreach (bool withOwner in new[] { false, true })
        {
            var many = Valid(EntryImages.Build(42, withOwner, ownerInitializer: withOwner,
                emptyTypes: 257, helpers: 129, neighborInitializer: true));
            if (many.Dependencies[3] != 0x02000103 || many.Dependencies[2] != (withOwner ? 0x06000083u : 0u))
                throw new Exception("Unexpected owner or initializer in multi-type fixture");
            vectors.Add(many);
        }
        // Move Neighbor's initializer into Owner's range by making Neighbor empty.
        var duplicate = Valid(EntryImages.Build(42, false, ownerInitializer: true, neighborInitializer: true));
        using (var pe = new PEReader(new MemoryStream(duplicate.Image)))
        {
            var reader = pe.GetMetadataReader();
            int last = pe.PEHeaders.MetadataStartOffset + reader.GetTableMetadataOffset(TableIndex.TypeDef)
                + 3 * reader.GetTableRowSize(TableIndex.TypeDef) - 2;
            BinaryPrimitives.WriteUInt16LittleEndian(duplicate.Image.AsSpan(last), 4);
        }
        vectors.Add(duplicate with { Dependencies = [10, 0, 0, 0], OwnerBodies = new uint[8],
            Closure = [10, 0, 0, 0, 0, 0, 0, 0] });
        foreach (bool module in new[] { true, false })
        {
            byte[] image = EntryImages.Build(42, false, moduleInitializer: module, ownerInitializer: !module);
            var candidate = Valid(image);
            uint token = module ? candidate.Dependencies[1] : candidate.Dependencies[2];
            int rid = checked((int)(token & 0xffffff));
            int methodOffset = checked((int)candidate.Metadata[1] + (rid - 1) * (int)candidate.Metadata[3]);
            BinaryPrimitives.WriteUInt32LittleEndian(image.AsSpan(methodOffset), uint.MaxValue);
            var failedBody = new uint[] { 7, 0, 0, 0, 0, 0, 0, 0 };
            vectors.Add(candidate with
            {
                Image = image,
                ModuleBodies = module ? failedBody : candidate.ModuleBodies,
                OwnerBodies = module ? candidate.OwnerBodies : failedBody,
                Closure = [7, 0, 0, 0, 0, 0, 0, 0]
            });
        }
        byte[] badMethodList = EntryImages.Build(42, false, ownerInitializer: true);
        var malformedOwner = Valid(badMethodList);
        MutateOwnerMethodList(badMethodList);
        vectors.Add(malformedOwner with { Image = badMethodList,
            Dependencies = [10, 0, 0, 0], Closure = [10, 0, 0, 0, 0, 0, 0, 0],
            ModuleBodies = new uint[8], OwnerBodies = new uint[8] });
        vectors.Add(Valid(EntryImages.Build(-129, false, wideStrings: true)));
        vectors.Add(Valid(EntryImages.Build(128, false, wideBlobs: true)));
        foreach (int value in new[] { -1, 0, 1, 2, 3, 4, 5, 6, 7, 8, 9, -128, 127, -129, 128, int.MinValue, int.MaxValue })
        {
            vectors.Add(Valid(EntryImages.Build(value, false)));
            vectors.Add(Valid(EntryImages.Build(value, false, maxStack: 9)));
        }
        foreach (int mode in new[] { 0, 1, 2, 3, 4 })
        {
            byte[] malformed = EntryImages.Build(42, false, maxStack: 9);
            var expectedVector = Valid(malformed);
            int bodyFile = checked((int)expectedVector.Bodies[1]);
            switch (mode)
            {
                case 0: malformed[bodyFile] = 0; break;
                case 1: BinaryPrimitives.WriteUInt32LittleEndian(malformed.AsSpan(bodyFile + 4), uint.MaxValue); break;
                case 2: malformed[bodyFile + 1] = 0x20; break; // Short fat header.
                case 3: malformed[bodyFile] = 2; break; // Zero-length tiny body.
                case 4:
                    // A valid MethodDef pointing outside every file-backed section.
                    BinaryPrimitives.WriteUInt32LittleEndian(malformed.AsSpan((int)expectedVector.Metadata[6]), 0x7ffffff0);
                    expectedVector.Metadata[7] = 0x7ffffff0;
                    break;
            }
            vectors.Add(expectedVector with { Image = malformed, Bodies = [7, 0, 0, 0, 0, 0, 0, 0],
                Dependencies = new uint[4], Closure = [7, 0, 0, 0, 0, 0, 0, 0] });
        }
        foreach (int value in new[] { 1, -7, int.MaxValue })
        {
            var candidate = Valid(EntryImages.Build(value, false));
            candidate.Image[(int)(candidate.Bodies[2] + candidate.Bodies[3] - 1)] = 0;
            vectors.Add(Rejected(Valid(candidate.Image), 12));
        }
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

            if (BinaryPrimitives.ReadUInt16LittleEndian(image.AsSpan(pe + 6)) >= 2)
            {
                // Two sections claiming the CLI RVA are ambiguous even when
                // both map to exactly the same bytes.
                var overlap = (byte[])image.Clone();
                image.AsSpan(sectionStart, 40).CopyTo(overlap.AsSpan(sectionStart + 40));
                vectors.Add(Invalid(overlap, 2));
            }
            var virtualOnly = (byte[])image.Clone();
            BinaryPrimitives.WriteUInt32LittleEndian(virtualOnly.AsSpan(sectionStart + 16), 0);
            vectors.Add(Invalid(virtualOnly, 2));

            byte[] badCli = (byte[])image.Clone();
            BinaryPrimitives.WriteUInt32LittleEndian(badCli.AsSpan(cliDirectory), uint.MaxValue);
            vectors.Add(Invalid(badCli, 2));

            byte[] badMetadata = (byte[])image.Clone();
            int cli = (int)Oracle(image)[3];
            vectors.Add(Invalid(image[..(cli + 71)], 2));
            vectors.Add(FixtureVector(image));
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

            int metadataRoot = (int)Oracle(image)[4];
            byte[] badVersionLength = (byte[])image.Clone();
            BinaryPrimitives.WriteUInt32LittleEndian(badVersionLength.AsSpan(metadataRoot + 12), uint.MaxValue);
            vectors.Add(MetadataInvalid(badVersionLength, 4));

            byte[] badTables = (byte[])image.Clone();
            int tables = FindStream(image, metadataRoot, "#~");
            var reserved = (byte[])image.Clone();
            reserved[tables + 15] |= 0x80;
            vectors.Add(MetadataInvalid(reserved, 5));
            int tableHeader = FindStream(image, metadataRoot, "#~", header: true);
            var shortCounts = (byte[])image.Clone();
            BinaryPrimitives.WriteUInt32LittleEndian(shortCounts.AsSpan(tableHeader + 4), 24);
            vectors.Add(MetadataInvalid(shortCounts, 5));
            var badStream = (byte[])image.Clone();
            BinaryPrimitives.WriteUInt32LittleEndian(badStream.AsSpan(tableHeader), uint.MaxValue);
            vectors.Add(MetadataInvalid(badStream, 4));
            var unboundedName = (byte[])image.Clone();
            unboundedName.AsSpan(tableHeader + 8, 32).Fill(0x41);
            vectors.Add(MetadataInvalid(unboundedName, 4));
            var duplicateBlob = (byte[])image.Clone();
            int guidHeader = FindStream(image, metadataRoot, "#GUID", header: true);
            "#Blob"u8.CopyTo(duplicateBlob.AsSpan(guidHeader + 8));
            vectors.Add(MetadataInvalid(duplicateBlob, 4));
            int moduleCount = tables + 24;
            BinaryPrimitives.WriteUInt32LittleEndian(badTables.AsSpan(moduleCount), uint.MaxValue);
            vectors.Add(MetadataInvalid(badTables, 5));

            byte[] invalidEntry = (byte[])image.Clone();
            BinaryPrimitives.WriteUInt32LittleEndian(invalidEntry.AsSpan(cli + 20), 0x06000000);
            vectors.Add(MetadataInvalid(invalidEntry, 6));

            byte[] nativeEntry = (byte[])image.Clone();
            uint oldFlags = BinaryPrimitives.ReadUInt32LittleEndian(nativeEntry.AsSpan(cli + 16));
            BinaryPrimitives.WriteUInt32LittleEndian(nativeEntry.AsSpan(cli + 16), oldFlags | 0x10);
            vectors.Add(MetadataInvalid(nativeEntry, 6));

            // A valid MethodDef token may replace the zero entry token of a library.
            if (MetadataOracle(image, Oracle(image))[2] > 0)
            {
                byte[] validEntry = (byte[])image.Clone();
                BinaryPrimitives.WriteUInt32LittleEndian(validEntry.AsSpan(cli + 20), 0x06000001);
                vectors.Add(FixtureVector(validEntry));
            }

            if (optionalSize < 96) throw new Exception("Unexpected short optional header in fixture");
        }

        foreach (var (image, status) in EntrySignatureCases.Create())
        {
            vectors.Add(Rejected(Valid(image), status));
        }
        // The entry type has no initializer. Only its callee belongs to Neighbor.
        int neighborLane = vectors.Count;
        var neighbor = Valid(EntryImages.Build(0, false, neighborInitializer: true,
            instructions: [0x28, 2,0,0,6, 0x2a], callees: [new(0, [0x17, 0x2a])]));
        vectors.Add(neighbor with
        {
            Summary = [0, 3, 1, 2, 0, 2, 1, 5],
            Dependencies = [11, 0, 0, 0], Closure = [11, 0, 0, 0, 0, 0, 0, 0]
        });

        var graphs = new Dictionary<int, IntegerGraphChecks.Case>();
        foreach (var sample in IntegerGraphChecks.Valid())
        {
            var vector = Valid(EntryImages.Build(0, sample.Locals == 257, maxStack: 8,
                instructions: sample.Il, locals: sample.Locals, callees: sample.Callees, genericMetadata: sample.GenericFixture));
            uint last = sample.Last ?? (uint)sample.Il.Length - 1;
            uint owner = sample.GenericFixture ? 0x02000002u : 0x02000001u;
            graphs.Add(vectors.Count, sample);
            vectors.Add(vector with
            {
                Summary = [0, 3, 1, sample.Instructions, 0, sample.Reached, sample.Edges, last],
                Dependencies = [0, 0, 0, owner],
                Closure = [0, 3, 0x06000001, owner, 1, sample.Instructions, 0, last]
            });
        }
        // Both siblings fail. Directory order decides which failure is reported.
        foreach (byte first in new byte[] { 2, 3 })
        {
            byte[] calls = [0x28, first,0,0,6, 0x28, (byte)(5 - first),0,0,6, 0x58, 0x2a];
            vectors.Add(Rejected(Valid(EntryImages.Build(0, false, instructions: calls,
                callees: [new(0, [0x2a]), new(0, [0x17, 0x6b, 0xc3, 0x26, 0x17, 0x2a])])),
                first == 2 ? IntegerGraph.Invalid : IntegerGraph.Unsupported));
        }
        foreach (var (callee, status) in new (IntegerGraphChecks.Callee, uint)[] {
            (new(0, [0x17, 0x2a], Types: [1]), 12), // void must leave an empty stack
            (new(0, [0x17, 0x2a], Types: [10]), 12),
            (new(0, [0x17, 0x6a, 0x2a], Types: [10]), 12), // caller expects i32
            (new(0, [0x17, 0x6a, 0x0a, 0x06, 0x2a], 1), 12),
            (new(0, [0x17, 0x2a], Types: [12]), 13), // floating point remains unsupported
            (new(1, [0x02, 0x2a]), 12), (new(0, [0x2a]), 12),
            (new(0, [0x17, 0x6b, 0xc3, 0x26, 0x17, 0x2a]), 13),
            (new(0, [..new byte[GraphBudget - 7], 0x17, 0x2a]), 14) })
            vectors.Add(Rejected(Valid(EntryImages.Build(0, false, instructions: [0x28, 2,0,0,6, 0x2a],
                callees: [callee])), status));
        vectors.Add(Rejected(Valid(EntryImages.Build(0, false,
            instructions: [0x17, 0x28, 2,0,0,6, 0x2a],
            callees: [new(1, [0x02, 0x69, 0x2a], Types: [8,10])])), IntegerGraph.Invalid));
        foreach (var (il, status) in IntegerGraphChecks.InvalidCases())
            vectors.Add(Rejected(Valid(EntryImages.Build(0, false, instructions: il)), status));
        vectors.Add(Rejected(Valid(EntryImages.Build(0, false, instructions: [0x07, 0x2a], locals: 1)), 12));
        vectors.Add(Rejected(Valid(EntryImages.Build(0, false, instructions: [0x06, 0x2a], locals: 1, initLocals: false)), 9));
        // A fat body preserves the declared maxstack. This switch needs both
        // the carried value and the selector, so maxstack 1 must be rejected.
        vectors.Add(Rejected(Valid(EntryImages.Build(0, false, maxStack: 1,
            instructions: [0x1b, 0x17, 0x45, 32,0,0,0, ..new byte[128], 0x2a])), IntegerGraph.Invalid));
        var expected = vectors.SelectMany(vector => vector.Expected).ToArray();
        var batch = PeBatch.Pack(vectors.Select(vector => vector.Image).ToArray(), capacity: GraphBudget);
        if (batch.Count != vectors.Count || batch.Bytes.Length == 0)
            throw new Exception("PE arena has an invalid packed layout");
        var result = batch.ExecuteScalar();
        IntegerGraphChecks.VerifyFixture(result, vectors[0].Expected[6]);
        uint[] expectedOwners = [0, 0, 0, 0x02000002, 2, 0, 0, 0x06000003, 0x02000003, 2];
        if (!result.MethodDependencies.AsSpan(neighborLane * result.DependencyWidth, expectedOwners.Length)
            .SequenceEqual(expectedOwners)) throw new Exception("Callee initializer resolved on wrong type");
        for (int i = 0; i < batch.Count; i++)
            if (result.Ssa[i * 8 + 1] == 0 && result.Graph[(i + 1) * result.GraphWidth - 1] != 0)
                throw new Exception($"Rejected lane {i} exposed a method directory");
        foreach (var (lane, sample) in graphs)
            IntegerGraphChecks.Verify(sample, vectors[lane].Image, result.Graph, lane * result.GraphWidth, result.GraphWidth);
        var actual = result.Headers;
        if (!actual.SequenceEqual(expected))
        {
            int mismatch = Enumerable.Range(0, expected.Length).First(i => actual[i] != expected[i]);
            throw new Exception($"PE header row {mismatch / 8}, word {mismatch % 8}: expected {expected[mismatch]}, got {actual[mismatch]}");
        }

        var expectedMetadata = vectors.SelectMany(vector => vector.Metadata).ToArray();
        var actualMetadata = result.Metadata;
        if (!actualMetadata.SequenceEqual(expectedMetadata))
        {
            int mismatch = Enumerable.Range(0, expectedMetadata.Length).First(i => actualMetadata[i] != expectedMetadata[i]);
            throw new Exception($"Metadata row {mismatch / 8}, word {mismatch % 8}: expected {expectedMetadata[mismatch]}, got {actualMetadata[mismatch]}");
        }

        var expectedBodies = vectors.SelectMany(vector => vector.Bodies).ToArray();
        var actualBodies = result.Bodies;
        if (!actualBodies.SequenceEqual(expectedBodies))
        {
            int mismatch = Enumerable.Range(0, expectedBodies.Length).First(i => actualBodies[i] != expectedBodies[i]);
            throw new Exception($"Body row {mismatch / 8}, word {mismatch % 8}: expected {expectedBodies[mismatch]}, got {actualBodies[mismatch]}");
        }

        var expectedDependencies = vectors.SelectMany(vector => vector.Dependencies).ToArray();
        if (!result.Dependencies.SequenceEqual(expectedDependencies))
        {
            int mismatch = Enumerable.Range(0, expectedDependencies.Length).First(i => result.Dependencies[i] != expectedDependencies[i]);
            throw new Exception($"Dependency row {mismatch / 4}, word {mismatch % 4}: expected {expectedDependencies[mismatch]}, got {result.Dependencies[mismatch]}");
        }
        var expectedModuleBodies = vectors.SelectMany(vector => vector.ModuleBodies).ToArray();
        if (!result.ModuleBodies.SequenceEqual(expectedModuleBodies))
            throw new Exception("Module initializer body rows differ from PEReader oracle");
        var expectedOwnerBodies = vectors.SelectMany(vector => vector.OwnerBodies).ToArray();
        if (!result.OwnerBodies.SequenceEqual(expectedOwnerBodies))
            throw new Exception("Owner initializer body rows differ from PEReader oracle");
        var expectedClosure = vectors.SelectMany(vector => vector.Closure).ToArray();
        if (!result.Closure.SequenceEqual(expectedClosure))
        {
            int mismatch = Enumerable.Range(0, expectedClosure.Length).First(i => result.Closure[i] != expectedClosure[i]);
            throw new Exception($"Closure row {mismatch / 8}, word {mismatch % 8}: expected {expectedClosure[mismatch]}, got {result.Closure[mismatch]}");
        }

        var ssa = new uint[expectedBodies.Length];
        for (int i = 0; i < batch.Count; i++)
        {
            var body = vectors[i].Bodies;
            int start = i * 8;
            ssa[start] = body[0];
            if (vectors[i].Summary is { } summary) summary.CopyTo(ssa, start);
            else if (ssa[start] == 0 && body[6] != 0)
            {
                uint[] pair = [0, 1, 1, body[7], 0, 2, 0, body[3] - 1];
                pair.CopyTo(ssa, start);
            }
            if (!result.Ssa.AsSpan(start, 8).SequenceEqual(ssa.AsSpan(start, 8)))
                throw new Exception($"SSA row {i}: expected {string.Join(',', ssa[start..(start+8)])}, got {string.Join(',', result.Ssa[start..(start+8)])}");
        }
        var failed = Enumerable.Range(0, batch.Count).Where(i => expectedClosure[i * 8] != 0).Select(i => (uint)i).ToArray();
        uint[] diagnostics = new uint[batch.Count + 1];
        diagnostics[0] = (uint)failed.Length;
        failed.CopyTo(diagnostics, 1);
        if (!result.Diagnostics.SequenceEqual(diagnostics))
            throw new Exception("Header errors lost their source order");
        int signatureWords = PeBatch.GenericStart + MetadataRows.GenericWords;
        foreach (var (lane, image) in genericLanes)
        {
            using var pe = new PEReader(new MemoryStream(image));
            var reader = pe.GetMetadataReader();
            var signature = result.Signatures.AsSpan(lane * signatureWords, signatureWords);
            var facts = signature[PeBatch.GenericStart..];
            (TableIndex Table, int Count, int OwnerWidth)[] tables =
                [(TableIndex.GenericParam, 1, 2), (TableIndex.MethodSpec, 3, 2), (TableIndex.GenericParamConstraint, 1, 2)];
            for (int i = 0; i < tables.Length; i++)
            {
                var (table, count, ownerWidth) = tables[i];
                uint[] row = [(uint)(pe.PEHeaders.MetadataStartOffset + reader.GetTableMetadataOffset(table)),
                    (uint)count, (uint)reader.GetTableRowSize(table), (uint)ownerWidth];
                if (reader.GetTableRowCount(table) != count || !facts.Slice(i * 4, 4).SequenceEqual(row))
                    throw new Exception($"Incorrect generic metadata layout in {table}");
            }
            var identities = new List<(uint Definition, uint Primitive)>();
            for (int rid = 1; rid <= tables[1].Count; rid++)
            {
                var handle = MetadataTokens.MethodSpecificationHandle(rid);
                var spec = reader.GetMethodSpecification(handle);
                var envelope = GenericMethodSpec.Read<uint, ScalarWords, ScalarSlice>(default, new ScalarSlice(image),
                    result.Metadata.AsSpan(lane * 8, 8), signature[..30], facts, (uint)MetadataTokens.GetToken(handle));
                var oracle = reader.GetBlobReader(spec.Signature);
                if (oracle.ReadByte() != 0x0a || envelope.Valid != 1 ||
                    envelope.Owner != (uint)MetadataTokens.GetToken(spec.Method) || envelope.Arity != (uint)oracle.ReadCompressedInteger() ||
                    !image.AsSpan((int)envelope.Start, (int)(envelope.End - envelope.Start)).SequenceEqual(oracle.ReadBytes(oracle.RemainingBytes)))
                    throw new Exception($"Incorrect MethodSpec parent or arguments for row {rid}");
                uint expectedType = rid == 1 ? (uint)SignatureTypeCode.Int32 : (uint)SignatureTypeCode.Int64;
                uint expectedDefinition = spec.Method.Kind == HandleKind.MethodDefinition
                    ? (uint)MetadataTokens.GetToken(spec.Method) : 0;
                if (envelope.Definition != expectedDefinition || envelope.PrimitiveArgument != expectedType)
                    throw new Exception($"Incorrect closed primitive identity for MethodSpec row {rid}");
                identities.Add((envelope.Definition, envelope.PrimitiveArgument));
            }
            if (identities[0].Definition != identities[2].Definition || identities[0] == identities[2] ||
                identities[1].Definition != 0)
                throw new Exception("Closed identities must distinguish substitutions and keep MemberRef binding open.");
        }
        Console.WriteLine($"PASS: {batch.Count} PE/CLI rows, {failed.Length} ordered diagnostics, generic tables with narrow and wide heaps.");
        if (outputPath is not null)
        {
            var options = new JsonSerializerOptions(JsonSerializerDefaults.Web);
            options.Converters.Add(new System.Text.Json.Serialization.JsonStringEnumConverter());
            var d = batch.Diagnostics;
            var plan = new { program = batch.WebGpuProgram(), d.Count, d.WordCount, d.Result, d.Steps };
            var graphRows = Enumerable.Range(0, batch.Count).Where(i => ssa[i * 8 + 1] != 0)
                .Select(i =>
                {
                    var lane = result.Graph.AsSpan(i * result.GraphWidth, result.GraphWidth);
                    int methods = checked((int)lane[^1]);
                    if (methods < 1) throw new Exception("Missing method directory");
                    var directory = lane[^(methods * MethodQueue.Fields + 1)..];
                    int size = checked((int)(directory[2] + directory[3]) * IntegerGraph.Stride);
                    return new { lane = i, words = lane[..size].ToArray(), directory = directory.ToArray() };
                }).ToArray();
            var exceptionWords = new WgslWords();
            var exceptionOffsets = exceptionWords.Input(2);
            var clause = MethodSections.ReadClause<string, WgslWords, WgslWords>(exceptionWords,
                exceptionWords, exceptionOffsets[0], exceptionOffsets[1]);
            var exceptionMap = new
            {
                arena = PeBatch.Pack(exceptionInputs.ToArray()).Bytes.ToArray(),
                input = exceptionArgs,
                variants = new[] { new {
                    shader = exceptionWords.Finish([clause.Flags, clause.TryStart, clause.TrySize,
                        clause.Handler, clause.HandlerSize, clause.TokenOrFilter]),
                    answers = exceptionAnswers
                } }
            };
            var wasm = ResidentWasmChecks.Vectors();
            var vector = new { plan, maps, exceptionMap, wasm, graphRows, result.MethodDependencies, result.Signatures, arena = batch.Bytes.ToArray(), expected, metadata = expectedMetadata,
                bodies = expectedBodies, ssa, dependencies = expectedDependencies, closure = expectedClosure,
                moduleBodies = expectedModuleBodies, ownerBodies = expectedOwnerBodies, diagnostics };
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
        return new(image, row, [status, 0, 0, 0, 0, 0, 0, 0], [status, 0, 0, 0, 0, 0, 0, 0],
            new uint[4], [status, 0, 0, 0, 0, 0, 0, 0], new uint[8], new uint[8]);
    }

    private static Vector Rejected(Vector vector, uint status) => vector with
    {
        Dependencies = new uint[4], Closure = [status, 0, 0, 0, 0, 0, 0, 0],
        Summary = [status, 0, 0, 0, 0, 0, 0, 0], ModuleBodies = new uint[8], OwnerBodies = new uint[8]
    };

    private static Vector FixtureVector(byte[] image)
    {
        var vector = Valid(image);
        if (vector.Bodies[3] == 0 || vector.Bodies[6] != 0) return vector;
        using var pe = new PEReader(new MemoryStream(image));
        var reader = pe.GetMetadataReader();
        var method = reader.GetMethodDefinition(MetadataTokens.MethodDefinitionHandle((int)(vector.Expected[6] & 0xffffff)));
        if (!reader.GetBlobBytes(method.Signature).AsSpan().SequenceEqual(new byte[] { 0, 0, 8 }) ||
            vector.Bodies[5] != 0) return Rejected(vector, 9);
        // Count the straight-line entry independently from its PE bytes.
        var code = pe.GetMethodBody(method.RelativeVirtualAddress).GetILReader();
        uint count = 0;
        while (code.RemainingBytes > 0)
        {
            var opcode = (ILOpCode)code.ReadByte();
            count++;
            switch (opcode)
            {
                case ILOpCode.Call or ILOpCode.Ldc_i4: code.ReadInt32(); break;
                case ILOpCode.Ldc_i4_s: code.ReadSByte(); break;
                case >= ILOpCode.Ldc_i4_m1 and <= ILOpCode.Ldc_i4_8:
                case ILOpCode.Add or ILOpCode.Mul or ILOpCode.Sub: break;
                case ILOpCode.Ret when code.RemainingBytes == 0: break;
                default: throw new Exception($"Unexpected fixture instruction {opcode}");
            }
        }
        uint last = vector.Bodies[3] - 1;
        uint owner = (uint)MetadataTokens.GetToken(method.GetDeclaringType());
        return vector with
        {
            Summary = [0, 3, 1, count, 0, count, count - 1, last],
            Dependencies = [0, 0, 0, owner],
            Closure = [0, 3, vector.Expected[6], owner, 1, count, 0, last]
        };
    }

    private static Vector Valid(byte[] image)
    {
        var headers = Oracle(image);
        var metadata = MetadataOracle(image, headers);
        var body = BodyOracle(image, headers, metadata);
        var dependencies = DependencyOracle(image, headers, body);
        var closure = ClosureOracle(headers, body, dependencies);
        var (moduleBody, ownerBody) = InitializerBodies(image, headers, metadata, dependencies);
        return new(image, headers, metadata, body, dependencies, closure, moduleBody, ownerBody);
    }

    private static Vector MetadataInvalid(byte[] changed, uint status)
    {
        var headers = Oracle(changed);
        var metadata = new uint[8];
        metadata[0] = status;
        return new(changed, headers, metadata, [status, 0, 0, 0, 0, 0, 0, 0],
            new uint[4], [status, 0, 0, 0, 0, 0, 0, 0], new uint[8], new uint[8]);
    }

    private static uint[] MetadataOracle(byte[] image, uint[] header)
    {
        if (header[0] != 0) return [header[0], 0, 0, 0, 0, 0, 0, 0];
        using var pe = new PEReader(new MemoryStream(image));
        var reader = pe.GetMetadataReader();
        int methodOffset = reader.GetTableMetadataOffset(TableIndex.MethodDef);
        int methodCount = reader.MethodDefinitions.Count;
        int methodStride = reader.GetTableRowSize(TableIndex.MethodDef);
        int blobOffset = reader.GetHeapMetadataOffset(HeapIndex.Blob);
        int blobSize = reader.GetHeapSize(HeapIndex.Blob);
        uint entry = header[6];
        if ((header[7] & 0x10) != 0 || entry != 0 &&
            (entry >> 24 != 6 || (entry & 0xffffff) == 0 || (entry & 0xffffff) > methodCount))
            return [6, 0, 0, 0, 0, 0, 0, 0];
        uint entryOffset = 0, entryRva = 0;
        if (entry != 0)
        {
            int row = checked((int)(entry & 0xffffff));
            int file = checked((int)header[4] + methodOffset + (row - 1) * methodStride);
            entryOffset = checked((uint)file);
            entryRva = checked((uint)reader.GetMethodDefinition(MetadataTokens.MethodDefinitionHandle(row)).RelativeVirtualAddress);
        }
        return [0,
            methodCount == 0 ? 0 : checked(header[4] + (uint)methodOffset), checked((uint)methodCount), checked((uint)methodStride),
            checked(header[4] + (uint)blobOffset), checked((uint)blobSize), entryOffset, entryRva];
    }

    private static uint[] DependencyOracle(byte[] image, uint[] header, uint[] body)
    {
        if (header[0] != 0 || body[0] != 0 || body[6] == 0)
            return [0, 0, 0, 0];
        using var pe = new PEReader(new MemoryStream(image));
        var reader = pe.GetMetadataReader();
        var entry = MetadataTokens.MethodDefinitionHandle(checked((int)(header[6] & 0xffffff)));
        if (entry.IsNil) return [0, 0, 0, 0];
        int ownerRid = MetadataTokens.GetRowNumber(reader.GetMethodDefinition(entry).GetDeclaringType());
        uint moduleCctor = FindCctor(reader, MetadataTokens.TypeDefinitionHandle(1));
        uint ownerCctor = ownerRid == 1 ? 0 :
            FindCctor(reader, MetadataTokens.TypeDefinitionHandle(ownerRid));
        return [0, moduleCctor, ownerCctor, 0x02000000u | (uint)ownerRid];
    }

    private static (uint[] Module, uint[] Owner) InitializerBodies(byte[] image, uint[] header,
        uint[] metadata, uint[] dependencies)
    {
        if (dependencies[0] != 0 || metadata[0] != 0) return (new uint[8], new uint[8]);
        uint[] For(uint token)
        {
            if (token == 0) return new uint[8];
            uint[] initializerHeader = (uint[])header.Clone();
            initializerHeader[6] = token;
            return BodyOracle(image, initializerHeader, metadata);
        }
        return (For(dependencies[1]), For(dependencies[2]));
    }

    private static uint FindCctor(MetadataReader reader, TypeDefinitionHandle type)
    {
        foreach (var methodHandle in reader.GetTypeDefinition(type).GetMethods())
            if (reader.StringComparer.Equals(reader.GetMethodDefinition(methodHandle).Name, ".cctor"))
                return 0x06000000u | (uint)MetadataTokens.GetRowNumber(methodHandle);
        return 0;
    }

    private static uint[] ClosureOracle(uint[] header, uint[] body, uint[] dependencies)
    {
        if (body[0] != 0) return [body[0], 0, 0, 0, 0, 0, 0, 0];
        if (body[6] == 0) return new uint[8];
        uint token = header[6];
        if (dependencies[0] != 0) return [dependencies[0], 0, 0, 0, 0, 0, 0, 0];
        if (dependencies[1] != 0 || dependencies[2] != 0) return [11, 0, 0, 0, 0, 0, 0, 0];
        return [0, 1, token, dependencies[3], 1, body[7], 0, body[3] - 1];
    }

    private static void MutateOwnerMethodList(byte[] image)
    {
        using var pe = new PEReader(new MemoryStream(image));
        var reader = pe.GetMetadataReader();
        int root = checked((int)pe.PEHeaders.MetadataStartOffset);
        int typeTable = checked(root + reader.GetTableMetadataOffset(TableIndex.TypeDef));
        int stride = reader.GetTableRowSize(TableIndex.TypeDef);
        // MethodList is the final column of the second TypeDef in this tiny fixture.
        BinaryPrimitives.WriteUInt16LittleEndian(image.AsSpan(typeTable + 2 * stride - 2), 0);
    }

    private static uint[] BodyOracle(byte[] image, uint[] header, uint[] metadata)
    {
        if (metadata[0] != 0) return [metadata[0], 0, 0, 0, 0, 0, 0, 0];
        if (header[6] == 0) return new uint[8];
        using var pe = new PEReader(new MemoryStream(image));
        var reader = pe.GetMetadataReader();
        int row = checked((int)(header[6] & 0xffffff));
        if (row == 0 || row > reader.MethodDefinitions.Count) return [6, 0, 0, 0, 0, 0, 0, 0];
        var method = reader.GetMethodDefinition(MetadataTokens.MethodDefinitionHandle(row));
        int rva = method.RelativeVirtualAddress;
        int file = RvaToFile(image, rva);
        if (rva == 0 || file < 0) return [7, 0, 0, 0, 0, 0, 0, 0];
        if (file >= image.Length) return [7, 0, 0, 0, 0, 0, 0, 0];

        var body = pe.GetMethodBody(rva);
        var il = body.GetILReader();
        int codeStart = file + ((image[file] & 3) == 2 ? 1 : (image[file + 1] >> 4) * 4);
        int value = 0;
        bool constant = body.ExceptionRegions.IsEmpty && body.MaxStack >= 1 &&
            ConstantBody(body.GetILBytes(), out value);
        return [0, (uint)file, (uint)codeStart, (uint)il.Length, (uint)body.MaxStack,
            body.LocalSignature.IsNil ? 0u : (uint)MetadataTokens.GetToken(body.LocalSignature),
            constant ? 1u : 0u, constant ? unchecked((uint)value) : 0u];
    }

    private static bool ConstantBody(ReadOnlySpan<byte> il, out int value)
    {
        value = 0;
        if (il.Length == 2 && il[1] == 0x2a && il[0] is >= 0x15 and <= 0x1e)
        {
            value = il[0] - 0x16;
            return true;
        }
        if (il.Length == 3 && il[0] == 0x1f && il[2] == 0x2a)
        {
            value = unchecked((sbyte)il[1]);
            return true;
        }
        if (il.Length == 6 && il[0] == 0x20 && il[5] == 0x2a)
        {
            value = BinaryPrimitives.ReadInt32LittleEndian(il[1..]);
            return true;
        }
        return false;
    }

    private static int RvaToFile(byte[] image, int rva)
    {
        if (rva <= 0) return -1;
        using var pe = new PEReader(new MemoryStream(image));
        foreach (var section in pe.PEHeaders.SectionHeaders)
        {
            uint delta = unchecked((uint)rva - (uint)section.VirtualAddress);
            if (rva >= section.VirtualAddress && delta < section.SizeOfRawData &&
                (ulong)section.PointerToRawData + delta < (ulong)image.Length)
                return checked(section.PointerToRawData + (int)delta);
        }
        return -1;
    }

    private static int FindStream(byte[] image, int root, string target, bool header = false)
    {
        int versionLength = checked((int)BinaryPrimitives.ReadUInt32LittleEndian(image.AsSpan(root + 12)));
        int cursor = (root + 16 + versionLength + 3) & ~3;
        int streams = BinaryPrimitives.ReadUInt16LittleEndian(image.AsSpan(cursor + 2));
        cursor += 4;
        for (int i = 0; i < streams; i++)
        {
            int offset = checked((int)BinaryPrimitives.ReadUInt32LittleEndian(image.AsSpan(cursor)));
            cursor += 8;
            int nameStart = cursor;
            while (image[cursor] != 0) cursor++;
            string name = System.Text.Encoding.ASCII.GetString(image, nameStart, cursor - nameStart);
            cursor = (cursor + 4) & ~3;
            if (name == target) return header ? nameStart - 8 : checked(root + offset);
        }
        throw new Exception($"Missing metadata stream {target}");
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
