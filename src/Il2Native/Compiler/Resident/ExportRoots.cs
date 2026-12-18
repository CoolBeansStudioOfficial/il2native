using System.Runtime.CompilerServices;

namespace Il2Native.Compiler.Resident;

// Validate declarations at import, then materialize names and normalized signatures.
// Later stages never need the CLI bytes for these facts.
internal static class ExportRoots
{
    internal const uint Invalid = 21;


    [InlineArray(2)]
    private struct Pair<T> { private T first; }

    internal static void Define<T, TOps, TSource>(TOps op, TSource image, ReadOnlySpan<T> metadata, ReadOnlySpan<T> info,
        int slots, int imageWords)
        where TOps : IQueueWords<T> where TSource : IByteSlice<T>, allows ref struct
    {
        Pair<T> state = default;
        state[0] = state[1] = op.Literal(0);
        op.Fold(info[26], state, new Attribute<T, TOps, TSource>(op, image, metadata, info, slots, imageWords));
        op.Store(op.Literal(2), op.IfEqual(info[3], op.Literal(0), op.Literal(0), op.Literal(1)), op.Literal(1));
        op.Store(op.Literal(0), state[0], op.Literal(1));
        op.Store(op.Literal(1), op.IfEqual(state[0], op.Literal(0), state[1], op.Literal(0)), op.Literal(1));
    }

