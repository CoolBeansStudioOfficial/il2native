using System.Runtime.CompilerServices;
using static Il2Native.Compiler.Resident.ImageCatalog;

namespace Il2Native.Compiler.Resident;

// Resolve reached direct MemberRef calls. Restrict this path to unsigned,
// neutral-culture assemblies and public, top-level types. Signatures in the
// supported subset contain only primitive codes, so byte equality is exact.
internal static class MemberBinding
{
    internal const uint Unresolved = 22;

    [InlineArray(3)]
    private struct Match<T> { private T first; }
    private readonly record struct Slice<T>(T At, T Size);
    private readonly record struct Request<T>(T Version, Slice<T> Assembly, Slice<T> Namespace,
        Slice<T> Type, Slice<T> Method, Slice<T> Signature);

    private readonly ref struct Reader<T, TOps, TSource>(TOps op, TSource source, ReadOnlySpan<T> record)
        where TOps : IIndexedWords<T> where TSource : IByteSlice<T>, allows ref struct
    {
        private readonly TSource bytes = source;
        private readonly ReadOnlySpan<T> data = record;
        private T C(uint v) => op.Literal(v);
        internal T Add(T a, uint b) => op.Add(a, C(b));
        internal T Eq(T a, uint b) => op.IfEqual(a, C(b), C(1), C(0));
        internal T At(T start, T ordinal, T stride) => op.Add(start, op.Multiply(ordinal, stride));
        internal T I(int field) => data[Info + field];
        internal T M(int field) => data[Methods + field];
        internal T Absolute(T at) => op.Add(data[0], at);
        internal T Index(T at, T width)
        {
            var image = new ImageWindow<T, TOps, TSource>(op, bytes, data[0], data[1]);
            var read = new ImageReader<T, TOps, ImageWindow<T, TOps, TSource>>(op, image);
            return op.IfEqual(width, C(2), read.U16(at), read.U32(at));
        }
        internal Slice<T> Name(T at)
        {
            T index = Index(at, I(7));
            T remaining = op.IfLess(index, I(13), op.Subtract(I(13), index), C(0));
            T start = Absolute(op.Add(I(12), index));
            return new(start, bytes.IndexOfZero(start, remaining));
        }
        internal Slice<T> Blob(T at)
        {
            T index = Index(at, I(6)), start = Absolute(op.Add(M(4), index));
            T available = op.IfLess(index, M(5), op.Subtract(M(5), index), C(0));
            T first = bytes.Read8(start);
            T size = IntegerSignatures.Compressed(op, first, bytes.Read8(Add(start, 1)),
                bytes.Read8(Add(start, 2)), bytes.Read8(Add(start, 3)), available);
            return new(op.Add(start, op.IfLess(first, C(128), C(1), op.IfLess(first, C(192), C(2), C(4)))), size);
        }
        internal T Same(Slice<T> a, Slice<T> b)
        {
            T zero = C(0), one = C(1);
            Match<T> state = default;
            state[0] = op.IfEqual(a.Size, b.Size, op.IfEqual(a.Size, C(uint.MaxValue), zero, one), zero);
            state[1] = state[2] = zero;
            op.Fold(op.IfEqual(state[0], one, a.Size, zero), state,
                new Compare<T, TOps, TSource>(op, bytes, a.At, b.At));
            return state[0];
        }
    }

    private readonly ref struct Compare<T, TOps, TSource>(TOps op, TSource source, T a, T b) : IRowStep<T>
        where TOps : IIndexedWords<T> where TSource : IByteSlice<T>, allows ref struct
    {
        private readonly TSource bytes = source;
        public void Apply(T i, scoped Span<T> state) =>
            state[0] = op.IfEqual(bytes.Read8(op.Add(a, i)), bytes.Read8(op.Add(b, i)), state[0], op.Literal(0));
    }

