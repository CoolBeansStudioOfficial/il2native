namespace Il2Native.Compiler.Resident;

/// <summary>Verifies the closed, local constant-return entry candidate.</summary>
internal static class EntryClosure
{
    private const uint InvariantFailure = 0xffffffff;

    internal static void Verify(ReadOnlySpan<uint> signature, ReadOnlySpan<uint> body,
        ReadOnlySpan<uint> ssa, ReadOnlySpan<uint> dependencies, Span<uint> output)
    {
        if (signature.Length != 4) throw new ArgumentException("A method signature row contains four words", nameof(signature));
        if (body.Length != 8) throw new ArgumentException("An entry body row contains eight words", nameof(body));
        if (ssa.Length != 8) throw new ArgumentException("An SSA row contains eight words", nameof(ssa));
        if (dependencies.Length != 4) throw new ArgumentException("A dependency row contains four words", nameof(dependencies));
        if (output.Length != 8) throw new ArgumentException("An entry closure row contains eight words", nameof(output));
        output.Clear();

        if (ssa[0] != 0) { output[0] = ssa[0]; return; }
        if (ssa[1] == 0 && body[6] == 0)
        {
            for (int i = 1; i < ssa.Length; i++)
                if (ssa[i] != 0) { output[0] = InvariantFailure; return; }
            return;
        }
        if (ssa[1] == 0 || body[6] == 0) { output[0] = InvariantFailure; return; }

        uint methodToken = signature[3];
        uint methodRid = methodToken & 0x00ffffff;
        if (signature[0] == 0 || body[0] != 0 || (methodToken & 0xff000000) != 0x06000000 || methodRid == 0 ||
            (signature[1] & 0x2450u) != 0x10u || (signature[2] & 0x1037u) != 0 ||
            body[3] is not (2 or 3 or 6) || body[4] < 1 || body[5] != 0 ||
            body[6] != 1 || ssa[1] != 1 || ssa[2] != 1 || ssa[3] != body[7] ||
            ssa[4] != 0 || ssa[5] != 2 || ssa[6] != 0 || ssa[7] != body[3] - 1)
        { output[0] = InvariantFailure; return; }

        if (dependencies[0] != 0) { output[0] = dependencies[0]; return; }
        uint ownerToken = dependencies[3];
        if ((ownerToken & 0xff000000) != 0x02000000 || (ownerToken & 0x00ffffff) == 0)
        { output[0] = InvariantFailure; return; }
        if (dependencies[1] != 0 || dependencies[2] != 0)
        { output[0] = 11; return; }

        output[1] = 1;
        output[2] = methodToken;
        output[3] = ownerToken;
        output[4] = 1;
        output[5] = ssa[3];
        output[6] = ssa[4];
        output[7] = ssa[7];
    }
}
