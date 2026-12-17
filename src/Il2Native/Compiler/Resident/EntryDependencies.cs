using System.Buffers.Binary;

namespace Il2Native.Compiler.Resident;

/// <summary>Finds the module and declaring-type initializer dependencies of one method.</summary>
internal static class EntryDependencies
{
    internal static void Scan(ReadOnlySpan<byte> image, ReadOnlySpan<uint> metadata,
        ReadOnlySpan<uint> layout, ReadOnlySpan<uint> ssa, Span<uint> output)
    {
        if (metadata.Length != 8) throw new ArgumentException("A metadata row contains eight words", nameof(metadata));
        if (layout.Length != 8) throw new ArgumentException("A type layout row contains eight words", nameof(layout));
        if (ssa.Length != 8) throw new ArgumentException("An SSA row contains eight words", nameof(ssa));
        if (output.Length != 4) throw new ArgumentException("A dependency row contains four words", nameof(output));
        output.Clear();
        if (ssa[0] != 0 || ssa[1] == 0) return;

        uint typeCount = layout[1], methodCount = metadata[2], entryRid = layout[7];
        uint typeStride = layout[2], methodStride = metadata[3];
        uint methodWidth = layout[3], stringWidth = layout[6];
        if (typeCount == 0 || typeCount > 0x00ffffff || methodCount == 0 || methodCount > 0x00ffffff ||
            entryRid == 0 || entryRid > methodCount || typeStride < methodWidth ||
            methodStride < 8 + stringWidth || methodWidth is not (2 or 4) || stringWidth is not (2 or 4) ||
            (ulong)layout[0] + (ulong)typeCount * typeStride > (ulong)image.Length ||
            (ulong)metadata[1] + (ulong)methodCount * methodStride > (ulong)image.Length ||
            (ulong)layout[4] + layout[5] > (ulong)image.Length)
        { Fail(output); return; }

        uint moduleStart = 0, moduleEnd = 0, ownerStart = 0, ownerEnd = 0, ownerTypeRid = 0;
        uint previous = 0;
        uint lastColumn = layout[0] + typeStride - methodWidth;
        for (uint type = 1; type <= typeCount; type++)
        {
            uint cell = lastColumn + (type - 1) * typeStride;
            uint start = ReadIndex(image, cell, methodWidth);
            if ((type == 1 && start != 1) ||
                start > methodCount + 1 || start < previous)
            { Fail(output); return; }
            if (type == 1) moduleStart = start;
            else if (type == 2) moduleEnd = start;
            if (start <= entryRid)
            {
                ownerStart = start;
                ownerEnd = methodCount + 1;
                ownerTypeRid = type;
            }
            else if (ownerEnd == methodCount + 1)
            {
                ownerEnd = start;
            }
            previous = start;
        }
        if (typeCount == 1) moduleEnd = methodCount + 1;
        uint ownerCctor = 0;
        if (ownerStart == 0 || ownerEnd == 0 || moduleStart > moduleEnd ||
            !ScanRange(image, metadata[1], methodStride, layout[4], layout[5], stringWidth,
                moduleStart, moduleEnd, out uint moduleCctor) ||
            (ownerTypeRid != 1 && !ScanRange(image, metadata[1], methodStride, layout[4], layout[5], stringWidth,
                ownerStart, ownerEnd, out ownerCctor)))
        { Fail(output); return; }

        output[0] = 0;
        output[1] = moduleCctor == 0 ? 0 : 0x06000000u | moduleCctor;
        output[2] = ownerCctor == 0 ? 0 : 0x06000000u | ownerCctor;
        output[3] = 0x02000000u | ownerTypeRid;
    }

    private static bool ScanRange(ReadOnlySpan<byte> image, uint methodTable, uint methodStride,
        uint stringsOffset, uint stringsSize, uint stringWidth, uint first, uint end, out uint constructor)
    {
        constructor = 0;
        for (uint rid = first; rid < end; rid++)
        {
            uint method = methodTable + (rid - 1) * methodStride;
            uint name = ReadIndex(image, method + 8, stringWidth);
            if (name == 0 || name >= stringsSize) return false;
            var bytes = image.Slice((int)(stringsOffset + name), (int)(stringsSize - name));
            int length = bytes.IndexOf((byte)0);
            if (length <= 0) return false;
            if (bytes[..length].SequenceEqual(".cctor"u8))
            {
                if (constructor != 0) return false;
                constructor = rid;
            }
        }
        return true;
    }

    // Scan validates table extents and index widths before either traversal.
    private static uint ReadIndex(ReadOnlySpan<byte> image, uint offset, uint width) =>
        width == 2 ? BinaryPrimitives.ReadUInt16LittleEndian(image[(int)offset..])
                   : BinaryPrimitives.ReadUInt32LittleEndian(image[(int)offset..]);

    private static void Fail(Span<uint> output)
    {
        output.Clear();
        output[0] = 10;
    }
}
