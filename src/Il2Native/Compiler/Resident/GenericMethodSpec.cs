namespace Il2Native.Compiler.Resident;

// Read the checked MethodSpec envelope (ECMA-335 II.22.29 and II.23.2.15).
// Owner is a token in the referencing image, not an instance identity.
// A MethodDef can identify the local definition immediately. A MemberRef
// still needs binding before a definition can be assigned.
internal static class GenericMethodSpec
{
    internal const uint ParameterlessScalar = 1, SubstitutedUnary = 2;

    internal static (T Valid, T Owner, T Arity, T Start, T End, T Definition, T PrimitiveArgument, T ClosedScalar) Read<T, TOps, TSource>(
        TOps op, TSource image, ReadOnlySpan<T> metadata, ReadOnlySpan<T> info, ReadOnlySpan<T> generics, T token)
        where TOps : IWordOps<T> where TSource : IByteSlice<T>, allows ref struct
    {
        T C(uint n) => op.Literal(n);
        T zero = C(0), one = C(1), two = C(2), four = C(4);
        var read = new ImageReader<T, TOps, TSource>(op, image);
        var specs = generics[MetadataRows.MethodSpec..MetadataRows.GenericConstraint];
        T rid = op.And(token, C(0xffffff)), ordinal = op.Subtract(rid, one);
        T at = op.Add(specs[0], op.Multiply(ordinal, specs[2]));
        T ownerWidth = specs[3], blobWidth = info[6];
        T Width(T width) => op.IfEqual(width, two, one, op.IfEqual(width, four, one, zero));
        T valid = op.IfLess(ordinal, specs[1], op.And(Width(ownerWidth), Width(blobWidth)), zero);
        valid = op.IfEqual(op.ShiftRight(token, 24), C(0x2b), valid, zero);
        T owner = op.IfEqual(ownerWidth, two, read.U16(at), read.U32(at));
        T ownerRid = op.ShiftRight(owner, 1), kind = op.And(owner, one);
        T ownerLimit = op.IfEqual(kind, zero, metadata[2], info[23]);
        valid = op.IfLess(op.Subtract(ownerRid, one), ownerLimit, valid, zero);
        T ownerToken = op.Or(ownerRid, op.IfEqual(kind, zero, C(0x06000000), C(0x0a000000)));

        T column = op.Add(at, ownerWidth);
        T index = op.IfEqual(blobWidth, two, read.U16(column), read.U32(column));
        var (payload, length) = Blob(op, image, metadata, index);
        T countAt = op.Add(payload, one), first = read.Byte(countAt);
        T arity = IntegerSignatures.Compressed(op, first, read.Byte(countAt, 1), read.Byte(countAt, 2),
            read.Byte(countAt, 3), op.IfEqual(length, zero, zero, op.Subtract(length, one)));
        T start = op.Add(countAt, Prefix(op, first)), end = op.Add(payload, length);
        valid = op.IfEqual(read.Byte(payload), C(0x0a), valid, zero);
        valid = op.IfEqual(arity, zero, zero, valid);
        valid = op.IfLess(length, op.Add(one, Prefix(op, first)), zero, valid);
        T bytes = op.Subtract(end, start);
        // Every encoded type has at least one byte, even if its meaning
        // must be determined in a generic context.
        valid = op.IfLess(bytes, arity, zero, valid);
        T firstType = read.Byte(op.IfEqual(valid, one, start, zero));
        T scalar = op.IfLess(op.Subtract(firstType, two), C(12), one, zero);
        scalar = op.Or(scalar, op.IfLess(op.Subtract(firstType, C(0x18)), two, one, zero));
        T primitive = op.IfEqual(arity, one, scalar, zero);
        T reserved = op.IfLess(firstType, two, one, zero); // END and VOID are not arguments.
        valid = op.IfEqual(reserved, one, zero, valid);
        valid = op.IfEqual(primitive, one, op.IfEqual(bytes, one, valid, zero), valid);

        // A MethodDef and a MemberRef store the generic method signature in
        // different tables but impose the same arity contract on a MethodSpec.
        T ownerOrdinal = op.Subtract(ownerRid, one);
        T definition = op.Add(metadata[1], op.Multiply(ownerOrdinal, metadata[3]));
        T defBlob = IntegerSignatures.Blob(op, image, info, definition);
        T refStride = op.Add(info[24], op.Add(info[7], blobWidth));
        T refSig = op.Subtract(op.Add(info[22], op.Multiply(ownerRid, refStride)), blobWidth);
        T refBlob = op.IfEqual(blobWidth, two, read.U16(refSig), read.U32(refSig));
        var (ownerSig, ownerLength) = Blob(op, image, metadata, op.IfEqual(kind, zero, defBlob, refBlob));
        T ownerCount = op.Add(ownerSig, one), ownerFirst = read.Byte(ownerCount);
        T ownerArity = IntegerSignatures.Compressed(op, ownerFirst, read.Byte(ownerCount, 1),
            read.Byte(ownerCount, 2), read.Byte(ownerCount, 3), C(uint.MaxValue));
        T minimum = op.Add(Prefix(op, ownerFirst), C(3)); // Header, arity, parameter count, result.
        valid = op.IfLess(ownerLength, minimum, zero, valid);
        valid = op.IfEqual(op.And(read.Byte(ownerSig), C(0x10)), C(0x10), valid, zero);
        valid = op.IfEqual(ownerArity, arity, valid, zero);

        T Keep(T value) => op.IfEqual(valid, one, value, zero);
        // With the source module, (Definition, PrimitiveArgument) is an
        // exact key for this small closed subset. Neither the MethodSpec
        // row nor its blob offset participates. Zero leaves binding open.
        T definitionToken = op.IfEqual(kind, zero, ownerToken, zero);
        T argument = op.IfEqual(primitive, one, firstType, zero);
        T closed = ClosedScalarTemplate(op, image, generics, definition, definitionToken, ownerSig, ownerLength, argument);
        return (valid, Keep(ownerToken), Keep(arity), Keep(start), Keep(end), Keep(definitionToken), Keep(argument), Keep(closed));
    }

