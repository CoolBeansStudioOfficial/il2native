using System.Buffers.Binary;

namespace Il2Native.Compiler.Resident;

/// <summary>Locates MethodDef rows and the blob heap in one raw CLI image.</summary>
internal static class MetadataRows
{
    private const uint BsJb = 0x424a5342;

    internal static void Decode(ReadOnlySpan<byte> image, ReadOnlySpan<uint> header, Span<uint> row,
        Span<uint> signature, Span<uint> layout)
    {
        if (header.Length != 8) throw new ArgumentException("A PE header row contains eight words", nameof(header));
        if (row.Length != 8) throw new ArgumentException("A metadata row contains eight words", nameof(row));
        if (signature.Length != 4) throw new ArgumentException("Expected four signature words", nameof(signature));
        row.Clear();
        signature.Clear();
        layout.Clear();
        if (header[0] != 0) { row[0] = header[0]; return; }

        ulong root = header[4], rootSize = header[5];
        if (!Fits(root, rootSize, (ulong)image.Length) || rootSize < 20 ||
            Read32(image, (int)root) != BsJb)
        { Fail(row, 4); return; }

        uint versionSize = Read32(image, (int)root + 12);
        if (versionSize == 0 || (versionSize & 3) != 0 || versionSize > rootSize - 16)
        { Fail(row, 4); return; }
        ulong cursor = root + 16 + versionSize;
        ulong rootEnd = root + rootSize;
        if (!Fits(cursor, 4, rootEnd)) { Fail(row, 4); return; }
        ushort streamCount = Read16(image, (int)cursor + 2);
        cursor += 4;

        bool hasTables = false, hasBlob = false, hasStrings = false;
        uint stringBase = 0, stringSize = 0;
        uint tablesOffset = 0, tablesSize = 0, blobOffset = 0, blobSize = 0;
        for (int i = 0; i < streamCount; i++)
        {
            if (!Fits(cursor, 8, rootEnd)) { Fail(row, 4); return; }
            uint offset = Read32(image, (int)cursor);
            uint size = Read32(image, (int)cursor + 4);
            ulong nameStart = cursor + 8, nameEnd = nameStart;
            while (nameEnd < rootEnd && nameEnd - nameStart < 32 && image[(int)nameEnd] != 0) nameEnd++;
            if (nameEnd == rootEnd || nameEnd - nameStart >= 32)
            { Fail(row, 4); return; }
            int length = (int)(nameEnd - nameStart);
            ulong padded = ((ulong)length + 4) & ~3UL;
            ulong next = nameStart + padded;
            if (!Fits(nameStart, padded, rootEnd) || next <= cursor || !Fits(offset, size, rootSize))
            { Fail(row, 4); return; }
            bool tables = NameEquals(image.Slice((int)nameStart, length), "#~");
            bool blob = NameEquals(image.Slice((int)nameStart, length), "#Blob");
            if (NameEquals(image.Slice((int)nameStart, length), "#Strings"))
            {
                if (hasStrings) { Fail(row, 4); return; }
                hasStrings = true;
                stringBase = checked((uint)(root + offset));
                stringSize = size;
            }
            if (tables)
            {
                if (hasTables) { Fail(row, 4); return; }
                hasTables = true; tablesOffset = offset; tablesSize = size;
            }
            if (blob)
            {
                if (hasBlob) { Fail(row, 4); return; }
                hasBlob = true; blobOffset = offset; blobSize = size;
            }
            cursor = next;
        }
        if (!hasTables || !hasBlob ||
            !Fits(root + tablesOffset, tablesSize, rootEnd) || !Fits(root + blobOffset, blobSize, rootEnd))
        { Fail(row, 4); return; }
        if (tablesSize < 24) { Fail(row, 5); return; }

        ulong tableBase = root + tablesOffset;
        int t = (int)tableBase;
        byte heaps = image[t + 6];
        ulong valid = Read64(image, t + 8);
        if ((valid >> 45) != 0) { Fail(row, 5); return; }
        // Rank in the valid mask selects the packed count word on every executor.
        ulong tableLimit = tableBase + tablesSize;
        ulong countOffset = tableBase + 24 + (uint)System.Numerics.BitOperations.PopCount(valid) * 4u;
        if ((heaps & 0x40) != 0) countOffset += 4;
        if (countOffset > tableLimit) { Fail(row, 5); return; }
        var counts = new TableCounts(image[(t + 24)..], valid);
        int strings = (heaps & 1) == 0 ? 2 : 4;
        int guids = (heaps & 2) == 0 ? 2 : 4;
        int blobs = (heaps & 4) == 0 ? 2 : 4;
        int fieldWidth = counts[4] < 65536 ? 2 : 4;
        int methodWidth = counts[6] < 65536 ? 2 : 4;
        int paramWidth = counts[8] < 65536 ? 2 : 4;
        int resolutionScope = Math.Max(Math.Max(counts[0], counts[26]), Math.Max(counts[35], counts[1])) < 16384 ? 2 : 4;
        int typeDefOrRef = Math.Max(counts[2], Math.Max(counts[1], counts[27])) < 16384 ? 2 : 4;
        ReadOnlySpan<int> strides =
        [
            2 + strings + 3 * guids,
            resolutionScope + 2 * strings,
            4 + 2 * strings + typeDefOrRef + fieldWidth + methodWidth,
            fieldWidth,
            2 + strings + blobs,
            methodWidth,
            8 + strings + blobs + paramWidth
        ];
        ulong methodOffset = countOffset;
        uint typeOffset = 0;
        for (int table = 0; table < 6; table++)
        {
            if (table == 2) typeOffset = (uint)methodOffset;
            if (!Advance(ref methodOffset, counts[table], strides[table], tableLimit))
            { Fail(row, 5); return; }
        }
        ulong end = methodOffset;
        if (!Advance(ref end, counts[6], strides[6], tableLimit))
        { Fail(row, 5); return; }

        if ((header[7] & 0x10u) != 0) { Fail(row, 6); return; }
        uint token = header[6], entryRva = 0;
        ulong entryOffset = 0;
        if (token != 0)
        {
            uint methodRow = token & 0x00ffffff;
            if ((token & 0xff000000) != 0x06000000 || methodRow == 0 || methodRow > counts[6])
            { Fail(row, 6); return; }
            entryOffset = methodOffset + ((ulong)methodRow - 1) * (uint)strides[6];
            if (!Fits(entryOffset, (uint)strides[6], tableLimit) ||
                !Fits(entryOffset, 4, (ulong)image.Length))
            { Fail(row, 5); return; }
            entryRva = Read32(image, (int)entryOffset);
            if (entryRva == 0) { Fail(row, 6); return; }
            int signatureIndex = (int)entryOffset + 8 + strings;
            signature[0] = blobs == 2 ? Read16(image, signatureIndex) : Read32(image, signatureIndex);
            signature[1] = Read16(image, (int)entryOffset + 6);
            signature[2] = Read16(image, (int)entryOffset + 4);
            signature[3] = token;
            // MethodPtr changes the meaning of MethodList. Reject this unsupported
            // indirection at dependency scan instead of treating it as MethodDef.
            layout[0] = typeOffset;
            layout[1] = counts[5] == 0 ? counts[2] : 0;
            layout[2] = (uint)strides[2];
            layout[3] = (uint)methodWidth;
            layout[4] = stringBase;
            layout[5] = stringSize;
            layout[6] = (uint)strings;
            layout[7] = methodRow;
        }

        row[1] = counts[6] == 0 ? 0 : checked((uint)methodOffset);
        row[2] = counts[6];
        row[3] = checked((uint)strides[6]);
        row[4] = checked((uint)(root + blobOffset));
        row[5] = blobSize;
        row[6] = token == 0 ? 0 : checked((uint)entryOffset);
        row[7] = token == 0 ? 0 : entryRva;
    }

