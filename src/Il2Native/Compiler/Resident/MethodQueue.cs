using static Il2Native.Compiler.Resident.DeclarationScan;
using static Il2Native.Compiler.Resident.TemplateQueueLayout;
using static Il2Native.Compiler.Resident.MethodDirectory;
using static Il2Native.Compiler.Resident.ResidentOps;
using System.Runtime.CompilerServices;
using static Il2Native.Compiler.Resident.SsaRows;

namespace Il2Native.Compiler.Resident;

// Graphs grow from the front in IL byte units. A FIFO directory at the back
// records definition token, (arity and closed substitution), start and length
// in deterministic first-use order.
// The final word publishes its length only after successful traversal.
internal static class MethodQueue
{
    internal const uint ReusedTemplate = 0x40000000;
    // Each worker receives one body row, arity, start and reserved length.
    // Its summary replaces the body row before the ordered join.

    // A MethodDef occupies at least 14 bytes. Reserve a reverse index by RID
    // without inspecting metadata before executor selection.
    internal static int Width(int bytes, int maxImage) =>
        checked(bytes * (Stride + Fields) + Scratch + maxImage / 14 + 1);

    internal static int DiagnosticMethodIndex(int bytes) => checked(MethodDirectory.EffectFlagIndex(bytes) + 1);

    [InlineArray(13)]
    private struct State<T> { private T first; }
    [InlineArray(8)]
    private struct Row<T> { private T first; }

    internal static (T Status, T Instructions, T Reached, T Edges, T LastOffset, T ConstantShape, T Value, T DiagnosticToken)
        Import<T, TOps, TSource>(TOps op, int budget, TSource image, ReadOnlySpan<T> metadata, ReadOnlySpan<T> info,
            ReadOnlySpan<T> headers, ReadOnlySpan<T> generics, ReadOnlySpan<T> raw, bool includeExports, TOps exports, bool linked, TOps catalog)
        where TOps : IQueueWords<T> where TSource : IByteSlice<T>, allows ref struct
    {
        T zero = op.Literal(0), one = op.Literal(1);
        T capacity = op.Literal((uint)budget);
        T end = op.Literal((uint)(op.Capacity - 1));
        T first = op.Subtract(end, op.Literal(Fields));
        T jobs = op.Multiply(capacity, op.Literal(Stride));
        State<T> state = default;
        for (int i = 0; i < 13; i++) state[i] = zero;
        state[Tail] = op.IfEqual(info[3], zero, zero, one);
        T extra = includeExports ? exports.Load(one) : zero;
        state[Error] = includeExports ? exports.Load(zero) : zero;
        state[Tail] = op.Add(state[Tail], extra);
        op.Drain(Workers, state, Head, Tail,
            new Reserve<T, TOps, TSource>(op, image, metadata, headers, raw, info[3], capacity, first, jobs, includeExports, exports, extra, linked, catalog),
            new ImportBody<T, TOps, TSource>(op, image, metadata, info, generics, jobs, linked, catalog),
            new Merge<T, TOps>(op, capacity, first, jobs));
        // No template consumer remains after the ordered drain. Turn each
        // private symbolic graph into its concrete instance in place.
        T project = op.IfEqual(state[Error], zero,
            op.IfEqual(state[SymbolicInstances], one, state[Tail], zero), zero);
        op.Fold(project, state, new SpecializeInstance<T, TOps>(op, first));
        op.Store(end, state[Tail], one);
        op.Store(jobs, state[ProtectedCalls], one);
        return (state[Error], state[4], state[5], state[6], state[7], state[8], state[9], state[DiagnosticMethod]);
    }

    private readonly struct Seed<T, TOps>(TOps op, TOps exports, T first, T jobs) : IRowStep<T>
        where TOps : IIndexedWords<T>
    {
        public void Apply(T index, scoped Span<T> state)
        {
            T one = op.Literal(1), id = op.Add(index, exports.Load(op.Literal(2)));
            T row = op.Add(op.Literal(ExportDirectory<T, TOps>.Header), op.Multiply(index, op.Literal(ExportDirectory<T, TOps>.Stride)));
            T slot = op.Subtract(first, op.Multiply(id, op.Literal(Fields)));
            T token = exports.Load(row);
            op.Store(slot, token, one);
            op.Store(op.Add(slot, one), exports.Load(op.Add(row, one)), one);
            op.Store(Key(op, jobs, token), id, one);
        }
    }

