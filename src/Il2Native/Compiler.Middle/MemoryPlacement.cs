using System.Runtime.CompilerServices;
using static Il2Native.Compiler.Resident.LowPlan;
using static Il2Native.Compiler.Resident.ResidentOps;

namespace Il2Native.Compiler.Resident;

// Place the already solved lifetime actions of the resident array subset.
// These are typed low-IR obligations. Lowering may fill the rest of each row
// but must preserve the action and retained-root fields populated here.
internal static class MemoryPlacement
{
    [InlineArray(1)]
    private struct State<T> { private T first; }

    internal static void Define<T, TOps>(TOps dst, ResidentFreeze.View<T, TOps> program, TOps live,
        ResidentSolution.View<T, TOps> solution, ResidentJobs.View<T, TOps> jobs)
        where TOps : IIndexedWords<T>
    {
        T zero = dst.Literal(0);
        State<T> state = default;
        state[0] = zero;
        dst.Fold(dst.IfEqual(solution.Managed, zero, zero, jobs.Count), state,
            new Method<T, TOps>(dst, program.Graph, live, solution, jobs, program.End));
    }

    private readonly struct Method<T, TOps>(TOps dst, TOps graph, TOps live,
        ResidentSolution.View<T, TOps> solution, ResidentJobs.View<T, TOps> jobs, T end)
        : IRowStep<T> where TOps : IIndexedWords<T>
    {
        private T C(uint n) => dst.Literal(n);

        public void Apply(T index, scoped Span<T> state)
        {
            T ordinal = jobs.Body(index);
            T entry = dst.Subtract(end, dst.Multiply(dst.Add(ordinal, C(1)), C(MethodDirectory.Fields)));
            T args = dst.And(graph.Load(dst.Add(entry, C(1))), C(SsaRows.CallArityMask));
            T start = graph.Load(dst.Add(entry, C(2))), length = graph.Load(dst.Add(entry, C(3)));
            T locals = dst.And(graph.Load(dst.Add(dst.Multiply(start, C(SsaRows.Stride)), C(SsaRows.Frame))), C(65535));
            T mode = solution.Ownership(ordinal).Mode;
            dst.Fold(length, state, new Instruction<T, TOps>(dst, graph, live, solution, start, dst.Add(args, locals), mode));
        }
    }

    private readonly struct Instruction<T, TOps>(TOps dst, TOps graph, TOps live,
        ResidentSolution.View<T, TOps> solution, T start, T frame, T mode)
        : IRowStep<T> where TOps : IIndexedWords<T>
    {
        private T C(uint n) => dst.Literal(n);

        public void Apply(T pc, scoped Span<T> state)
        {
            T zero = C(0), one = C(1);
            T pos = dst.Add(start, pc), row = dst.Multiply(pos, C(SsaRows.Stride));
            T place = dst.Multiply(pos, C(Stride));
            T depth = graph.Load(dst.Add(row, C(SsaRows.In)));
            T kind = dst.IfEqual(depth, zero, zero, graph.Load(row));
            T result = graph.Load(dst.Add(row, C(SsaRows.ResultType)));
            T call = dst.IfEqual(kind, C(Call), one, zero);
            T boundary = dst.IfEqual(kind, C(NewArray), one, call);
            T rewind = dst.IfEqual(mode, one, boundary, zero);
            T ret = dst.IfEqual(kind, C(Return), one, zero);
            T faultable = ResidentEffects.FaultBoundary(dst, kind, result);
            T owns = dst.IfEqual(mode, zero, zero, one);
            T returned = dst.IfEqual(graph.Load(dst.Add(row, C(SsaRows.Storage))), C(SsaStorage.IntArray), ret, zero);
            T action = dst.Or(dst.Or(dst.Multiply(rewind, C(RewindBefore)),
                    dst.Multiply(dst.And(owns, faultable), C(RestoreOnFault))),
                dst.Or(dst.Multiply(dst.And(owns, ret), C(RestoreOnReturn)), dst.Multiply(dst.And(owns, returned), C(CarryReturn))));
            dst.Store(dst.Add(place, C(RegionActions)), action, dst.Or(faultable, ret));
            dst.Store(dst.Add(place, C(High)), zero, boundary);
            dst.Fold(rewind, state, new Retain<T, TOps>(dst, graph, live, solution, row, place, pos, start, frame, depth, call));
        }
    }

    private readonly struct Retain<T, TOps>(TOps dst, TOps graph, TOps live,
        ResidentSolution.View<T, TOps> solution, T row, T place, T pos, T start, T frame, T depth, T call)
        : IRowStep<T> where TOps : IIndexedWords<T>
    {
        private T C(uint n) => dst.Literal(n);

        public void Apply(T unused, scoped Span<T> state)
        {
            T zero = C(0), one = C(1);
            T top = graph.Load(dst.Add(row, C(SsaRows.Top)));
            T roots = FrameOwnership.Roots(graph, dst.Multiply(start, C(SsaRows.Stride)), dst.Subtract(depth, one),
                top, frame, live.Load(pos));
            T callee = dst.IfEqual(call, one, dst.Subtract(graph.Load(dst.Add(row, C(SsaRows.High))), one), zero);
            T transfer = dst.IfEqual(solution.Ownership(callee).Mode, C(FrameOwnership.Preserve), zero, call);
            T arity = dst.And(graph.Load(dst.Add(row, C(SsaRows.Arity))), C(SsaRows.CallArityMask));
            T arg = dst.Add(frame, dst.Subtract(graph.Load(dst.Add(row, C(SsaRows.Left))), one));
            T prefix = dst.Subtract(ReferenceLiveness.Bit(dst, arg), one);
            T retained = dst.IfEqual(dst.And(transfer, dst.IfEqual(arity, zero, zero, one)), one,
                dst.And(roots, prefix), roots);
            dst.Store(dst.Add(place, C(High)), retained, one);
        }
    }
}