    private readonly ref struct TableCounts(ReadOnlySpan<byte> words, ulong mask)
    {
        private readonly ReadOnlySpan<byte> data = words;
        internal uint this[int table]
        {
            get
            {
                ulong bit = 1UL << table;
                if ((mask & bit) == 0) return 0;
                int rank = System.Numerics.BitOperations.PopCount(mask & (bit - 1));
                return Read32(data, rank * 4);
            }
        }
    }

    private static bool Advance(ref ulong offset, uint count, int stride, ulong limit)
    {
        ulong bytes = (ulong)count * (uint)stride;
        if (offset > limit || bytes > limit - offset) return false;
        offset += bytes;
        return true;
    }
    private static ushort Read16(ReadOnlySpan<byte> bytes, int offset) =>
        BinaryPrimitives.ReadUInt16LittleEndian(bytes.Slice(offset, 2));
    private static uint Read32(ReadOnlySpan<byte> bytes, int offset) =>
        BinaryPrimitives.ReadUInt32LittleEndian(bytes.Slice(offset, 4));
    private static ulong Read64(ReadOnlySpan<byte> bytes, int offset) =>
        BinaryPrimitives.ReadUInt64LittleEndian(bytes.Slice(offset, 8));
    private static bool Fits(ulong offset, ulong length, ulong total) =>
        offset <= total && length <= total - offset;
    private static bool NameEquals(ReadOnlySpan<byte> name, string expected)
    {
        if (name.Length != expected.Length) return false;
        for (int i = 0; i < name.Length; i++) if (name[i] != (byte)expected[i]) return false;
        return true;
    }
    private static void Fail(Span<uint> row, uint status)
    {
        row.Clear();
        row[0] = status;
    }
}
