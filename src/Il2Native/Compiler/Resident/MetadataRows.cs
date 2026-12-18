using System.Runtime.CompilerServices;

namespace Il2Native.Compiler.Resident;

/// <summary>Resolve the CLI tables, entry signature and declaring-type layout in one pass.</summary>
internal static class MetadataRows
{
    private const int Cursor = 0, Valid = 1, Tables = 2, Blobs = 4, Strings = 6, Guids = 8;
    // Each table has a checked offset, row count, stride and owner index width.
    internal const int GenericParam = 0, MethodSpec = 4, GenericConstraint = 8, GenericWords = 12;
    internal const int VersionWords = 5; // present plus the full ModuleVersionId
    [InlineArray(10)]
    private struct Streams<T> { private T first; }

    private readonly ref struct StreamStep<T, TOps, TSource>(TOps op, TSource source, T root, T size, bool moduleIdentity)
        : IRowStep<T> where TOps : IWordOps<T> where TSource : IByteSlice<T>, allows ref struct
    {
        private readonly TSource image = source;

        public void Apply(T index, scoped Span<T> state)
        {
            var read = new ImageReader<T, TOps, TSource>(op, image);
            T zero = op.Literal(0), one = op.Literal(1);
            T at = state[Cursor], end = op.Add(root, size);
            T offset = read.U32(at), bytes = read.U32(at, 4);
            T name = read.At(at, 8);
            T left = op.Subtract(end, name);
            T length = image.IndexOfZero(name, op.IfLess(left, op.Literal(32), left, op.Literal(32)));
            T padded = op.And(read.At(length, 4), op.Literal(0xfffffffc));
            T ok = op.And(state[Valid], read.Fits(at, op.Literal(8), end));
            ok = op.IfLess(length, op.Literal(32), ok, zero);
            ok = op.And(ok, read.Fits(name, padded, end));
            ok = op.And(ok, read.Fits(offset, bytes, size));
            state[Cursor] = op.Add(name, padded);
            state[Valid] = ok;

            // A present stream has a nonzero absolute address, even when empty.
            T address = op.Add(root, offset);
            Match(state, Tables, name, length, "#~"u8, address, bytes);
            Match(state, Blobs, name, length, "#Blob"u8, address, bytes);
            Match(state, Strings, name, length, "#Strings"u8, address, bytes);
            if (moduleIdentity)
                Match(state, Guids, name, length, "#GUID"u8, address, bytes);
        }

        private void Match(scoped Span<T> state, int slot, T name, T length,
            ReadOnlySpan<byte> expected, T address, T bytes)
        {
            T zero = op.Literal(0), one = op.Literal(1);
            T match = op.IfEqual(length, op.Literal((uint)expected.Length), one, zero);
            for (int i = 0; i < expected.Length; i++)
            {
                T value = image.Read8(op.Add(name, op.Literal((uint)i)));
                match = op.IfEqual(value, op.Literal(expected[i]), match, zero);
            }
            T unique = op.IfEqual(state[slot], zero, state[Valid], zero);
            state[Valid] = op.IfEqual(match, one, unique, state[Valid]);
            state[slot] = op.IfEqual(match, one, address, state[slot]);
            state[slot + 1] = op.IfEqual(match, one, bytes, state[slot + 1]);
        }
    }

    // Counts are packed in table order. Split the mask into two u32 words
    // so rank uses the same primitives on every device.
    private readonly ref struct Counts<T, TOps, TSource>(TOps op, TSource source, T start, T low, T high)
        where TOps : IWordOps<T> where TSource : IByteSlice<T>, allows ref struct
    {
        private readonly TSource image = source;
        internal T this[int table]
        {
            get
            {
                T mask = table < 32 ? low : high;
                uint bit = 1u << (table & 31);
                T rank = op.PopCount(op.And(mask, op.Literal(bit - 1)));
                if (table >= 32) rank = op.Add(rank, op.PopCount(low));
                T count = image.Gather32(start, rank, op.Literal(4));
                return op.IfEqual(op.And(mask, op.Literal(bit)), op.Literal(0), op.Literal(0), count);
            }
        }
    }

