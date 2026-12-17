using System.Buffers.Binary;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;

internal static class EntrySignatureCases
{
    internal static IEnumerable<(byte[] Image, uint Status)> Create()
    {
        foreach (bool wide in new[] { false, true })
        {
            byte[] image = EntryImages.Build(42, wide);
            using var pe = new PEReader(new MemoryStream(image, writable: false));
            var reader = pe.GetMetadataReader();
            var methodHandle = reader.MethodDefinitions.Single();
            var method = reader.GetMethodDefinition(methodHandle);
            int methodRow = MetadataTokens.GetRowNumber(methodHandle);
            int table = reader.GetTableMetadataOffset(TableIndex.MethodDef);
            int stride = reader.GetTableRowSize(TableIndex.MethodDef);
            int blobHeap = reader.GetHeapMetadataOffset(HeapIndex.Blob);
            int metadataFile = checked((int)pe.PEHeaders.MetadataStartOffset);
            int row = checked(metadataFile + table + (methodRow - 1) * stride);
            int stringIndexSize = reader.GetHeapSize(HeapIndex.String) >= 65536 ? 4 : 2;
            int blobIndexSize = reader.GetHeapSize(HeapIndex.Blob) >= 65536 ? 4 : 2;
            int signatureColumn = checked(row + 8 + stringIndexSize);
            int signatureIndex = MetadataTokens.GetHeapOffset(method.Signature);

            byte[] zeroBlob = (byte[])image.Clone();
            WriteIndex(zeroBlob, signatureColumn, blobIndexSize, 0);
            yield return (zeroBlob, 8);

            byte[] outsideBlob = (byte[])image.Clone();
            WriteIndex(outsideBlob, signatureColumn, blobIndexSize, checked(reader.GetHeapSize(HeapIndex.Blob) + 1));
            yield return (outsideBlob, 8);

            int blobFile = checked(metadataFile + blobHeap + signatureIndex);
            byte[] empty = (byte[])image.Clone();
            empty[blobFile] = 0;
            yield return (empty, 8);

            byte[] truncated = (byte[])image.Clone();
            truncated[blobFile] = 127; // Extends beyond the heap, including alignment padding.
            yield return (truncated, 8);

            byte[] noncanonical = (byte[])image.Clone();
            noncanonical[blobFile] = 0x80;
            noncanonical[blobFile + 1] = 3; // noncanonical compressed length for a 3-byte signature
            yield return (noncanonical, 8);

            foreach (byte lead in new byte[] { 0x80, 0xc0, 0xe0 })
            {
                byte[] incomplete = (byte[])image.Clone();
                int last = reader.GetHeapSize(HeapIndex.Blob) - 1;
                WriteIndex(incomplete, signatureColumn, blobIndexSize, last);
                incomplete[metadataFile + blobHeap + last] = lead;
                yield return (incomplete, 8);
            }

            if (wide)
            {
                // The first heap entry is a well-formed 65536-byte blob. Its four-byte
                // prefix is valid, but it cannot describe a parameterless i32 entry.
                byte[] other = (byte[])image.Clone();
                WriteIndex(other, signatureColumn, blobIndexSize, 1);
                yield return (other, 9);

                // Use the framework's encoder at each width transition. Place
                // the blob exactly against the heap end, then shorten it by one.
                int heapSize = reader.GetHeapSize(HeapIndex.Blob);
                foreach (int length in new[] { 127, 128, 16383, 16384 })
                {
                    var prefix = new BlobBuilder();
                    prefix.WriteCompressedInteger(length);
                    foreach (int shortfall in new[] { 0, 1 })
                    {
                        var boundary = (byte[])image.Clone();
                        int index = heapSize - length - prefix.Count + shortfall;
                        WriteIndex(boundary, signatureColumn, blobIndexSize, index);
                        prefix.ToArray().CopyTo(boundary, metadataFile + blobHeap + index);
                        yield return (boundary, shortfall == 0 ? 9u : 8u);
                    }
                }
                foreach (byte[] prefix in new byte[][]
                {
                    [0x80, 0x7f], [0xc0, 0, 0x3f, 0xff], [0xdf, 0xff, 0xff, 0xff], [0xe0, 0, 0, 3]
                })
                {
                    var malformed = (byte[])other.Clone();
                    prefix.CopyTo(malformed, metadataFile + blobHeap + 1);
                    yield return (malformed, 8);
                }
            }

            byte[] badCallKind = (byte[])image.Clone();
            badCallKind[blobFile + 1] = 1;
            yield return (badCallKind, 9);

            byte[] badReturn = (byte[])image.Clone();
            badReturn[blobFile + 3] = 0x0a;
            yield return (badReturn, 9);

            byte[] badArity = (byte[])image.Clone();
            badArity[blobFile + 2] = 1;
            yield return (badArity, 9);

            byte[] instance = (byte[])image.Clone();
            ushort attributes = BinaryPrimitives.ReadUInt16LittleEndian(instance.AsSpan(row + 6));
            BinaryPrimitives.WriteUInt16LittleEndian(instance.AsSpan(row + 6), (ushort)(attributes & ~0x10));
            yield return (instance, 9);

            byte[] implementation = (byte[])image.Clone();
            ushort impl = BinaryPrimitives.ReadUInt16LittleEndian(implementation.AsSpan(row + 4));
            BinaryPrimitives.WriteUInt16LittleEndian(implementation.AsSpan(row + 4), (ushort)(impl | 0x1));
            yield return (implementation, 9);

            byte[] synchronized = (byte[])image.Clone();
            BinaryPrimitives.WriteUInt16LittleEndian(synchronized.AsSpan(row + 4), (ushort)(impl | 0x20));
            yield return (synchronized, 9);

            byte[] forbiddenAttributes = (byte[])image.Clone();
            BinaryPrimitives.WriteUInt16LittleEndian(forbiddenAttributes.AsSpan(row + 6), (ushort)(attributes | 0x400));
            yield return (forbiddenAttributes, 9);
        }
    }

    private static void WriteIndex(byte[] image, int offset, int size, int value)
    {
        if (size == 2) BinaryPrimitives.WriteUInt16LittleEndian(image.AsSpan(offset), checked((ushort)value));
        else BinaryPrimitives.WriteUInt32LittleEndian(image.AsSpan(offset), checked((uint)value));
    }
}
