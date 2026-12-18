using System.Runtime.CompilerServices;
using static Il2Native.Compiler.Resident.ImageCatalog;

namespace Il2Native.Compiler.Resident;

// Resolve reached direct MemberRef calls. Restrict this path to unsigned,
// neutral-culture assemblies and publicly visible declaring types. Signatures in the
// supported subset contain only primitive codes, so byte equality is exact.
internal static class MemberBinding
{
    internal const uint Unresolved = 22, InvalidCallSite = 28;

    [InlineArray(3)]
    private struct Match<T> { private T first; }
    private readonly record struct Slice<T>(T At, T Size);
    [InlineArray(4)]
    private struct Chain<T> { private T first; }
    private readonly record struct Request<T>(T Version, Slice<T> Assembly, Slice<T> Namespace,
        Slice<T> Type, Slice<T> Method, Slice<T> Signature, T TypeRid);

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
        internal T N(int field) => data[Nesting + field];
        internal T RefRow(T rid) => At(I(16), op.Subtract(rid, C(1)), op.Add(I(18), op.Add(I(7), I(7))));
        internal T DefRow(T rid) => At(I(8), op.Subtract(rid, C(1)), I(10));
        internal T ValidRid(T rid, T count) => op.IfLess(op.Subtract(rid, C(1)), count, C(1), C(0));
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
            // Empty or out-of-range signatures cannot match another invalid blob.
            T valid = op.IfEqual(index, C(0), C(0), size);
            return new(op.Add(start, op.IfLess(first, C(128), C(1), op.IfLess(first, C(192), C(2), C(4)))),
                op.IfEqual(valid, C(0), C(uint.MaxValue), size));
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

    internal readonly ref struct Bind<T, TOps, TSource>(TOps op, TSource source,
        ReadOnlySpan<T> record, WordWindow<T, TOps> body, T length) : IRowStep<T>
        where TOps : IIndexedWords<T> where TSource : IByteSlice<T>, allows ref struct
    {
        private readonly TSource bytes = source;
        private readonly ReadOnlySpan<T> data = record;
        private T C(uint n) => op.Literal(n);
        public void Apply(T index, scoped Span<T> state)
        {
            T zero = C(0), one = C(1), stride = C(SsaRows.Stride);
            T inQueue = op.IfLess(index, length, one, zero);
            T queue = op.Multiply(op.IfEqual(inQueue, one, index, zero), stride);
            T pc = body.Load(op.Add(queue, C(SsaRows.Queue)));
            T inBody = op.IfLess(pc, length, inQueue, zero);
            T row = op.Multiply(op.IfEqual(inBody, one, pc, zero), stride);
            T call = op.IfEqual(body.Load(row), C(ResidentOps.Call), inBody, zero);
            T valid = op.IfEqual(body.Load(op.Add(row, C(SsaRows.In))), zero, zero, call);
            T field = op.Add(row, C(SsaRows.Literal));
            T token = body.Load(field);
            T local = op.Add(data[2], token);
            Match<T> match = default;
            match[0] = match[1] = match[2] = zero;
            T external = op.IfEqual(op.ShiftRight(token, 24), C(10), valid, zero);
            op.Fold(external, match, new Resolve<T, TOps, TSource>(op, op, bytes, data, token));
            T ok = op.And(op.IfEqual(match[0], one, one, zero), op.IfEqual(match[1], one, one, zero));
            T unresolved = op.IfEqual(external, one, op.IfEqual(ok, one, zero, C(Unresolved)), zero);
            T failure = op.IfEqual(valid, one, unresolved, C(InvalidCallSite));
            state[0] = op.IfEqual(state[0], zero, failure, state[0]);
            body.Store(field, op.IfEqual(external, one, match[2], local), valid);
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
            T typeRid = op.ShiftRight(parent, 3);
            T valid = op.And(r.ValidRid(op.And(token, C(0xffffff)), r.I(23)),
                op.And(r.ValidRid(typeRid, r.I(17)), r.Eq(op.And(parent, C(7)), 1)));
            T type = r.RefRow(typeRid), typeName = op.Add(type, r.I(18));
            T scope = r.Index(type, r.I(18)), tag = op.And(scope, C(3)), scopeRid = op.ShiftRight(scope, 2);
            // Nested TypeRefs name their parent in ResolutionScope. A chain must
            // terminate at an AssemblyRef; the row count bounds malformed cycles.
            Chain<T> chain = default;
            chain[0] = scopeRid;
            chain[1] = op.IfEqual(tag, C(2), scopeRid, zero);
            chain[2] = zero;
            T follow = op.And(valid, op.And(r.Eq(tag, 3), r.ValidRid(scopeRid, r.I(17))));
            chain[3] = op.IfEqual(follow, one, r.I(17), zero);
            op.Fold(r.I(17), chain, new FindAssembly<T, TOps, TSource>(op, bytes, data), 3);
            T assemblyId = op.Subtract(chain[1], one);
            valid = op.IfLess(assemblyId, r.I(20), valid, zero);
            T assembly = r.At(r.I(19), assemblyId, r.I(21));
            T assemblyName = op.Add(r.Add(assembly, 12), r.I(6));
            valid = op.And(valid, r.Eq(r.Index(r.Add(assembly, 12), r.I(6)), 0));
            valid = op.And(valid, r.Eq(r.Index(op.Add(assemblyName, r.I(7)), r.I(7)), 0));
            valid = op.And(valid, r.Eq(r.Index(r.Add(assembly, 8), C(4)), 0));
            var request = new Request<T>(r.Absolute(assembly), r.Name(assemblyName), r.Name(op.Add(typeName, r.I(7))),
                r.Name(typeName), r.Name(name), r.Blob(op.Add(name, r.I(7))), typeRid);
            op.Fold(op.IfEqual(valid, one, C((uint)(catalog.Capacity / Width)), zero), state,
                new Assembly<T, TOps, TSource>(op, catalog, bytes, data, request));
        }
    }