    private readonly ref struct Attribute<T, TOps, TSource>(TOps op, TSource source, ReadOnlySpan<T> metadata,
        ReadOnlySpan<T> layout, int slots, int imageWords) : IRowStep<T> where TOps : IQueueWords<T>
        where TSource : IByteSlice<T>, allows ref struct
    {
        private readonly ReadOnlySpan<T> m = metadata, info = layout;
        private readonly TSource image = source;
        private T C(uint n) => op.Literal(n);
        private T Add(T a, uint b) => op.Add(a, C(b));
        private T Eq(T a, uint b) => op.IfEqual(a, C(b), C(1), C(0));
        private T Match(T at, ReadOnlySpan<byte> expected)
        {
            T yes = C(1);
            for (int i = 0; i < expected.Length; i++)
                yes = op.IfEqual(image.Read8(Add(at, (uint)i)), C(expected[i]), yes, C(0));
            return yes;
        }

        private (T Data, T Size) String(T at, T end)
        {
            T lead = image.Read8(at);
            T size = IntegerSignatures.Compressed(op, lead, image.Read8(Add(at, 1)), image.Read8(Add(at, 2)),
                image.Read8(Add(at, 3)), op.Subtract(end, at));
            T prefix = op.IfLess(lead, C(128), C(1), op.IfLess(lead, C(192), C(2), C(4)));
            return (op.Add(at, prefix), op.IfLess(at, end, size, C(0)));
        }

        public void Apply(T index, scoped Span<T> state)
        {
            T zero = C(0), one = C(1);
            var read = new ImageReader<T, TOps, TSource>(op, image);
            var types = new ArrayElement<T, TOps, TSource>(op, image, info, m);
            T stride = op.Add(info[6], op.Add(info[27], info[28]));
            T at = op.Add(info[25], op.Multiply(index, stride));
            T owner = types.Index(at, info[27]), ctorAt = op.Add(at, info[27]);
            T ctor = types.Index(ctorAt, info[28]);
            T member = op.Subtract(op.ShiftRight(ctor, 3), one);
            T match = op.And(Eq(op.And(owner, C(31)), 0), Eq(op.And(ctor, C(7)), 3));
            match = op.IfLess(member, info[23], match, zero);
            T memberStride = op.Add(info[24], op.Add(info[6], info[7]));
            T row = op.Add(info[22], op.Multiply(member, memberStride));
            T parent = types.Index(row, info[24]), memberName = op.Add(row, info[24]);
            match = op.And(match, Eq(op.And(parent, C(7)), 1));
            match = op.And(match, types.RuntimeType(Add(op.ShiftRight(parent, 3), 0x01000000),
                "UnmanagedCallersOnlyAttribute\0"u8, "System.Runtime.InteropServices\0"u8,
                "System.Runtime.InteropServices\0"u8));
            T signature = types.Index(op.Add(memberName, info[7]), info[6]);
            T valid = op.And(types.Name(memberName, ".ctor\0"u8),
                op.IfFits(signature, C(4), one, m[5], Match(op.Add(m[4], signature), [3, 0x20, 0, 1]), zero));
            T rid = op.ShiftRight(owner, 5), token = Add(rid, 0x06000000);
            T method = op.Add(m[1], op.Multiply(op.Subtract(rid, one), m[3]));
            valid = op.IfLess(op.Subtract(rid, one), m[2], valid, zero);
            valid = op.IfEqual(token, info[3], zero, valid);
            T blob = IntegerSignatures.Blob(op, image, info, method);
            var args = IntegerSignatures.List(op, image, m, op.IfEqual(match, one, blob, zero), false);
            T status = IntegerSignatures.CheckMethod(op, read.U16(method, 6), read.U16(method, 4), args.Status);
            valid = op.IfEqual(status, zero, valid, zero);
            valid = op.IfEqual(op.Add(args.Start, args.Count), args.End, valid, zero);
            valid = op.IfEqual(args.Result, C(IntegerSignatures.IntArray), zero, valid);

            T value = types.Index(op.Add(ctorAt, info[28]), info[6]);
            var attr = String(op.Add(m[4], value), op.Add(m[4], m[5]));
            T end = op.Add(attr.Data, attr.Size);
            valid = op.IfLess(value, m[5], valid, zero);
            valid = op.And(valid, Eq(read.U16(attr.Data), 1));
            T fields = read.U16(attr.Data, 2);
            T cursor = Add(attr.Data, 4), name = zero, length = zero;
            // EntryPoint and CallConvs are named fields, in either order.
            T seenConvs = zero;
            for (uint i = 0; i < 2; i++)
            {
                T active = op.IfLess(C(i), fields, one, zero);
                T entry = Match(cursor, "\u0053\u000e\u000aEntryPoint"u8);
                T conv = Match(cursor, "\u0053\u001d\u0050\u0009CallConvs"u8);
                T tag = op.Or(op.And(entry, Eq(length, 0)), op.And(conv, Eq(seenConvs, 0)));
                valid = op.IfEqual(active, one, op.And(valid, tag), valid);
                T payload = Add(cursor, 13);
                var text = String(payload, end);
                T take = op.And(active, entry);
                name = op.IfEqual(take, one, text.Data, name);
                length = op.IfEqual(take, one, text.Size, length);
                valid = op.IfEqual(take, one, op.IfEqual(text.Size, zero, zero, valid), valid);
                T n = read.U32(payload);
                Pair<T> skip = default;
                skip[0] = Add(payload, 4);
                skip[1] = valid;
                T array = op.And(active, conv);
                T fits = op.IfFits(skip[0], n, one, end, array, zero);
                op.Fold(op.IfEqual(op.And(match, fits), one, n, zero), skip,
                    new SkipTypes<T, TOps, TSource>(op, image, end));
                valid = op.IfEqual(array, one, op.And(fits, skip[1]), valid);
                seenConvs = op.Or(seenConvs, array);
                T next = op.IfEqual(entry, one, op.Add(text.Data, text.Size), skip[0]);
                cursor = op.IfEqual(active, one, next, cursor);
            }
            valid = op.IfLess(C(2), fields, zero, op.IfEqual(cursor, end, valid, zero));
            T named = op.IfEqual(length, zero, zero, match);
            T reserved = op.Or(op.And(Eq(length, 4), Match(name, "main"u8)),
                op.And(Eq(length, 5), op.Or(Match(name, "start"u8), Match(name, "fault"u8))));
            reserved = op.Or(reserved, op.And(Eq(length, 11), op.Or(Match(name, "faultMethod"u8), Match(name, "faultOffset"u8))));
            valid = op.IfEqual(reserved, one, zero, valid);
            Pair<T> check = default;
            check[0] = valid;
            check[1] = zero;
            op.Fold(op.IfEqual(op.And(named, valid), one, length, zero), check,
                new Utf8<T, TOps, TSource>(op, image, name));
            check[0] = op.IfEqual(check[1], zero, check[0], zero);
            const int header = ExportDirectory<T, TOps>.Header, strideWords = ExportDirectory<T, TOps>.Stride;
            // Separate packed payloads let declarations reuse a signature blob.
            uint nameBase = checked((uint)((header + slots * strideWords) * 4));
            uint typeBase = checked((nameBase + (uint)imageWords * 4) * 4);
            op.Fold(op.IfEqual(named, one, state[1], zero), check,
                new Unique<T, TOps, TSource>(op, image, token, name, length, C(nameBase)));
            T room = op.IfLess(state[1], C((uint)slots), one, zero);
            T emit = op.And(named, op.And(room, check[0]));
            T slot = Add(op.Multiply(state[1], C(strideWords)), header);
            T nameData = Add(name, nameBase), typeData = Add(args.Start, typeBase);
            op.Store(slot, token, emit);
            op.Store(Add(slot, ExportDirectory<T, TOps>.Arity), args.Count, emit);
            op.Store(Add(slot, ExportDirectory<T, TOps>.Parameters), typeData, emit);
            op.Store(Add(slot, ExportDirectory<T, TOps>.Result), AbiType(op, args.Result), emit);
            op.Store(Add(slot, ExportDirectory<T, TOps>.Name), nameData, emit);
            op.Store(Add(slot, ExportDirectory<T, TOps>.Length), length, emit);
            op.Fold(op.IfEqual(emit, one, length, zero), state,
                new Materialize<T, TOps, TSource>(op, image, name, nameData, false));
            op.Fold(op.IfEqual(emit, one, args.Count, zero), state,
                new Materialize<T, TOps, TSource>(op, image, args.Start, typeData, true));
            state[1] = op.Add(state[1], emit);
            T bad = op.IfEqual(named, one, op.And(room, check[0]), valid);
            state[0] = op.IfEqual(match, one, op.IfEqual(bad, zero, C(Invalid), state[0]), state[0]);
        }
    }

