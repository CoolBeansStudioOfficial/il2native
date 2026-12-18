using System.Runtime.CompilerServices;
using static Il2Native.Compiler.Resident.IntegerGraph;

namespace Il2Native.Compiler.Resident;

// Graphs grow from the front in IL byte units. A FIFO directory at the back
// records definition token, (arity and closed substitution), start and length
// in deterministic first-use order.
// The final word publishes its length only after successful traversal.
internal static class MethodQueue
{
    internal const int Fields = 4;
    internal const uint ReusedTemplate = 0x40000000;
    // Each worker receives one body row, arity, start and reserved length.
    // Its summary replaces the body row before the ordered join.
    private const int Workers = 8, Job = 13, Scratch = Workers * Job;
    // A MethodDef occupies at least 14 bytes. Reserve a reverse index by RID
    // without inspecting metadata before executor selection.
    internal static int Width(int bytes, int maxImage) =>
        checked(bytes * (Stride + Fields) + Scratch + maxImage / 14 + 1);
    private const int Tail = 0, Used = 1, Error = 2, ProtectedCalls = 3, Head = 10, SymbolicInstances = 11;
    // After the ordered join, the first worker slot becomes a program fact.
    internal static int EffectFlagIndex(int bytes) => checked(bytes * Stride);
    internal static int DiagnosticMethodIndex(int bytes) => checked(EffectFlagIndex(bytes) + 1);
    private const int DiagnosticMethod = 12;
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
            T copyStatus = op.IfEqual(size, length, zero, C(CapacityExceeded));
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
            T templateArgument = op.IfEqual(symbolic, one, C(IntegerSignatures.GenericParameter0), zero);
            T result = op.IfEqual(symbolic, one, templateArgument, C(IntegerSignatures.I4));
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
                Result = op.IfEqual(token, rootInfo[3], C(IntegerSignatures.I4), signature.Result)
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
            error = op.IfEqual(verified, one, error, C(IntegerGraph.Unsupported));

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

    private readonly struct Merge<T, TOps>(TOps op, T capacity, T first, T jobs) : IRowStep<T>
        where TOps : IIndexedWords<T>
    {
        private T C(uint n) => op.Literal(n);
        public void Apply(T index, scoped Span<T> state)
        {
            T zero = C(0), job = op.Add(jobs, op.Multiply(index, C(Job)));
            T firstError = op.IfEqual(state[Error], zero, C(1), zero);
            T slot = op.Subtract(first, op.Multiply(state[Head], C(Fields)));
            T token = op.Load(slot);
            state[Error] = op.IfEqual(firstError, C(1), op.Load(job), state[Error]);
            state[ProtectedCalls] = op.Or(state[ProtectedCalls], op.Load(op.Add(job, C(8))));
            for (int i = 1; i <= 6; i++)
                state[i + 3] = op.IfEqual(state[Head], zero, op.Load(op.Add(job, C((uint)i))), state[i + 3]);
            state[Head] = op.Add(state[Head], C(1));
            T offset = op.Multiply(op.Load(op.Add(job, C(9))), C(Stride));
            T source = op.Load(op.Add(job, C(12)));
            T copy = op.IfEqual(state[Error], zero, op.IfEqual(source, zero, zero,
                op.Multiply(op.Load(op.Add(job, C(10))), C(Stride))), zero);
            // The canonical job merged first. Exact calls stay bound in
            // each copy; forwarded method-parameter calls are rebound below
            // without reimporting the shared IL or changing the template.
            op.Fold(copy, state, new CopyTemplate<T, TOps>(op,
                op.Multiply(op.Subtract(source, C(1)), C(Stride)), offset));
            T copied = op.IfEqual(source, zero, zero, C(1));
            T count = op.IfEqual(state[Error], zero,
                op.IfEqual(copied, C(1), op.Load(op.Add(job, C(10))), op.Load(op.Add(job, C(7)))), zero);
            T substitution = op.And(op.Load(op.Add(job, C(11))), C(CallSubstitutionMask));
            op.Fold(count, state, new Discover<T, TOps>(op, offset, capacity, first, jobs, copied, substitution));
            T locate = op.IfEqual(state[Error], zero, zero, firstError);
            state[DiagnosticMethod] = op.IfEqual(locate, C(1), token, state[DiagnosticMethod]);
            state[Tail] = op.IfEqual(state[Error], zero, state[Tail], zero);
        }
    }

    private readonly struct SpecializeInstance<T, TOps>(TOps op, T first) : IRowStep<T>
        where TOps : IIndexedWords<T>
    {
        private T C(uint n) => op.Literal(n);
        public void Apply(T index, scoped Span<T> state)
        {
            T slot = op.Subtract(first, op.Multiply(index, C(Fields)));
            T packed = op.Load(op.Add(slot, C(1)));
            T substitution = op.ShiftRight(op.And(packed, C(CallSubstitutionMask)), 16);
            T active = op.IfEqual(substitution, C(0), C(0),
                op.IfEqual(op.And(packed, C(CallArityMask)), C(1), C(1), C(0)));
            T start = op.Load(op.Add(slot, C(2)));
            T size = op.IfEqual(active, C(1), op.Load(op.Add(slot, C(3))), C(0));
            op.Fold(size, state, new SpecializeRow<T, TOps>(op, start, substitution));
        }
    }

