namespace Il2Native.Compiler.Resident;

/// <summary>Creates the minimal SSA row for the supported constant-return entry.</summary>
internal static class EntrySsa
{
    internal static void Decode(ReadOnlySpan<byte> image, ReadOnlySpan<uint> metadata,
        ReadOnlySpan<uint> signature, ReadOnlySpan<uint> body, Span<uint> row)
    {
        if (metadata.Length != 8) throw new ArgumentException("A metadata row contains eight words", nameof(metadata));
        if (signature.Length != 4) throw new ArgumentException("A method signature row contains four words", nameof(signature));
        if (body.Length != 8) throw new ArgumentException("An entry body row contains eight words", nameof(body));
        if (row.Length != 8) throw new ArgumentException("An SSA row contains eight words", nameof(row));
        row.Clear();
        if (body[0] != 0) { Fail(row, body[0]); return; }
        if (signature[3] == 0) return;

        if (metadata[4] > int.MaxValue || metadata[5] > int.MaxValue ||
            signature[0] == 0 || signature[0] >= metadata[5])
        { Fail(row, 8); return; }
        ulong blobFile = (ulong)metadata[4] + signature[0];
        if (blobFile > (ulong)image.Length || (ulong)metadata[5] - signature[0] > (ulong)image.Length - blobFile)
        { Fail(row, 8); return; }

        int blob = (int)blobFile;
        if (!TryCompressedLength(image, ref blob, (int)((ulong)metadata[4] + metadata[5]), out uint payloadLength))
        { Fail(row, 8); return; }
        ulong blobEnd = (ulong)metadata[4] + metadata[5];
        if (payloadLength == 0 || payloadLength > blobEnd - (uint)blob ||
            payloadLength > (ulong)image.Length - (uint)blob)
        { Fail(row, 8); return; }
        if (body[6] == 0) return;
        // Admit only a static, nonvirtual IL method with no implicit monitor,
        // unmanaged implementation, internal call, forward reference or local signature.
        if (payloadLength != 3 ||
            image[blob] != 0x00 || image[blob + 1] != 0x00 || image[blob + 2] != 0x08 ||
            (signature[1] & 0x2450u) != 0x10u || (signature[2] & 0x1037u) != 0 ||
            body[5] != 0 || body[3] == 0)
        { Fail(row, 9); return; }

        row[1] = 1; // constant opcode
        row[2] = 1; // i32
        row[3] = body[7];
        row[4] = 0; // origin
        row[5] = 2; // return opcode
        row[6] = 0; // operand
        row[7] = body[3] - 1;
    }

    private static bool TryCompressedLength(ReadOnlySpan<byte> image, ref int offset, int end, out uint length)
    {
        length = 0;
        if (offset >= end || offset >= image.Length) return false;
        byte first = image[offset++];
        if ((first & 0x80) == 0)
        {
            length = first;
            return true;
        }
        if ((first & 0xc0) == 0x80)
        {
            if (offset >= end || offset >= image.Length) return false;
            length = (uint)(((first & 0x3f) << 8) | image[offset++]);
            return length >= 0x80;
        }
        if ((first & 0xe0) == 0xc0)
        {
            if (end - offset < 3 || image.Length - offset < 3) return false;
            length = ((uint)(first & 0x1f) << 24) |
                ((uint)image[offset] << 16) | ((uint)image[offset + 1] << 8) | image[offset + 2];
            offset += 3;
            return length >= 0x4000 && length <= 0x1fffffff;
        }
        return false;
    }

    private static void Fail(Span<uint> row, uint status)
    {
        row.Clear();
        row[0] = status;
    }
}