    private readonly ref struct Reserve<T, TOps, TSource>(TOps op, TSource source, ReadOnlySpan<T> metadata,
        ReadOnlySpan<T> headers, ReadOnlySpan<T> raw, T root, T capacity, T first, T jobs, bool includeExports, TOps exports, T extra, bool linked, TOps catalog)
        : IRowStep<T> where TOps : IIndexedWords<T> where TSource : IByteSlice<T>, allows ref struct
    {
        private readonly TSource image = source;
        private readonly ReadOnlySpan<T> methods = metadata, header = headers, entry = raw;
        private T C(uint n) => op.Literal(n);

        public void Apply(T index, scoped Span<T> state)
        {
            T zero = C(0), one = C(1), head = op.Add(state[Head], index);
            // Seed the entire prefix before any worker may discover calls,
            // including roots beyond the first cooperative workgroup.
            if (includeExports)
                op.Fold(op.IfEqual(head, zero, extra, zero), state, new Seed<T, TOps>(op, exports, first, jobs));
            T slot = op.Subtract(first, op.Multiply(head, C(Fields)));
            T main = op.IfEqual(root, zero, zero, op.IfEqual(head, zero, one, zero));
            T token = op.IfEqual(main, one, root, op.Load(slot));
            T args = op.IfEqual(main, one, zero, op.Load(op.Add(slot, one)));
            op.Store(slot, token, one);
            T ordinary = op.IfEqual(op.And(args, C(CallSubstitutionMask)), zero, one, zero);
            T typed = op.IfEqual(op.And(args, C(CallArityMask)), one,
                op.IfEqual(ordinary, one, zero, one), zero);
            state[SymbolicInstances] = op.Or(state[SymbolicInstances], typed);
            // Reserve runs in queue order, so a duplicate can see the
            // canonical definition even within the same worker wave.
            T key = Key(op, jobs, token), hint = op.Load(key);
            T earlier = op.IfLess(hint, head, one, zero);
            T known = op.Subtract(first, op.Multiply(op.IfEqual(earlier, one, hint, zero), C(Fields)));
            T knownArgs = op.And(op.Load(op.Add(known, one)), C(CallSubstitutionMask));
            T exact = op.IfEqual(op.Load(known), token,
                op.IfEqual(knownArgs, zero, zero, earlier), zero);
            T template = op.And(exact, op.IfEqual(ordinary, one, zero, one));
            op.Store(key, head, op.IfEqual(template, one, zero, one));
            T packed = op.IfEqual(template, one, op.Or(args, C(ReusedTemplate)), args);
            op.Store(op.Add(slot, one), packed, one);
            Row<T> selected = default, body = default;
            ImageCatalog.Record<T> record = default;
            if (linked) ImageCatalog.Locate(catalog, token, record);
            var view = new ImageWindow<T, TOps, TSource>(op, image, record[0], record[1], linked);
            T local = linked ? op.Subtract(token, record[2]) : token;
            DependencyMethod.Define(op, view, linked ? record[ImageCatalog.Methods..ImageCatalog.Info] : methods,
                op.IfEqual(op.Or(main, template), one, zero, local), selected);
            EntryBody.Define(op, view, linked ? record[ImageCatalog.Header..ImageCatalog.Methods] : header, selected, body);
            T job = op.Add(jobs, op.Multiply(index, C(Job)));
            T entrySize = op.IfEqual(main, one, entry[3], body[3]);
            T length = op.IfEqual(template, one, op.Load(op.Add(known, C(3))), entrySize);
            T start = state[Used], remaining = op.Subtract(capacity, start);
            T size = op.IfLess(remaining, length, zero, length);
            T copyStatus = op.IfEqual(size, length, zero, C(SsaRows.CapacityExceeded));
            for (int i = 0; i < 8; i++)
            {
                T import = op.IfEqual(main, one, entry[i], body[i]);
                T copy = i == 0 ? copyStatus : zero;
                op.Store(op.Add(job, C((uint)i)), op.IfEqual(template, one, copy, import), one);
            }
            op.Store(op.Add(slot, C(2)), start, one);
            op.Store(op.Add(slot, C(3)), length, one);
            op.Store(op.Add(job, C(8)), token, one);
            op.Store(op.Add(job, C(9)), start, one);
            op.Store(op.Add(job, C(10)), size, one);
            op.Store(op.Add(job, C(11)), args, one);
            T source = op.Add(op.Load(op.Add(known, C(2))), one);
            op.Store(op.Add(job, C(12)), op.IfEqual(template, one, source, zero), one);
            state[Used] = op.Add(start, size);
        }
    }