    // Initial executable slice: one unconstrained method parameter on a
    // nongeneric declaring type, with a static i32() or substituted T(T) signature.
    // The normal IL importer still verifies the body after instantiation.
    private static T ClosedScalarTemplate<T, TOps, TSource>(TOps op, TSource image, ReadOnlySpan<T> generics,
        T definition, T token, T signature, T length, T argument)
        where TOps : IWordOps<T> where TSource : IByteSlice<T>, allows ref struct
    {
        T C(uint n) => op.Literal(n);
        T zero = C(0), one = C(1);
        T Eq(T value, uint n) => op.IfEqual(value, C(n), one, zero);
        var read = new ImageReader<T, TOps, TSource>(op, image);
        var parameter = generics[MetadataRows.GenericParam..MetadataRows.MethodSpec];
        var constraints = generics[MetadataRows.GenericConstraint..];
        T row = parameter[0], width = parameter[3], at = op.Add(row, C(4));
        T owner = op.IfEqual(width, C(2), read.U16(at), read.U32(at));
        T rid = op.And(token, C(0xffffff));
        T belongs = op.IfEqual(owner, op.Or(op.ShiftLeft(rid, 1), one), one, zero);
        T facts = op.And(Eq(parameter[1], 1), Eq(constraints[1], 0));
        facts = op.And(facts, op.And(Eq(read.U32(row), 0), belongs));
        T prefix = read.U32(signature);
        T closedConstant = op.And(Eq(length, 4), Eq(prefix, 0x08000110));
        T closedUnary = op.And(Eq(length, 7), Eq(prefix, 0x1e010110));
        closedUnary = op.And(closedUnary, Eq(read.U16(signature, 4), 0x1e00));
        closedUnary = op.And(closedUnary, Eq(read.Byte(signature, 6), 0));
        T integer = op.IfLess(op.Subtract(argument, C(IntegerSignatures.Boolean)), C(10), one, zero);
        integer = op.Or(integer, op.IfLess(op.Subtract(argument, C(IntegerSignatures.NativeInt)), C(2), one, zero));
        closedUnary = op.And(closedUnary, integer);
        T status = IntegerSignatures.CheckMethod(op, read.U16(definition, 6), read.U16(definition, 4), zero);
        T known = op.And(Eq(Eq(token, 0), 0), Eq(Eq(argument, 0), 0));
        T legal = op.And(known, op.And(facts, Eq(status, 0)));
        T shape = op.IfEqual(closedConstant, one, C(ParameterlessScalar),
            op.IfEqual(closedUnary, one, C(SubstitutedUnary), zero));
        return op.IfEqual(legal, one, shape, zero);
    }

    private static T Prefix<T, TOps>(TOps op, T lead) where TOps : IWordOps<T> =>
        op.IfLess(lead, op.Literal(128), op.Literal(1), op.IfLess(lead, op.Literal(192), op.Literal(2), op.Literal(4)));

    private static (T Start, T Length) Blob<T, TOps, TSource>(TOps op, TSource image, ReadOnlySpan<T> metadata, T index)
        where TOps : IWordOps<T> where TSource : IByteSlice<T>, allows ref struct
    {
        var read = new ImageReader<T, TOps, TSource>(op, image);
        T zero = op.Literal(0), bound = metadata[5], blob = op.Add(metadata[4], index);
        T left = op.IfLess(index, bound, op.Subtract(bound, index), zero);
        T lead = read.Byte(blob);
        T length = IntegerSignatures.Compressed(op, lead, read.Byte(blob, 1), read.Byte(blob, 2), read.Byte(blob, 3), left);
        return (op.Add(blob, Prefix(op, lead)), op.IfEqual(index, zero, zero, length));
    }
}
