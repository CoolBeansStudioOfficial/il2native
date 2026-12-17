using System.Buffers.Binary;

namespace Il2Native.Compiler.Resident;

/// <summary>Locates and minimally decodes the CLI entry point method body.</summary>
internal static class EntryBody
{
    internal static void Decode(ReadOnlySpan<byte> image, ReadOnlySpan<uint> header,
        ReadOnlySpan<uint> metadata, Span<uint> row)
    {
        if (header.Length != 8) throw new ArgumentException("A PE header row contains eight words", nameof(header));
        if (metadata.Length != 8) throw new ArgumentException("A metadata row contains eight words", nameof(metadata));
        if (row.Length != 8) throw new ArgumentException("An entry body row contains eight words", nameof(row));
        row.Clear();
        if (metadata[0] != 0) { row[0] = metadata[0]; return; }
        if (metadata[6] == 0) return;
        if (header[0] != 0 || metadata[7] == 0 ||
            header[1] > int.MaxValue || header[2] > int.MaxValue)
        { Fail(row); return; }
        uint rva = metadata[7];
        if (!PeHeaders.TryMap(image, (int)header[1], (int)header[2], rva, 1, out int first))
        { Fail(row); return; }

        byte lead = image[first];
        int kind = lead & 3;
        uint headerBytes, codeSize, maxStack, localToken;
        bool moreSections = false;
        if (kind == 2)
        {
            headerBytes = 1;
            codeSize = (uint)(lead >> 2);
            maxStack = 8;
            localToken = 0;
        }
        else if (kind == 3)
        {
            if ((rva & 3) != 0 || !PeHeaders.TryMap(image, (int)header[1], (int)header[2], rva, 12, out int fat) ||
                fat != first)
            { Fail(row); return; }
            ushort flagsAndSize = Read16(image, fat);
            uint dwords = (uint)(flagsAndSize >> 12);
            if (dwords < 3) { Fail(row); return; }
            headerBytes = dwords * 4;
            if (!PeHeaders.TryMap(image, (int)header[1], (int)header[2], rva, headerBytes, out fat) || fat != first)
            { Fail(row); return; }
            codeSize = Read32(image, fat + 4);
            maxStack = Read16(image, fat + 2);
            localToken = Read32(image, fat + 8);
            moreSections = (flagsAndSize & 8) != 0;
        }
        else
        {
            Fail(row);
            return;
        }

        ulong extent = (ulong)headerBytes + codeSize;
        if (codeSize == 0 || extent > uint.MaxValue ||
            (ulong)rva + extent > uint.MaxValue + 1UL ||
            !PeHeaders.TryMap(image, (int)header[1], (int)header[2], rva, (uint)extent, out int body) ||
            body != first)
        { Fail(row); return; }

        uint constant = 0;
        bool isConstant = !moreSections && maxStack >= 1 &&
            TryConstant(image.Slice(body + (int)headerBytes, (int)codeSize), out constant);
        row[1] = (uint)body;
        row[2] = checked((uint)(body + (int)headerBytes));
        row[3] = codeSize;
        row[4] = maxStack;
        row[5] = localToken;
        row[6] = isConstant ? 1u : 0u;
        row[7] = isConstant ? constant : 0u;
    }

    private static bool TryConstant(ReadOnlySpan<byte> il, out uint bits)
    {
        bits = 0;
        if (il.Length == 2 && il[1] == 0x2a)
        {
            if (il[0] == 0x15) { bits = uint.MaxValue; return true; }
            if (il[0] is >= 0x16 and <= 0x1e) { bits = (uint)(il[0] - 0x16); return true; }
        }
        if (il.Length == 3 && il[0] == 0x1f && il[2] == 0x2a)
        {
            bits = unchecked((uint)(int)(sbyte)il[1]);
            return true;
        }
        if (il.Length == 6 && il[0] == 0x20 && il[5] == 0x2a)
        {
            bits = BinaryPrimitives.ReadUInt32LittleEndian(il.Slice(1, 4));
            return true;
        }
        return false;
    }

    private static ushort Read16(ReadOnlySpan<byte> bytes, int offset) =>
        BinaryPrimitives.ReadUInt16LittleEndian(bytes.Slice(offset, 2));
    private static uint Read32(ReadOnlySpan<byte> bytes, int offset) =>
        BinaryPrimitives.ReadUInt32LittleEndian(bytes.Slice(offset, 4));
    private static void Fail(Span<uint> row)
    {
        row.Clear();
        row[0] = 7;
    }
}