    private readonly ref struct ImportBody<T, TOps, TSource>(TOps op, TSource source, ReadOnlySpan<T> metadata,
        ReadOnlySpan<T> info, ReadOnlySpan<T> generics, T jobs, bool linked, TOps catalog) : IWorker<T>
        where TOps : IIndexedWords<T> where TSource : IByteSlice<T>, allows ref struct
    {
        private readonly TSource bytes = source;
        private readonly ReadOnlySpan<T> rootMethods = metadata, rootInfo = info, rootGenerics = generics;
        private T C(uint n) => op.Literal(n);

        public void Run(T index)
        {
            T zero = C(0), one = C(1), job = op.Add(jobs, op.Multiply(index, C(Job)));
            Row<T> body = default;
            for (int i = 0; i < 8; i++) body[i] = op.Load(op.Add(job, C((uint)i)));
            T token = op.Load(op.Add(job, C(8)));
            ImageCatalog.Record<T> record = default;
            if (linked) ImageCatalog.Locate(catalog, token, record);
            var image = new ImageWindow<T, TOps, TSource>(op, bytes, record[0], record[1], linked);
            ReadOnlySpan<T> methods = linked ? record[ImageCatalog.Methods..ImageCatalog.Info] : rootMethods;
            ReadOnlySpan<T> data = linked ? record[ImageCatalog.Info..] : rootInfo;
            T local = linked ? op.Subtract(token, record[2]) : token;
            T rid = op.And(local, C(0xffffff));
            T at = op.Add(methods[1], op.Multiply(op.Subtract(rid, one), methods[3]));
            T blob = IntegerSignatures.Blob(op, image, data, at);
            var signature = IntegerSignatures.List(op, image, methods, blob, locals: false, managedCall: true);
            T packed = op.Load(op.Add(job, C(11)));
            T substitution = op.ShiftRight(op.And(packed, C(CallSubstitutionMask)), 16);
            T ordinary = op.IfEqual(substitution, zero, one, zero);
            T count = op.And(packed, C(CallArityMask));
            T symbolic = op.And(op.IfEqual(ordinary, one, zero, one), op.IfEqual(count, one, one, zero));
            T templateArgument = op.IfEqual(symbolic, one, C(SsaStorage.GenericParameter0), zero);
            T result = op.IfEqual(symbolic, one, templateArgument, C(SsaStorage.I4));
            // The reference carries a checked ABI shape. Verify the actual
            // definition and its constraints before importing any IL.
            signature = signature with
            {
                Count = op.IfEqual(ordinary, one, signature.Count, count),
                Result = op.IfEqual(ordinary, one, signature.Result, result)
            };
            // EntrySsa separately validates the required parameterless i32 signature.
            // Decode its body under that contract even for a malformed entry blob.
            var args = signature with
            {
                Count = op.IfEqual(token, rootInfo[3], zero, signature.Count),
                Result = op.IfEqual(token, rootInfo[3], C(SsaStorage.I4), signature.Result)
            };
            T start = op.Load(op.Add(job, C(9))), available = op.Load(op.Add(job, C(10)));
            T template = op.Load(op.Add(job, C(12)));
            var parameters = linked ? record[ImageCatalog.Generics..] : rootGenerics;
            T checkDefinition = op.IfEqual(ordinary, one, zero, op.IfEqual(template, zero, one, zero));
            CallCount<T> proof = default;
            proof[0] = proof[1] = zero;
            op.Fold(checkDefinition, proof,
                new CheckTemplate<T, TOps, ImageWindow<T, TOps, TSource>>(op, image, methods, data, parameters, local, substitution));
            T shape = op.IfEqual(symbolic, one, C(GenericMethodSpec.SubstitutedUnary), C(GenericMethodSpec.ParameterlessScalar));
            T verified = op.IfEqual(checkDefinition, one, op.IfEqual(proof[0], shape, one, zero), one);
            var locals = IntegerSignatures.Locals(op, image, methods, data, body[5], body[7], templateArgument);
            T offset = op.Multiply(start, C(Stride));

            var window = new WordWindow<T, TOps>(op, offset, op.Multiply(available, C(Stride)));
            var graph = IntegerGraph.Import<T, WordWindow<T, TOps>, ImageWindow<T, TOps, TSource>>(window, image, body, args,
                locals, methods, data, parameters, op.IfEqual(verified, one, available, zero), templateArgument, linked);
            T error = op.IfEqual(locals.Status, zero, graph.Status, locals.Status);
            error = op.IfEqual(verified, one, error, C(SsaRows.Unsupported));

            error = op.IfEqual(body[3], zero, C(IntegerSignatures.Unsupported), error);
            error = op.IfEqual(body[0], zero, error, body[0]);
            error = op.IfEqual(template, zero, error, body[0]);

            // Stack propagation is complete. Reuse its queue column to compact
            // live call offsets in IL order, independently in each worker.
            CallCount<T> calls = default;
            calls[0] = calls[1] = zero;
            T scan = op.IfEqual(template, zero, op.IfEqual(error, zero, available, zero), zero);
            op.Fold(scan, calls, new Collect<T, TOps>(op, offset));
            if (linked)
            {
                CallCount<T> binding = default;
                binding[0] = error;
                binding[1] = zero;
                op.Fold(calls[0], binding, new MemberBinding.Bind<T, TOps, TSource>(op, catalog, bytes, record, offset));
                error = binding[0];
            }
            op.Store(op.Add(job, C(7)), calls[0], one);
            op.Store(op.Add(job, C(8)), calls[1], one);
            op.Store(job, error, one);
            op.Store(op.Add(job, one), graph.Instructions, one);
            op.Store(op.Add(job, C(2)), graph.Reached, one);
            op.Store(op.Add(job, C(3)), graph.Edges, one);
            op.Store(op.Add(job, C(4)), graph.LastOffset, one);
            op.Store(op.Add(job, C(5)), graph.ConstantShape, one);
            op.Store(op.Add(job, C(6)), graph.Value, one);
        }
    }