    private static T AbiType<T, TOps>(TOps op, T type) where TOps : IQueueWords<T>
    {
        T C(uint value) => op.Literal(value);
        T stack = IntegerSignatures.Stack(op, type);
        return op.IfEqual(type, C(IntegerSignatures.Void), C(ExportDirectory<T, TOps>.Void),
            op.IfEqual(stack, C(1), C(ExportDirectory<T, TOps>.Int32),
                op.IfEqual(stack, C(4), C(ExportDirectory<T, TOps>.NativeInt), C(ExportDirectory<T, TOps>.Int64))));
    }

    private readonly ref struct Materialize<T, TOps, TSource>(TOps op, TSource source, T start, T output, bool types)
        : IRowStep<T> where TOps : IQueueWords<T> where TSource : IByteSlice<T>, allows ref struct
    {
        private readonly TSource image = source;
        public void Apply(T index, scoped Span<T> state)
        {
            T value = image.Read8(op.Add(start, index));
            T offset = op.Add(output, index), one = op.Literal(1);
            if (!types)
            {
                op.StoreByte(offset, value, one);
                return;
            }
            T slot = op.ShiftRight(offset, 4);
            T word = op.Load(slot);
            T clear = ExportDirectory<T, TOps>.ShiftPair(op, op.Literal(3), offset, right: false);
            T kind = ExportDirectory<T, TOps>.ShiftPair(op, AbiType(op, value), offset, right: false);
            op.Store(slot, op.Or(op.Subtract(word, op.And(word, clear)), kind), one);
        }
    }

