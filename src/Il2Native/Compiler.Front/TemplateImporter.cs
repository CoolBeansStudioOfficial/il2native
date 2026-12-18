using System.Runtime.CompilerServices;
using static Il2Native.Compiler.Resident.ResidentOps;
using static Il2Native.Compiler.Resident.SsaRows;
using static Il2Native.Compiler.Resident.TemplateQueueLayout;

namespace Il2Native.Compiler.Resident;

// The front end handles body descriptions and typed SSA import. Requests and
// private job storage come from the middle-end scan. No import rule can append
// to its queue or select how a declaration will be emitted.
internal static class TemplateImporter
{
    // Publish the current resident entry signature contract with the front
    // end metadata facts. Scan and its coordinator never decode the blob.
    internal static T EntryStatus<T, TOps, TSource>(TOps op, TSource image,
        ReadOnlySpan<T> metadata, ReadOnlySpan<T> signature)
        where TOps : IWordOps<T> where TSource : IByteSlice<T>, allows ref struct
    {
        T zero = op.Literal(0), unsupported = op.Literal(IntegerSignatures.Unsupported);
        var method = IntegerSignatures.List(op, image, metadata, signature[0], locals: false);
        T count = op.IfEqual(method.Count, zero, zero, unsupported);
        T result = op.IfEqual(method.Result, op.Literal(SsaStorage.I4), count, unsupported);
        T status = IntegerSignatures.CheckMethod(op, signature[1], signature[2], result);
        return op.IfEqual(method.Status, zero, status, method.Status);
    }

    internal readonly ref struct BodySource<T, TOps, TSource>(TOps op, TSource source, ReadOnlySpan<T> metadata,
        ReadOnlySpan<T> headers, bool linked, TOps catalog)
        : ITemplateBodySource<T> where TOps : IIndexedWords<T> where TSource : IByteSlice<T>, allows ref struct
    {
        private readonly TSource image = source;
        private readonly ReadOnlySpan<T> methods = metadata, header = headers;

        public void Describe(T token, T suppressed, scoped Span<T> body)
        {
            T zero = op.Literal(0), one = op.Literal(1);
            TemplateBody<T> selected = default;
            ImageCatalog.Record<T> record = default;
            if (linked) ImageCatalog.Locate(catalog, token, record);
            var view = new ImageWindow<T, TOps, TSource>(op, image, record[0], record[1], linked);
            T local = linked ? op.Subtract(token, record[2]) : token;
            DependencyMethod.Define(op, view, linked ? record[ImageCatalog.Methods..ImageCatalog.Info] : methods,
                op.IfEqual(suppressed, one, zero, local), selected);
            EntryBody.Define(op, view, linked ? record[ImageCatalog.Header..ImageCatalog.Methods] : header, selected, body);
        }
    }

    internal readonly ref struct Worker<T, TOps, TSource>(TOps op, TSource source, ReadOnlySpan<T> metadata,
        ReadOnlySpan<T> info, ReadOnlySpan<T> generics, T jobs, bool linked, TOps catalog) : IWorker<T>
        where TOps : IIndexedWords<T> where TSource : IByteSlice<T>, allows ref struct
    {
        private readonly TSource bytes = source;
        private readonly ReadOnlySpan<T> rootMethods = metadata, rootInfo = info, rootGenerics = generics;
        private T C(uint n) => op.Literal(n);

        public void Run(T index)
        {
            T zero = C(0), one = C(1), job = op.Add(jobs, op.Multiply(index, C(Job)));
            TemplateBody<T> body = default;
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
            // A reused template has no decoded instructions. Count the
            // actual importer work, not the number of requested instances.
            op.Store(op.Add(job, C(DecodedTemplate)), op.IfEqual(graph.Instructions, zero, zero, one), one);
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
