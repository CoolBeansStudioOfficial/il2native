using System.Buffers.Binary;

namespace Il2Native.Compiler.Resident;

/// <summary>Bounds-checked PE/CLI header decoder for one raw assembly image.</summary>
internal static class PeHeaders
{
    private const uint CliSignature = 0x424a5342;

    internal static void Decode(ReadOnlySpan<byte> image, Span<uint> row)
    {
        if (row.Length != 8) throw new ArgumentException("A PE header row contains eight words", nameof(row));
        row.Clear();

        // DOS, PE signature, COFF header and optional header are status 1 failures.
        if (image.Length < 64 || U16(image, 0) != 0x5a4d)
        {
            Fail(row, 1);
            return;
        }
        uint peOffset = U32(image, 0x3c);
        if (peOffset < 64 || !Fits(peOffset, 24, image.Length) ||
            U32(image, (int)peOffset) != 0x00004550)
        {
            Fail(row, 1);
            return;
        }

        int coff = checked((int)peOffset + 4);
        ushort sectionCount = U16(image, coff + 2);
        ushort optionalSize = U16(image, coff + 16);
        ulong optionalOffset = (ulong)coff + 20;
        if (!Fits(optionalOffset, optionalSize, image.Length))
        {
            Fail(row, 1);
            return;
        }

        int optional = checked((int)optionalOffset);
        if (optionalSize < 2)
        {
            Fail(row, 1);
            return;
        }
        ushort magic = U16(image, optional);
        int directoryCountOffset;
        int directoriesOffset;
        if (magic == 0x10b)
        {
            directoryCountOffset = 92;
            directoriesOffset = 96;
        }
        else if (magic == 0x20b)
        {
            directoryCountOffset = 108;
            directoriesOffset = 112;
        }
        else
        {
            Fail(row, 1);
            return;
        }
        if (optionalSize < directoryCountOffset + 4 ||
            U32(image, optional + directoryCountOffset) < 15 ||
            optionalSize < directoriesOffset + 15 * 8)
        {
            Fail(row, 1);
            return;
        }

        ulong sectionTable = optionalOffset + optionalSize;
        ulong sectionBytes = (ulong)sectionCount * 40;
        if (sectionCount == 0 || !Fits(sectionTable, sectionBytes, image.Length))
        {
            Fail(row, 2);
            return;
        }

        uint cliRva = U32(image, optional + directoriesOffset + 14 * 8);
        uint cliDirectorySize = U32(image, optional + directoriesOffset + 14 * 8 + 4);
        if (cliRva == 0 || cliDirectorySize < 72 ||
            !TryMap(image, (int)sectionTable, sectionCount, cliRva, cliDirectorySize, out int cliFile))
        {
            Fail(row, 2);
            return;
        }

        uint cliSize = U32(image, cliFile);
        if (cliSize < 72 || cliSize > cliDirectorySize)
        {
            Fail(row, 2);
            return;
        }
        uint metadataRva = U32(image, cliFile + 8);
        uint metadataSize = U32(image, cliFile + 12);
        uint flags = U32(image, cliFile + 16);
        uint entryPoint = U32(image, cliFile + 20);
        if (metadataRva == 0 ||
            metadataSize < 20 ||
            !TryMap(image, (int)sectionTable, sectionCount, metadataRva, metadataSize, out int metadataFile) ||
            U32(image, metadataFile) != CliSignature)
        {
            Fail(row, 3);
            return;
        }

        row[0] = 0;
        row[1] = checked((uint)sectionTable);
        row[2] = sectionCount;
        row[3] = checked((uint)cliFile);
        row[4] = checked((uint)metadataFile);
        row[5] = metadataSize;
        row[6] = entryPoint;
        row[7] = flags;
    }

    internal static bool TryMap(ReadOnlySpan<byte> image, int sectionTable, int sectionCount,
        uint rva, uint requestSize, out int fileOffset)
    {
        fileOffset = 0;
        if (requestSize - 1 > uint.MaxValue - rva) return false;
        bool found = false;
        ulong mapped = 0;
        for (int i = 0; i < sectionCount; i++)
        {
            int header = checked(sectionTable + i * 40);
            uint virtualSize = U32(image, header + 8);
            uint virtualAddress = U32(image, header + 12);
            uint rawSize = U32(image, header + 16);
            uint rawOffset = U32(image, header + 20);
            uint extent = Math.Max(virtualSize, rawSize);
            if (rva < virtualAddress) continue;
            uint delta = rva - virtualAddress;
            if (delta >= extent) continue;
            if (found || delta > rawSize || requestSize > rawSize - delta) return false;
            mapped = (ulong)rawOffset + delta;
            if (!Fits(mapped, requestSize, image.Length)) return false;
            found = true;
        }
        if (!found || mapped > int.MaxValue) return false;
        fileOffset = (int)mapped;
        return true;
    }

    private static ushort U16(ReadOnlySpan<byte> bytes, int offset) =>
        BinaryPrimitives.ReadUInt16LittleEndian(bytes.Slice(offset, 2));

    private static uint U32(ReadOnlySpan<byte> bytes, int offset) =>
        BinaryPrimitives.ReadUInt32LittleEndian(bytes.Slice(offset, 4));

    private static bool Fits(ulong offset, ulong length, int total) =>
        offset <= (ulong)total && length <= (ulong)total - offset;

    private static void Fail(Span<uint> row, uint status)
    {
        row.Clear();
        row[0] = status;
    }
}