    internal static void Define<T, TOps, TSource>(TOps op, TSource image, ReadOnlySpan<T> header,
        Span<T> row, Span<T> signature, Span<T> layout, Span<T> nesting = default, Span<T> generics = default,
        Span<T> moduleVersion = default, Span<T> moduleName = default)
        where TOps : IWordOps<T> where TSource : IByteSlice<T>, allows ref struct
    {
        if (header.Length != 8 || row.Length != 8 || signature.Length != 8 || layout.Length != 22 ||
            (!nesting.IsEmpty && nesting.Length != 3) || (!generics.IsEmpty && generics.Length != GenericWords) ||
            (!moduleVersion.IsEmpty && moduleVersion.Length != VersionWords) || (!moduleName.IsEmpty && moduleName.Length != 1))
            throw new ArgumentException("Invalid metadata row width");
        var read = new ImageReader<T, TOps, TSource>(op, image);
        T C(uint n) => op.Literal(n);
        T zero = C(0), one = C(1), two = C(2), four = C(4);
        T root = header[4], size = header[5];
        T valid = read.Fits(root, size, image.Length);
        valid = op.IfLess(size, C(20), zero, valid);
        valid = op.IfEqual(read.U32(root), C(0x424a5342), valid, zero);
        T version = read.U32(root, 12);
        valid = op.IfEqual(version, zero, zero, valid);
        valid = op.IfEqual(op.And(version, C(3)), zero, valid, zero);
        valid = op.And(valid, read.Fits(C(20), version, size));
        T directory = op.Add(read.At(root, 16), version);
        T count = read.U16(directory, 2);
        T cursor = read.At(directory, 4);
        // Every stream header needs eight fixed bytes and a padded name.
        valid = op.IfFits(cursor, count, C(12), op.Add(root, size), valid, zero);
        valid = op.IfEqual(header[0], zero, valid, zero);
        Streams<T> streams = default;
        streams[Cursor] = cursor;
        streams[Valid] = valid;
        for (int i = 2; i < 10; i++) streams[i] = zero;
        op.Fold(op.IfEqual(valid, one, count, zero), streams,
            new StreamStep<T, TOps, TSource>(op, image, root, size, !moduleVersion.IsEmpty));

        T tables = streams[Tables], blob = streams[Blobs];
        T directoryOk = op.IfEqual(tables, zero, zero, streams[Valid]);
        directoryOk = op.IfEqual(blob, zero, zero, directoryOk);
        T tableSize = streams[Tables + 1], end = op.Add(tables, tableSize);
        T heaps = read.Byte(tables, 6);
        T low = read.U32(tables, 8), high = read.U32(tables, 12);
        T countStart = read.At(tables, 24);
        T countWords = op.Add(op.PopCount(low), op.PopCount(high));
        T extra = op.IfEqual(op.And(heaps, C(0x40)), zero, zero, four);
        T position = op.Add(op.Add(countStart, op.ShiftLeft(countWords, 2)), extra);
        T tablesOk = op.IfLess(tableSize, C(24), zero, one);
        tablesOk = op.IfLess(high, C(1 << 13), tablesOk, zero);
        tablesOk = op.IfLess(end, position, zero, tablesOk);
        var counts = new Counts<T, TOps, TSource>(op, image, countStart, low, high);

        T HeapWidth(uint flag) => op.IfEqual(op.And(heaps, C(flag)), zero, two, four);
        T Width(T rows, uint threshold = 65536) => op.IfLess(rows, C(threshold), two, four);
        T Max(T a, T b) => op.IfLess(a, b, b, a);
        T strings = HeapWidth(1), guids = HeapWidth(2), blobs = HeapWidth(4);
        T modules = counts[0], refs = counts[1], types = counts[2], fields = counts[4];
        T pointers = counts[5], methods = counts[6];
        T fieldWidth = Width(fields), methodWidth = Width(methods);
        T scope = Width(Max(Max(modules, counts[26]), Max(counts[35], refs)), 16384);
        T typeRef = Width(Max(types, Max(refs, counts[27])), 16384);
        T names = op.Add(strings, strings);
        T typeStride = op.Add(op.Add(four, names), op.Add(typeRef, op.Add(fieldWidth, methodWidth)));
        T methodStride = op.Add(op.Add(C(8), strings), op.Add(blobs, Width(counts[8])));

        void Advance(T rows, T stride)
        {
            tablesOk = op.IfFits(position, rows, stride, end, tablesOk, zero);
            position = op.Add(position, op.Multiply(rows, stride));
        }
        T moduleAt = position;
        Advance(modules, op.Add(op.Add(two, strings), op.Multiply(C(3), guids)));
        if (!moduleName.IsEmpty)
            moduleName[0] = op.IfEqual(modules, one,
                op.IfEqual(op.And(directoryOk, tablesOk), one, op.Add(moduleAt, two), zero), zero);
        if (!moduleVersion.IsEmpty)
        {
            // The Module row's GUID index is one-based, including for a
            // wide heap. Guard the full range before exposing its value.
            T guidIndexAt = op.Add(op.Add(moduleAt, two), strings);
            T guidIndex = op.IfEqual(guids, two, read.U16(guidIndexAt), read.U32(guidIndexAt));
            T guidBase = streams[Guids], index = op.Subtract(guidIndex, one);
            T present = op.And(directoryOk, tablesOk);
            present = op.IfEqual(modules, one, present, zero);
            present = op.IfEqual(guidBase, zero, zero, present);
            present = op.IfFits(zero, guidIndex, C(16), streams[Guids + 1], present, zero);
            present = op.IfEqual(guidIndex, zero, zero, present);
            T guidAt = op.Add(guidBase, op.Multiply(index, C(16)));
            moduleVersion[0] = present;
            for (uint word = 0; word < 4; word++)
                moduleVersion[(int)word + 1] = op.IfEqual(present, one, read.U32(guidAt, word * 4), zero);
        }
        T refsAt = position;
        Advance(refs, op.Add(scope, names));
        T typeOffset = position;
        Advance(types, typeStride);
        Advance(counts[3], fieldWidth);
        Advance(fields, op.Add(op.Add(two, strings), blobs));
        Advance(pointers, methodWidth);
        T methodOffset = position;
        Advance(methods, methodStride);

        // Walk tables 7..16 to locate StandAloneSig. A coded index widens
        // when any referenced table exhausts the bits remaining after its tag.
        T parameters = counts[8], memberRefs = counts[10], security = counts[14], locals = counts[17];
        T parent = Width(Max(Max(types, refs), Max(Max(counts[26], methods), counts[27])), 8192);
        T attributeRows = zero;
        ReadOnlySpan<int> attributeTables = [6,4,1,2,8,9,10,0,14,23,20,17,26,27,32,35,38,39,40,42,44,43];
        foreach (int table in attributeTables) attributeRows = Max(attributeRows, counts[table]);
        T typeWidth = Width(types);
        Advance(counts[7], Width(parameters));
        Advance(parameters, op.Add(four, strings));
        Advance(counts[9], op.Add(typeWidth, typeRef));
        T membersAt = position;
        Advance(memberRefs, op.Add(parent, op.Add(strings, blobs)));
        Advance(counts[11], op.Add(op.Add(two, blobs), Width(Max(Max(fields, parameters), counts[23]), 16384)));
        T attributesAt = position, ownerWidth = Width(attributeRows, 2048);
        T ctorWidth = Width(Max(methods, memberRefs), 8192);
        Advance(counts[12], op.Add(blobs, op.Add(ownerWidth, ctorWidth)));
        Advance(counts[13], op.Add(blobs, Width(Max(fields, parameters), 32768)));
        Advance(security, op.Add(op.Add(two, blobs), Width(Max(Max(types, methods), counts[32]), 16384)));
        Advance(counts[15], op.Add(C(6), typeWidth));
        Advance(counts[16], op.Add(four, fieldWidth));
        T localOffset = position;
        Advance(locals, blobs);
        // Walk the remaining tables up to AssemblyRef for primitive TypeRef
        // resolution. Keep failures local to consumers of this extra layout.
        T methodTablesOk = tablesOk;
        T events = counts[20], properties = counts[23], modulesRef = counts[26];
        Advance(counts[18], op.Add(typeWidth, Width(events)));
        Advance(counts[19], Width(events));
        Advance(events, op.Add(two, op.Add(strings, typeRef)));
        Advance(counts[21], op.Add(typeWidth, Width(properties)));
        Advance(counts[22], Width(properties));
        Advance(properties, op.Add(two, op.Add(strings, blobs)));
        Advance(counts[24], op.Add(two, op.Add(methodWidth, Width(Max(events, properties), 32768))));
        Advance(counts[25], op.Add(typeWidth, op.Multiply(two, Width(Max(methods, memberRefs), 32768))));
        Advance(modulesRef, strings);
        Advance(counts[27], blobs);
        Advance(counts[28], op.Add(op.Add(two, Width(Max(fields, methods), 32768)), op.Add(strings, Width(modulesRef))));
        Advance(counts[29], op.Add(four, fieldWidth));
        Advance(counts[30], C(8));
        Advance(counts[31], four);
        T identity = position;
        Advance(counts[32], op.Add(C(16), op.Add(blobs, names)));
        T validIdentity = op.And(tablesOk, op.IfEqual(counts[32], one, one, zero));
        Advance(counts[33], four);
        Advance(counts[34], C(12));
        T assembliesAt = position, assemblyStride = op.Add(C(12), op.Add(names, op.Add(blobs, blobs)));
        Advance(counts[35], assemblyStride);
        T assemblies = op.IfEqual(tablesOk, one, counts[35], zero);
        if (!nesting.IsEmpty || !generics.IsEmpty)
        {
            Advance(counts[36], op.Add(four, Width(counts[35])));
            Advance(counts[37], op.Add(C(12), Width(counts[35])));
            Advance(counts[38], op.Add(four, op.Add(strings, blobs)));
            T implementation = Width(Max(counts[38], Max(counts[35], counts[39])), 16384);
            Advance(counts[39], op.Add(C(8), op.Add(names, implementation)));
            Advance(counts[40], op.Add(C(8), op.Add(strings, implementation)));
            T nestedAt = position, nestedStride = op.Add(typeWidth, typeWidth);
            Advance(counts[41], nestedStride);
            T validNesting = op.And(tablesOk, directoryOk);
            if (!nesting.IsEmpty)
            {
                nesting[0] = op.IfEqual(validNesting, one, nestedAt, zero);
                nesting[1] = op.IfEqual(validNesting, one, counts[41], zero);
                nesting[2] = typeWidth;
            }
            if (!generics.IsEmpty)
            {
                // ECMA-335 II.22: definitions, call-site substitutions and
                // constraints are distinct rows, not interchangeable tokens.
                T parametersAt = position, parameterOwner = Width(Max(types, methods), 32768);
                T parameterStride = op.Add(four, op.Add(parameterOwner, strings));
                Advance(counts[42], parameterStride);
                T specsAt = position, specOwner = Width(Max(methods, memberRefs), 32768);
                T specStride = op.Add(specOwner, blobs);
                Advance(counts[43], specStride);
                T constraintsAt = position, constraintOwner = Width(counts[42]);
                T constraintStride = op.Add(constraintOwner, typeRef);
                Advance(counts[44], constraintStride);
                T genericOk = op.And(directoryOk, tablesOk);
                WriteGeneric(op, generics[GenericParam..MethodSpec], genericOk,
                    parametersAt, counts[42], parameterStride, parameterOwner);
                WriteGeneric(op, generics[MethodSpec..GenericConstraint], genericOk,
                    specsAt, counts[43], specStride, specOwner);
                WriteGeneric(op, generics[GenericConstraint..], genericOk,
                    constraintsAt, counts[44], constraintStride, constraintOwner);
            }
        }
        tablesOk = methodTablesOk;

        T token = header[6], rid = op.And(token, C(0xffffff));
        T entry = op.Add(methodOffset, op.Multiply(op.Subtract(rid, one), methodStride));
        T rva = read.U32(entry);
        T entryOk = op.IfEqual(op.And(token, C(0xff000000)), C(0x06000000), one, zero);
        entryOk = op.IfEqual(rid, zero, zero, entryOk);
        entryOk = op.IfLess(methods, rid, zero, entryOk);
        entryOk = op.IfEqual(rva, zero, zero, entryOk);
        entryOk = op.IfEqual(token, zero, one, entryOk);
        entryOk = op.IfEqual(op.And(header[7], C(0x10)), zero, entryOk, zero);

        T status = op.IfEqual(entryOk, one, zero, C(6));
        status = op.IfEqual(tablesOk, one, status, C(5));
        status = op.IfEqual(directoryOk, one, status, four);
        status = op.IfEqual(header[0], zero, status, header[0]);
        T Emit(T value) => op.IfEqual(status, zero, value, zero);
        T hasEntry = Emit(token);
        T Entry(T value) => op.IfEqual(hasEntry, zero, zero, value);
        row[0] = status;
        row[1] = Emit(op.IfEqual(methods, zero, zero, methodOffset));
        row[2] = Emit(methods);
        row[3] = Emit(methodStride);
        row[4] = Emit(blob);
        row[5] = Emit(streams[Blobs + 1]);
        row[6] = Entry(entry);
        row[7] = Entry(rva);

        T sig = op.Add(read.At(entry, 8), strings);
        signature[0] = Entry(op.IfEqual(blobs, two, read.U16(sig), read.U32(sig)));
        signature[1] = Entry(read.U16(entry, 6));
        signature[2] = Entry(read.U16(entry, 4));
        signature[3] = hasEntry;
        signature[4] = Emit(localOffset);
        signature[5] = Emit(locals);
        signature[6] = Emit(blobs);
        signature[7] = Emit(strings);
        layout[0] = Emit(typeOffset);
        // MethodPtr changes MethodList semantics. Reject that indirection during scan.
        layout[1] = Emit(op.IfEqual(pointers, zero, types, zero));
        layout[2] = Emit(typeStride);
        layout[3] = Emit(methodWidth);
        layout[4] = Emit(streams[Strings]);
        layout[5] = Emit(streams[Strings + 1]);
        layout[6] = Emit(strings);
        layout[7] = Emit(rid);
        layout[8] = Emit(refsAt);
        layout[9] = Emit(refs);
        layout[10] = Emit(scope);
        layout[11] = Emit(assembliesAt);
        layout[12] = Emit(assemblies);
        layout[13] = Emit(assemblyStride);
        layout[14] = Emit(membersAt);
        layout[15] = Emit(memberRefs);
        layout[16] = Emit(parent);
        layout[17] = Emit(attributesAt);
        layout[18] = Emit(counts[12]);
        layout[19] = Emit(ownerWidth);
        layout[20] = Emit(ctorWidth);
        layout[21] = Emit(op.IfEqual(validIdentity, one, identity, zero));
    }

    private static void WriteGeneric<T, TOps>(TOps op, Span<T> row, T valid, T at, T count, T stride, T owner)
        where TOps : IWordOps<T>
    {
        T zero = op.Literal(0), one = op.Literal(1);
        valid = op.IfEqual(count, zero, zero, valid);
        row[0] = op.IfEqual(valid, one, at, zero);
        row[1] = op.IfEqual(valid, one, count, zero);
        row[2] = op.IfEqual(valid, one, stride, zero);
        row[3] = op.IfEqual(valid, one, owner, zero);
    }
}
