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
    // Each worker receives one body row, arity, start and reserved length.
    // Its summary replaces the body row before the ordered join.

    // A MethodDef occupies at least 14 bytes. Reserve a reverse index by RID
    // without inspecting metadata before executor selection.
    internal static int Width(int bytes, int maxImage) =>
        checked(bytes * (Stride + Fields) + Scratch + maxImage / 14 + 1);

    internal static int DiagnosticMethodIndex(int bytes) => checked(MethodDirectory.EffectFlagIndex(bytes) + 1);

    internal static int DecodedTemplateIndex(int capacity) => checked(MethodDirectory.EffectFlagIndex(capacity) + 2);

    [InlineArray(StateWidth)]
    private struct State<T> { private T first; }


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
        for (int i = 0; i < StateWidth; i++) state[i] = zero;
        state[Tail] = op.IfEqual(info[3], zero, zero, one);
        T extra = includeExports ? exports.Load(one) : zero;
        state[Error] = includeExports ? exports.Load(zero) : zero;
        state[Tail] = op.Add(state[Tail], extra);
        op.Drain(Workers, state, Head, Tail,
            new Reserve<T, TOps, TemplateImporter.BodySource<T, TOps, TSource>>(op,
                new(op, image, metadata, headers, linked, catalog), raw,
                info[3], capacity, first, jobs, includeExports, exports, extra),
            new TemplateImporter.Worker<T, TOps, TSource>(op, image, metadata, info, generics, jobs, linked, catalog),
            new Merge<T, TOps>(op, capacity, first, jobs));
        // No template consumer remains after the ordered drain. Turn each
        // private symbolic graph into its concrete instance in place.
        T project = op.IfEqual(state[Error], zero,
            op.IfEqual(state[SymbolicInstances], one, state[Tail], zero), zero);
        op.Fold(project, state, new SpecializeInstance<T, TOps>(op, first));
        op.Store(end, state[Tail], one);
        op.Store(jobs, state[ProtectedCalls], one);
        // Only test audit runs read this counter at completion. Later
        // compiler passes do not schedule work from it.
        op.Store(op.Add(jobs, op.Literal(2)), state[TemplatesDecoded], one);
        return (state[Error], state[4], state[5], state[6], state[7], state[8], state[9], state[DiagnosticMethod]);
    }
}
