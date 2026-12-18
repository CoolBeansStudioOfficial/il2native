using System.Runtime.CompilerServices;
using static Il2Native.Compiler.Resident.DiagnosticOriginRow;

namespace Il2Native.Compiler.Resident;

// Format a freeze failure from published identities alone. The front end has
// already attached any import error names. Never reopen the images to look
// up an operation rejected by freeze.
internal static class FreezeDiagnosticProjection
{
    [InlineArray(1)]
    private struct Part<T> { private T first; }

    internal static void Define<T, TOps>(TOps output, TOps modules, int count, ReadOnlySpan<T> frozen)
        where TOps : IIndexedWords<T>
    {
        T zero = output.Literal(0), one = output.Literal(1);
        Part<T> state = default;
        state[0] = zero;
        output.Fold(output.IfEqual(frozen[4], zero, zero, one), state,
            new Publish<T, TOps>(output, modules, count, frozen[4], frozen[5], frozen[6], frozen[7], frozen[8]));
    }

    private readonly struct Publish<T, TOps>(TOps output, TOps modules, int count,
        T caller, T offset, T requested, T shape, T selected) : IRowStep<T> where TOps : IIndexedWords<T>
    {
        public void Apply(T _, scoped Span<T> state)
        {
            T zero = output.Literal(0), one = output.Literal(1);
            var (callerPart, callerToken) = Origin(caller);
            var (requestedPart, requestedToken) = Origin(requested);
            output.Store(zero, callerPart, one);
            output.Store(one, callerToken, one);
            for (uint field = Names; field < NameWidth; field++) output.Store(output.Literal(field), zero, one);
            output.Store(output.Literal(DiagnosticOriginRow.CallSite), offset, one);
            output.Store(output.Literal(RequestedAssembly), requestedPart, one);
            output.Store(output.Literal(RequestedToken), requestedToken, one);
            output.Store(output.Literal(Shape), shape, one);
            output.Store(output.Literal(Selected), selected, one);
        }

        private (T Part, T Token) Origin(T token)
        {
            T zero = output.Literal(0);
            if (count == 0) return (zero, token);
            T rid = output.And(token, output.Literal(0xffffff));
            T stride = output.Literal(ModuleRanks.Width);
            Part<T> position = default;
            position[0] = zero;
            output.Fold(output.Literal((uint)count), position, new Locate<T, TOps>(output, modules, rid, stride));
            T basis = modules.Load(output.Multiply(position[0], stride));
            return (position[0], output.Subtract(token, basis));
        }
    }

    private readonly struct Locate<T, TOps>(TOps output, TOps modules, T rid, T stride) : IRowStep<T>
        where TOps : IIndexedWords<T>
    {
        public void Apply(T slot, scoped Span<T> position)
        {
            T basis = modules.Load(output.Multiply(slot, stride));
            position[0] = output.IfLess(basis, rid, slot, position[0]);
        }
    }
}