    private readonly struct SpecializeRow<T, TOps>(TOps op, T start, T substitution) : IRowStep<T>
        where TOps : IIndexedWords<T>
    {
        private T C(uint n) => op.Literal(n);
        public void Apply(T pc, scoped Span<T> state)
        {
            T row = op.Multiply(op.Add(start, pc), C(Stride));
            T storage = op.Add(row, C(Storage)), result = op.Add(row, C(ResultType));
            T replaceStorage = op.IfEqual(op.Load(storage), C(IntegerSignatures.GenericParameter0), C(1), C(0));
            T replaceResult = op.IfEqual(op.Load(result), C(IntegerSignatures.GenericStackType), C(1), C(0));
            op.Store(storage, substitution, replaceStorage);
            op.Store(result, IntegerSignatures.Stack(op, substitution), replaceResult);
        }
    }

    private readonly struct CopyTemplate<T, TOps>(TOps op, T source, T target) : IRowStep<T>
        where TOps : IIndexedWords<T>
    {
        public void Apply(T index, scoped Span<T> state) =>
            op.Store(op.Add(target, index), op.Load(op.Add(source, index)), op.Literal(1));
    }

    private static T Key<T, TOps>(TOps op, T jobs, T token) where TOps : IIndexedWords<T> =>
        op.Add(op.Add(jobs, op.Literal(Scratch - 1)), op.And(token, op.Literal(0xffffff)));

    [InlineArray(1)]
    private struct Instance<T> { private T first; }

    // The reverse RID index is still sufficient for nongeneric definitions.
    // For the first closed subset, compare exact substitutions in the
    // initialized prefix. No hash or MethodSpec alias establishes equality.
    private readonly struct FindInstance<T, TOps>(TOps op, T first, T token, T substitution, T unfound)
        : IRowStep<T> where TOps : IIndexedWords<T>
    {
        public void Apply(T index, scoped Span<T> state)
        {
            T one = op.Literal(1), zero = op.Literal(0);
            T slot = op.Subtract(first, op.Multiply(index, op.Literal(Fields)));
            T sameToken = op.IfEqual(op.Load(slot), token, one, zero);
            T existing = op.And(op.Load(op.Add(slot, one)), op.Literal(CallSubstitutionMask));
            T matches = op.IfEqual(existing, substitution, sameToken, zero);
            state[0] = op.IfEqual(state[0], unfound, op.IfEqual(matches, one, index, unfound), state[0]);
        }
    }

    private readonly struct Discover<T, TOps>(TOps op, T offset, T capacity, T first, T jobs, T copied, T instanceSubstitution) : IRowStep<T>
        where TOps : IIndexedWords<T>
    {
        public void Apply(T index, scoped Span<T> state)
        {
            T zero = op.Literal(0), one = op.Literal(1), stride = op.Literal(Stride);
            T candidate = op.Add(offset, op.Multiply(index, stride));
            T pc = op.IfEqual(copied, one, index, op.Load(op.Add(candidate, op.Literal(Queue))));
            T row = op.Add(offset, op.Multiply(pc, stride));
            T token = op.Load(op.Add(row, op.Literal(Literal)));
            T packed = op.And(op.Load(op.Add(row, op.Literal(Arity))),
                op.Literal(CallArityMask | CallSubstitutionMask));
            T argument = op.And(packed, op.Literal(CallSubstitutionMask));
            T forwarded = op.IfEqual(argument, op.Literal(IntegerSignatures.GenericParameter0 << 16), one, zero);
            T live = op.IfEqual(op.Load(op.Add(row, op.Literal(In))), zero, zero, one);
            T call = op.IfEqual(op.Load(row), op.Literal(Call), live, zero);
            T active = op.IfEqual(copied, one, op.And(forwarded, call), one);
            T missing = op.And(active, op.And(forwarded, op.IfEqual(instanceSubstitution, zero, one, zero)));
            state[Error] = op.IfEqual(missing, one, op.Literal(Unsupported), state[Error]);
            active = op.IfEqual(missing, one, zero, active);
            token = op.IfEqual(active, one, token, zero);
            T substitution = op.IfEqual(forwarded, one, instanceSubstitution, argument);
            packed = op.Or(op.And(packed, op.Literal(CallArityMask)), substitution);
            T ordinary = op.IfEqual(substitution, zero, one, zero);
            // Storage can contain arbitrary previous-build data. A hint only
            // counts if it names the same token inside the initialized prefix.
            T key = Key(op, jobs, token), hint = op.Load(key);
            T safe = op.IfLess(hint, state[Tail], hint, zero);
            T known = op.Subtract(first, op.Multiply(safe, op.Literal(Fields)));
            T hintMatch = op.IfEqual(op.Load(known), token,
                op.IfEqual(op.And(op.Load(op.Add(known, one)), op.Literal(CallSubstitutionMask)), zero, one, zero), zero);
            Instance<T> instance = default;
            instance[0] = op.IfEqual(op.And(ordinary, hintMatch), one, safe, state[Tail]);
            op.Fold(op.IfEqual(op.And(active, op.IfEqual(ordinary, one, zero, one)), one, state[Tail], zero), instance,
                new FindInstance<T, TOps>(op, first, token, substitution, state[Tail]));
            T id = instance[0];
            T fresh = op.IfEqual(id, state[Tail], one, zero);
            T append = op.IfLess(state[Tail], capacity, op.And(fresh, active), zero);
            op.Store(key, id, op.And(ordinary, append));
            op.Store(op.Add(row, op.Literal(High)), op.Add(id, one), active);
            T slot = op.Subtract(first, op.Multiply(state[Tail], op.Literal(Fields)));
            op.Store(slot, token, append);
            op.Store(op.Add(slot, one), packed, append);
            state[Tail] = op.Add(state[Tail], append);
            state[Error] = op.IfEqual(active, one, op.IfEqual(append, fresh, state[Error], op.Literal(CapacityExceeded)), state[Error]);
        }
    }
}