    private readonly ref struct CheckTemplate<T, TOps, TSource>(TOps op, TSource source, ReadOnlySpan<T> metadata,
        ReadOnlySpan<T> info, ReadOnlySpan<T> generics, T definition, T substitution) : IRowStep<T>
        where TOps : IIndexedWords<T> where TSource : IByteSlice<T>, allows ref struct
    {
        private readonly TSource image = source;
        private readonly ReadOnlySpan<T> methods = metadata, layout = info, parameters = generics;
        public void Apply(T index, scoped Span<T> state) =>
            state[0] = GenericMethodSpec.VerifyDefinition(op, image, methods, layout, parameters, definition, substitution);
    }

    [InlineArray(2)]
    private struct CallCount<T> { private T first; }

    private readonly struct Collect<T, TOps>(TOps op, T offset) : IRowStep<T> where TOps : IIndexedWords<T>
    {
        public void Apply(T pc, scoped Span<T> state)
        {
            T zero = op.Literal(0), one = op.Literal(1), stride = op.Literal(Stride);
            T row = op.Add(offset, op.Multiply(pc, stride));
            T live = op.IfEqual(op.Load(op.Add(row, op.Literal(In))), zero, zero, one);
            T isCall = op.IfEqual(op.Load(row), op.Literal(Call), one, zero);
            // Signature offsets are import scratch, including in dead blocks.
            op.Store(op.Add(row, op.Literal(High)), zero, isCall);
            T call = op.And(isCall, live);
            T flags = op.Load(op.Add(row, op.Literal(Arity)));
            T guarded = op.IfEqual(op.And(flags, op.Literal(ProtectedCall)), zero, zero, call);
            state[1] = op.Or(state[1], guarded);
            T slot = op.Add(offset, op.Multiply(state[0], stride));
            op.Store(op.Add(slot, op.Literal(Queue)), pc, call);
            state[0] = op.Add(state[0], call);
        }
    }
}
