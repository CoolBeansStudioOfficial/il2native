using System.Runtime.CompilerServices;
using static Il2Native.Compiler.Resident.MethodDirectory;
using static Il2Native.Compiler.Resident.ResidentOps;
using static Il2Native.Compiler.Resident.SsaRows;
using static Il2Native.Compiler.Resident.TemplateQueueLayout;

namespace Il2Native.Compiler.Resident;

// The ordered middle-end declaration rules receive only completed worker
// facts and typed SSA. They may close or extend their own queue, but cannot
// read a PE, decode an opcode or ask a completed import job to run again.
internal static class DeclarationScan
{
    internal readonly struct Merge<T, TOps>(TOps op, T capacity, T first, T jobs) : IRowStep<T>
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
            state[TemplatesDecoded] = op.Add(state[TemplatesDecoded], op.Load(op.Add(job, C(DecodedTemplate))));
            for (int i = 1; i <= 6; i++)
                state[i + 3] = op.IfEqual(state[Head], zero, op.Load(op.Add(job, C((uint)i))), state[i + 3]);
            state[Head] = op.Add(state[Head], C(1));
            T start = op.Load(op.Add(job, C(9)));
            T offset = op.Multiply(start, C(Stride));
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
            op.Fold(count, state, new Discover<T, TOps>(op, offset, start, capacity, first, jobs, copied, substitution));
            T locate = op.IfEqual(state[Error], zero, zero, firstError);
            state[DiagnosticMethod] = op.IfEqual(locate, C(1), token, state[DiagnosticMethod]);
            state[Tail] = op.IfEqual(state[Error], zero, state[Tail], zero);
        }
    }

    internal readonly struct SpecializeInstance<T, TOps>(TOps op, T first) : IRowStep<T>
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
            T replaceStorage = op.IfEqual(op.Load(storage), C(SsaStorage.GenericParameter0), C(1), C(0));
            T replaceResult = op.IfEqual(op.Load(result), C(SsaStorage.GenericStackType), C(1), C(0));
            op.Store(storage, substitution, replaceStorage);
            op.Store(result, SsaStorage.Stack(op, substitution), replaceResult);
        }
    }

    private readonly struct CopyTemplate<T, TOps>(TOps op, T source, T target) : IRowStep<T>
        where TOps : IIndexedWords<T>
    {
        public void Apply(T index, scoped Span<T> state) =>
            op.Store(op.Add(target, index), op.Load(op.Add(source, index)), op.Literal(1));
    }

    internal static T Key<T, TOps>(TOps op, T jobs, T token) where TOps : IIndexedWords<T> =>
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

    private readonly struct Discover<T, TOps>(TOps op, T offset, T start, T capacity, T first, T jobs, T copied, T instanceSubstitution) : IRowStep<T>
        where TOps : IIndexedWords<T>
    {
        public void Apply(T index, scoped Span<T> state)
        {
            T zero = op.Literal(0), one = op.Literal(1), stride = op.Literal(Stride);
            T candidate = op.Add(offset, op.Multiply(index, stride));
            T pc = op.IfEqual(copied, one, index, op.Load(op.Add(candidate, op.Literal(Queue))));
            T row = op.Add(offset, op.Multiply(pc, stride));
            T token = op.Load(op.Add(row, op.Literal(Literal)));
            var (packed, substitution, forwarded) = BindCallShape(op, op.Load(op.Add(row, op.Literal(Arity))),
                instanceSubstitution);
            T live = op.IfEqual(op.Load(op.Add(row, op.Literal(In))), zero, zero, one);
            T call = op.IfEqual(op.Load(row), op.Literal(Call), live, zero);
            T active = op.IfEqual(copied, one, op.And(forwarded, call), one);
            T missing = op.And(active, op.And(forwarded, op.IfEqual(instanceSubstitution, zero, one, zero)));
            state[Error] = op.IfEqual(missing, one, op.Literal(SsaRows.Unsupported), state[Error]);
            active = op.IfEqual(missing, one, zero, active);
            token = op.IfEqual(active, one, token, zero);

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
            T cause = op.Add(op.Add(start, pc), one);
            op.Store(op.Add(slot, op.Literal(Cause)), cause, append);
            state[Tail] = op.Add(state[Tail], append);
            state[Error] = op.IfEqual(active, one, op.IfEqual(append, fresh, state[Error], op.Literal(SsaRows.CapacityExceeded)), state[Error]);
        }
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
            op.Store(op.Add(slot, op.Literal(Cause)), op.Literal(0), one);
            op.Store(Key(op, jobs, token), id, one);
        }
    }

    internal readonly ref struct Reserve<T, TOps, TSource>(TOps op, TSource source, ReadOnlySpan<T> rootBody,
        T root, T capacity, T first, T jobs, bool includeExports, TOps exports, T extra)
        : IRowStep<T> where TOps : IIndexedWords<T> where TSource : ITemplateBodySource<T>, allows ref struct
    {
        private readonly TSource imports = source;
        private readonly ReadOnlySpan<T> entry = rootBody;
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
            TemplateBody<T> body = default;
            imports.Describe(token, op.Or(main, template), body);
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
            op.Store(op.Add(slot, C(Cause)), zero, main);
            op.Store(op.Add(job, C(8)), token, one);
            op.Store(op.Add(job, C(9)), start, one);
            op.Store(op.Add(job, C(10)), size, one);
            op.Store(op.Add(job, C(11)), args, one);
            T source = op.Add(op.Load(op.Add(known, C(2))), one);
            op.Store(op.Add(job, C(12)), op.IfEqual(template, one, source, zero), one);
            state[Used] = op.Add(start, size);
        }
    }
}