    private readonly ref struct FindAssembly<T, TOps, TSource>(TOps op, TSource source,
        ReadOnlySpan<T> record) : IRowStep<T>
        where TOps : IIndexedWords<T> where TSource : IByteSlice<T>, allows ref struct
    {
        private readonly TSource bytes = source;
        private readonly ReadOnlySpan<T> data = record;
        public void Apply(T i, scoped Span<T> state)
        {
            var r = new Reader<T, TOps, TSource>(op, bytes, data);
            T zero = op.Literal(0), one = op.Literal(1);
            T scope = r.Index(r.RefRow(state[0]), r.I(18));
            T tag = op.And(scope, op.Literal(3)), rid = op.ShiftRight(scope, 2);
            state[0] = rid;
            state[1] = op.IfEqual(tag, op.Literal(2), rid, zero);
            T more = op.And(r.Eq(tag, 3), r.ValidRid(rid, r.I(17)));
            state[3] = op.IfEqual(more, one, state[3], zero);
        }
    }

    private readonly ref struct Assembly<T, TOps, TSource>(TOps op, TOps catalog, TSource source,
        ReadOnlySpan<T> caller, Request<T> key) : IRowStep<T>
        where TOps : IIndexedWords<T> where TSource : IByteSlice<T>, allows ref struct
    {
        private readonly TSource bytes = source;
        private readonly ReadOnlySpan<T> from = caller;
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
            op.Fold(op.IfEqual(ok, C(1), r.I(9), C(0)), state, new Type<T, TOps, TSource>(op, bytes, row, from, key));
        }
    }

    private readonly ref struct Type<T, TOps, TSource>(TOps op, TSource source, ReadOnlySpan<T> record,
        ReadOnlySpan<T> caller, Request<T> key) : IRowStep<T> where TOps : IIndexedWords<T> where TSource : IByteSlice<T>, allows ref struct
    {
        private readonly TSource bytes = source;
        private readonly ReadOnlySpan<T> data = record;
        private readonly ReadOnlySpan<T> from = caller;
        private T C(uint n) => op.Literal(n);
        public void Apply(T i, scoped Span<T> state)
        {
            var r = new Reader<T, TOps, TSource>(op, bytes, data);
            var f = new Reader<T, TOps, TSource>(op, bytes, from);
            T rid = r.Add(i, 1), type = r.DefRow(rid), name = r.Add(type, 4);
            T ok = op.And(r.Same(key.Type, r.Name(name)), r.Same(key.Namespace, r.Name(op.Add(name, r.I(7)))));
            Chain<T> chain = default;
            chain[0] = key.TypeRid;
            chain[1] = rid;
            T tag = op.And(f.Index(f.RefRow(key.TypeRid), f.I(18)), C(3));
            T visible = op.And(r.Index(type, C(4)), C(7));
            chain[2] = op.And(ok, op.And(r.Eq(tag, 2), r.Eq(visible, 1)));
            T nested = op.And(ok, op.And(r.Eq(tag, 3), r.Eq(visible, 2)));
            chain[3] = op.IfEqual(nested, C(1), f.I(17), C(0));
            op.Fold(f.I(17), chain, new MatchType<T, TOps, TSource>(op, bytes, data, from), 3);
            ok = chain[2];
            T list = op.Subtract(op.Add(type, r.I(10)), r.I(11));
            T first = r.Index(list, r.I(11)), limit = r.Add(r.M(2), 1);
            T end = op.IfLess(r.Add(i, 1), r.I(9), r.Index(op.Add(list, r.I(10)), r.I(11)), limit);
            ok = op.IfLess(limit, end, C(0), op.IfLess(first, end, ok, C(0)));
            ok = op.IfEqual(first, C(0), C(0), ok);
            op.Fold(op.IfEqual(ok, C(1), op.Subtract(end, first), C(0)), state,
                new Method<T, TOps, TSource>(op, bytes, data, key, first));
        }
    }

    private readonly ref struct MatchType<T, TOps, TSource>(TOps op, TSource source, ReadOnlySpan<T> record,
        ReadOnlySpan<T> caller) : IRowStep<T>
        where TOps : IIndexedWords<T> where TSource : IByteSlice<T>, allows ref struct
    {
        private readonly TSource bytes = source;
        private readonly ReadOnlySpan<T> data = record, from = caller;
        private T C(uint n) => op.Literal(n);
        public void Apply(T i, scoped Span<T> state)
        {
            var r = new Reader<T, TOps, TSource>(op, bytes, data);
            var f = new Reader<T, TOps, TSource>(op, bytes, from);
            T reference = f.RefRow(state[0]), definition = r.DefRow(state[1]);
            T scope = f.Index(reference, f.I(18)), tag = op.And(scope, C(3));
            T refName = op.Add(reference, f.I(18)), defName = r.Add(definition, 4);
            T same = op.And(r.Same(f.Name(refName), r.Name(defName)),
                r.Same(f.Name(op.Add(refName, f.I(7))), r.Name(op.Add(defName, r.I(7)))));
            T visibility = op.And(r.Index(definition, C(4)), C(7));
            state[2] = op.And(same, op.And(r.Eq(tag, 2), r.Eq(visibility, 1)));

            Match<T> owner = default;
            owner[0] = owner[1] = owner[2] = C(0);
            T nested = op.And(same, op.And(r.Eq(tag, 3), r.Eq(visibility, 2)));
            op.Fold(op.IfEqual(nested, C(1), r.N(1), C(0)), owner,
                new Enclosing<T, TOps, TSource>(op, bytes, data, state[1]));
            state[0] = op.ShiftRight(scope, 2);
            state[1] = owner[1];
            T more = op.And(r.Eq(owner[0], 1),
                op.And(f.ValidRid(state[0], f.I(17)), r.ValidRid(state[1], r.I(9))));
            state[3] = op.IfEqual(more, C(1), state[3], C(0));
        }
    }

    private readonly ref struct Enclosing<T, TOps, TSource>(TOps op, TSource source, ReadOnlySpan<T> record,
        T child) : IRowStep<T>
        where TOps : IIndexedWords<T> where TSource : IByteSlice<T>, allows ref struct
    {
        private readonly TSource bytes = source;
        private readonly ReadOnlySpan<T> data = record;
        public void Apply(T i, scoped Span<T> state)
        {
            var r = new Reader<T, TOps, TSource>(op, bytes, data);
            T width = r.N(2), row = r.At(r.N(0), i, op.Add(width, width));
            T found = op.IfEqual(r.Index(row, width), child, op.Literal(1), op.Literal(0));
            state[0] = op.Add(state[0], found);
            state[1] = op.IfEqual(found, op.Literal(1), r.Index(op.Add(row, width), width), state[1]);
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