    private readonly ref struct SkipTypes<T, TOps, TSource>(TOps op, TSource source, T end) : IRowStep<T>
        where TOps : IWordOps<T> where TSource : IByteSlice<T>, allows ref struct
    {
        private readonly TSource image = source;
        public void Apply(T i, scoped Span<T> state)
        {
            T at = state[0], one = op.Literal(1), a = image.Read8(at);
            T n = IntegerSignatures.Compressed(op, a, image.Read8(op.Add(at, one)), image.Read8(op.Add(at, op.Literal(2))),
                image.Read8(op.Add(at, op.Literal(3))), op.Subtract(end, at));
            state[1] = op.IfLess(at, end, op.IfEqual(n, op.Literal(0), op.Literal(0), state[1]), op.Literal(0));
            state[0] = op.Add(op.Add(at, n), op.IfLess(a, op.Literal(128), one, op.IfLess(a, op.Literal(192), op.Literal(2), op.Literal(4))));
        }
    }

    // Each continuation is constrained by the preceding lead byte.
    // Reject overlong forms, surrogate code points and values above U+10FFFF.
    private readonly ref struct Utf8<T, TOps, TSource>(TOps op, TSource source, T name)
        : IRowStep<T> where TOps : IWordOps<T> where TSource : IByteSlice<T>, allows ref struct
    {
        private readonly TSource image = source;
        private T C(uint n) => op.Literal(n);
        public void Apply(T i, scoped Span<T> state)
        {
            T at = op.Add(name, i), b = image.Read8(at), previous = image.Read8(op.Subtract(at, C(1)));
            T min = op.IfEqual(previous, C(0xe0), C(0xa0), op.IfEqual(previous, C(0xf0), C(0x90), C(0x80)));
            T max = op.IfEqual(previous, C(0xed), C(0xa0), op.IfEqual(previous, C(0xf4), C(0x90), C(0xc0)));
            T tail = op.IfLess(b, min, C(0), op.IfLess(b, max, C(1), C(0)));
            T lead = op.IfLess(b, C(128), C(1), op.IfLess(op.Subtract(b, C(0xc2)), C(0x33), C(1), C(0)));
            T extra = op.IfLess(b, C(128), C(0), op.IfLess(b, C(0xe0), C(1), op.IfLess(b, C(0xf0), C(2), C(3))));
            state[0] = op.And(state[0], op.IfEqual(state[1], C(0), lead, tail));
            state[1] = op.IfEqual(state[1], C(0), extra, op.Subtract(state[1], C(1)));
        }
    }

    private readonly ref struct Unique<T, TOps, TSource>(TOps op, TSource source, T token, T name, T length, T nameBase)
        : IRowStep<T> where TOps : IIndexedWords<T> where TSource : IByteSlice<T>, allows ref struct
    {
        private readonly TSource image = source;
        public void Apply(T i, scoped Span<T> state)
        {
            T slot = op.Add(op.Literal(ExportDirectory<T, TOps>.Header),
                op.Multiply(i, op.Literal(ExportDirectory<T, TOps>.Stride)));
            T other = op.Subtract(op.Load(op.Add(slot, op.Literal(ExportDirectory<T, TOps>.Name))), nameBase);
            T size = op.Load(op.Add(slot, op.Literal(ExportDirectory<T, TOps>.Length)));
            state[0] = op.IfEqual(op.Load(slot), token, op.Literal(0), state[0]);
            state[1] = op.IfEqual(size, length, op.Literal(1), op.Literal(0));
            op.Fold(op.IfEqual(size, length, length, op.Literal(0)), state, new Compare<T, TOps, TSource>(op, image, name, other));
            state[0] = op.IfEqual(state[1], op.Literal(1), op.Literal(0), state[0]);
        }
    }

    private readonly ref struct Compare<T, TOps, TSource>(TOps op, TSource source, T a, T b) : IRowStep<T>
        where TOps : IWordOps<T> where TSource : IByteSlice<T>, allows ref struct
    {
        private readonly TSource image = source;
        public void Apply(T i, scoped Span<T> state) =>
            state[1] = op.IfEqual(image.Read8(op.Add(a, i)), image.Read8(op.Add(b, i)), state[1], op.Literal(0));
    }
}
