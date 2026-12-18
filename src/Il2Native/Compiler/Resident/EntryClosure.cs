namespace Il2Native.Compiler.Resident;

/// <summary>Checks a local i32 entry summary before publishing the reached root.</summary>
internal static class EntryClosure
{
    internal const uint Library = 4;

    internal static void Verify(ReadOnlySpan<uint> signature, ReadOnlySpan<uint> body,
        ReadOnlySpan<uint> ssa, ReadOnlySpan<uint> dependencies,
        ReadOnlySpan<uint> moduleBody, ReadOnlySpan<uint> ownerBody, Span<uint> output) =>
        Define<uint, ScalarWords>(default, signature, body, ssa, dependencies, moduleBody, ownerBody, output);

    internal static void Define<T, TOps>(TOps op, ReadOnlySpan<T> signature, ReadOnlySpan<T> body,
        ReadOnlySpan<T> ssa, ReadOnlySpan<T> dependencies, ReadOnlySpan<T> moduleBody,
        ReadOnlySpan<T> ownerBody, Span<T> output) where TOps : IWordOps<T>
    {
        if (signature.Length != 4 || body.Length != 8 || ssa.Length != 8 || dependencies.Length != 4 ||
            moduleBody.Length != 8 || ownerBody.Length != 8 || output.Length != 8)
            throw new ArgumentException("Invalid closure row width");

        T zero = op.Literal(0), one = op.Literal(1), invalid = op.Literal(uint.MaxValue);
        T Present(T value) => op.IfEqual(value, zero, zero, one);
        T Prior(T error, T otherwise) => op.IfEqual(error, zero, otherwise, error);
        T Require(T value, T expected, T otherwise) => op.IfEqual(value, expected, otherwise, invalid);
        T Token(T token, uint table, T otherwise) =>
            Require(op.And(token, op.Literal(0xff000000)), op.Literal(table),
                Require(Present(op.And(token, op.Literal(0xffffff))), one, otherwise));

        // Build from lowest to highest priority. Even a valid initializer body
        // remains pending until its effects have been established.
        T status = op.IfEqual(op.Or(dependencies[1], dependencies[2]), zero, zero, op.Literal(11));
        status = Require(Present(dependencies[1]), Present(moduleBody[3]), status);
        status = Require(Present(dependencies[2]), Present(ownerBody[3]), status);
        status = Prior(moduleBody[0], Prior(ownerBody[0], status));
        status = Token(dependencies[3], 0x02000000, status);
        status = Prior(dependencies[0], status);

        // Library methods were independently signature-checked during root
        // discovery and imported as ordinary callees. No CLI entry contract.
        T exports = Require(signature[3], zero, status);
        status = Token(signature[3], 0x06000000, status);
        status = Require(Present(signature[0]), one, status);
        status = Require(op.And(signature[1], op.Literal(0x2450)), op.Literal(0x10), status);
        status = Require(op.And(signature[2], op.Literal(0x1037)), zero, status);
        status = Require(body[0], zero, status);
        status = op.IfEqual(body[5], zero, status, Token(body[5], 0x11000000, status));
        status = Require(Present(body[4]), one, status);
        status = Require(ssa[2], one, status);
        status = Require(ssa[4], zero, status);
        T general = Require(body[6], zero, status);
        general = op.IfLess(ssa[7], body[3], general, invalid);
        general = Require(body[7], zero, general);
        general = Require(Present(ssa[5]), one, general);
        general = op.IfLess(ssa[3], ssa[5], invalid, general);
        general = op.IfLess(body[3], ssa[3], invalid, general);
        // Switch tables can have more than two edges per reachable instruction.
        general = op.IfLess(op.Add(body[3], body[3]), ssa[6], invalid, general);
        general = op.IfLess(ssa[6], op.Subtract(ssa[5], one), invalid, general);
        status = Require(ssa[7], op.Subtract(body[3], one), status);
        status = Require(body[6], one, status);
        T size = body[3];
        T sizeOk = op.IfEqual(size, op.Literal(2), one,
            op.IfEqual(size, op.Literal(3), one, op.IfEqual(size, op.Literal(6), one, zero)));
        status = Require(sizeOk, one, status);
        status = Require(ssa[1], one, status);
        status = Require(ssa[3], body[7], status);
        status = Require(ssa[6], zero, status);
        status = Require(ssa[5], op.Literal(2), status);
        status = op.IfEqual(ssa[1], op.Literal(3), general, status);

        T payload = zero;
        for (int i = 1; i < ssa.Length; i++) payload = op.Or(payload, ssa[i]);
        T candidate = op.Or(ssa[1], body[6]);
        status = op.IfEqual(candidate, zero, Require(payload, zero, zero), status);
        status = op.IfEqual(ssa[1], op.Literal(Library), exports, status);
        status = Prior(ssa[0], status);
        T accepted = op.IfEqual(status, zero, Present(candidate), zero);
        output[0] = status;
        output[1] = op.IfEqual(accepted, one, ssa[1], zero);
        output[2] = op.IfEqual(accepted, one, signature[3], zero);
        output[3] = op.IfEqual(accepted, one, dependencies[3], zero);
        output[4] = accepted;
        output[5] = op.IfEqual(accepted, one, ssa[3], zero);
        output[6] = op.IfEqual(accepted, one, ssa[4], zero);
        output[7] = op.IfEqual(accepted, one, ssa[7], zero);
    }
}