    internal readonly ref struct Bind<T, TOps, TSource>(TOps op, TOps catalog, TSource source,
        ReadOnlySpan<T> record, T offset) : IRowStep<T>
        where TOps : IIndexedWords<T> where TSource : IByteSlice<T>, allows ref struct
    {
        private readonly TSource bytes = source;
        private readonly ReadOnlySpan<T> data = record;
        private T C(uint n) => op.Literal(n);
        public void Apply(T index, scoped Span<T> state)
        {
            T zero = C(0), one = C(1), stride = C(IntegerGraph.Stride);
            T pc = op.Load(op.Add(op.Add(offset, op.Multiply(index, stride)), C(IntegerGraph.Queue)));
            T field = op.Add(op.Add(offset, op.Multiply(pc, stride)), C(IntegerGraph.Literal));
            T token = op.Load(field);
            T local = op.Add(data[2], token);
            Match<T> match = default;
            match[0] = match[1] = match[2] = zero;
            T external = op.IfEqual(op.ShiftRight(token, 24), C(10), one, zero);
            op.Fold(external, match, new Resolve<T, TOps, TSource>(op, catalog, bytes, data, token));
            T ok = op.And(op.IfEqual(match[0], one, one, zero), op.IfEqual(match[1], one, one, zero));
            state[0] = op.IfEqual(external, one, op.IfEqual(ok, one, state[0], C(Unresolved)), state[0]);
            op.Store(field, op.IfEqual(external, one, match[2], local), one);
        }
    }

    private readonly ref struct Resolve<T, TOps, TSource>(TOps op, TOps catalog, TSource source,
        ReadOnlySpan<T> record, T token) : IRowStep<T>
        where TOps : IIndexedWords<T> where TSource : IByteSlice<T>, allows ref struct
    {
        private readonly TSource bytes = source;
        private readonly ReadOnlySpan<T> data = record;
        private T C(uint n) => op.Literal(n);
        public void Apply(T i, scoped Span<T> state)
        {
            var r = new Reader<T, TOps, TSource>(op, bytes, data);
            T zero = C(0), one = C(1);
            T member = r.At(r.I(22), op.Subtract(token, C(0x0a000001)), op.Add(r.I(24), op.Add(r.I(7), r.I(6))));
            T parent = r.Index(member, r.I(24)), name = op.Add(member, r.I(24));
            T typeId = op.Subtract(op.ShiftRight(parent, 3), one);
            T valid = op.IfLess(typeId, r.I(17), r.Eq(op.And(parent, C(7)), 1), zero);
            T type = r.At(r.I(16), typeId, op.Add(r.I(18), op.Add(r.I(7), r.I(7))));
            T scope = r.Index(type, r.I(18)), typeName = op.Add(type, r.I(18));
            T assemblyId = op.Subtract(op.ShiftRight(scope, 2), one);
            valid = op.IfLess(assemblyId, r.I(20), op.And(valid, r.Eq(op.And(scope, C(3)), 2)), zero);
            T assembly = r.At(r.I(19), assemblyId, r.I(21));
            T assemblyName = op.Add(r.Add(assembly, 12), r.I(6));
            valid = op.And(valid, r.Eq(r.Index(r.Add(assembly, 12), r.I(6)), 0));
            valid = op.And(valid, r.Eq(r.Index(op.Add(assemblyName, r.I(7)), r.I(7)), 0));
            valid = op.And(valid, r.Eq(r.Index(r.Add(assembly, 8), C(4)), 0));
            var request = new Request<T>(r.Absolute(assembly), r.Name(assemblyName), r.Name(op.Add(typeName, r.I(7))),
                r.Name(typeName), r.Name(name), r.Blob(op.Add(name, r.I(7))));
            op.Fold(op.IfEqual(valid, one, C((uint)(catalog.Capacity / Width)), zero), state,
                new Assembly<T, TOps, TSource>(op, catalog, bytes, request));
        }
    }

    private readonly ref struct Assembly<T, TOps, TSource>(TOps op, TOps catalog, TSource source, Request<T> key) : IRowStep<T>
        where TOps : IIndexedWords<T> where TSource : IByteSlice<T>, allows ref struct
    {
        private readonly TSource bytes = source;
        private T C(uint n) => op.Literal(n);
        public void Apply(T i, scoped Span<T> state)
        {
            Record<T> row = default;
            Read(catalog, op.Multiply(i, C(Width)), row);
            var r = new Reader<T, TOps, TSource>(op, bytes, row);
            T identity = r.I(29), name = op.Add(r.Add(identity, 16), r.I(6));
            T ok = op.IfEqual(identity, C(0), C(0), r.Same(key.Assembly, r.Name(name)));
            ok = op.And(ok, r.Same(new(key.Version, C(8)), new(r.Absolute(r.Add(identity, 4)), C(8))));
            ok = op.And(ok, r.Eq(r.Index(r.Add(identity, 16), r.I(6)), 0));
            ok = op.And(ok, r.Eq(r.Index(op.Add(name, r.I(7)), r.I(7)), 0));
            state[0] = op.Add(state[0], ok);
            op.Fold(op.IfEqual(ok, C(1), r.I(9), C(0)), state, new Type<T, TOps, TSource>(op, bytes, row, key));
        }
    }

    private readonly ref struct Type<T, TOps, TSource>(TOps op, TSource source, ReadOnlySpan<T> record,
        Request<T> key) : IRowStep<T> where TOps : IIndexedWords<T> where TSource : IByteSlice<T>, allows ref struct
    {
        private readonly TSource bytes = source;
        private readonly ReadOnlySpan<T> data = record;
        private T C(uint n) => op.Literal(n);
        public void Apply(T i, scoped Span<T> state)
        {
            var r = new Reader<T, TOps, TSource>(op, bytes, data);
            T type = r.At(r.I(8), i, r.I(10)), name = r.Add(type, 4);
            T ok = r.Eq(op.And(r.Index(type, C(4)), C(7)), 1);
            ok = op.And(ok, r.Same(key.Type, r.Name(name)));
            ok = op.And(ok, r.Same(key.Namespace, r.Name(op.Add(name, r.I(7)))));
            T list = op.Subtract(op.Add(type, r.I(10)), r.I(11));
            T first = r.Index(list, r.I(11)), limit = r.Add(r.M(2), 1);
            T end = op.IfLess(r.Add(i, 1), r.I(9), r.Index(op.Add(list, r.I(10)), r.I(11)), limit);
            ok = op.IfLess(limit, end, C(0), op.IfLess(first, end, ok, C(0)));
            ok = op.IfEqual(first, C(0), C(0), ok);
            op.Fold(op.IfEqual(ok, C(1), op.Subtract(end, first), C(0)), state,
                new Method<T, TOps, TSource>(op, bytes, data, key, first));
        }
    }

    private readonly ref struct Method<T, TOps, TSource>(TOps op, TSource source, ReadOnlySpan<T> record,
        Request<T> key, T first) : IRowStep<T> where TOps : IIndexedWords<T> where TSource : IByteSlice<T>, allows ref struct
    {
        private readonly TSource bytes = source;
        private readonly ReadOnlySpan<T> data = record;
        private T C(uint n) => op.Literal(n);
        public void Apply(T i, scoped Span<T> state)
        {
            var r = new Reader<T, TOps, TSource>(op, bytes, data);
            T rid = op.Add(first, i), method = r.At(r.M(1), op.Subtract(rid, C(1)), r.M(3));
            T name = r.Add(method, 8), attrs = r.Index(r.Add(method, 6), C(2));
            T ok = r.Eq(op.And(attrs, C(7)), 6);
            ok = op.And(ok, r.Eq(IntegerSignatures.CheckMethod(op, attrs, r.Index(r.Add(method, 4), C(2)), C(0)), 0));
            ok = op.And(ok, r.Same(key.Method, r.Name(name)));
            ok = op.And(ok, r.Same(key.Signature, r.Blob(op.Add(name, r.I(7)))));
            state[1] = op.Add(state[1], ok);
            state[2] = op.IfEqual(ok, C(1), op.Add(data[2], r.Add(rid, 0x06000000)), state[2]);
        }
    }
}
