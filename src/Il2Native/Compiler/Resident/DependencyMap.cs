using System.Runtime.CompilerServices;

namespace Il2Native.Compiler.Resident;

// The reached directory is immutable across this map. Each method resolves its
// owner independently, including callees whose type differs from the entry's.
internal static class DependencyMap
{
    internal const int Width = 5;

    internal static void Resolve<T, TOps, TSource>(TOps op, TSource image, ReadOnlySpan<T> methods,
        ReadOnlySpan<T> layout, int graphWidth, T part, Span<T> output)
        where TOps : IIndexedWords<T> where TSource : IByteSlice<T>, allows ref struct
    {
        T end = op.Literal((uint)(graphWidth - 1)), count = op.Load(end);
        T active = op.IfLess(part, count, op.Literal(1), op.Literal(0));
        T slot = op.Subtract(end, op.Multiply(op.Add(part, op.Literal(1)), op.Literal(MethodDirectory.Fields)));
        T rid = op.And(op.Load(slot), op.Literal(0xffffff));
        EntryDependencies.Define(op, image, methods, layout, rid, active, output[..4]);
        output[4] = count;
    }

    internal static void ResolveLinked<T, TOps, TSource>(TOps op, TOps catalog, TSource bytes,
        int graphWidth, T part, Span<T> output)
        where TOps : IIndexedWords<T> where TSource : IByteSlice<T>, allows ref struct
    {
        T end = op.Literal((uint)(graphWidth - 1)), count = op.Load(end);
        T active = op.IfLess(part, count, op.Literal(1), op.Literal(0));
        T slot = op.Subtract(end, op.Multiply(op.Add(part, op.Literal(1)), op.Literal(MethodDirectory.Fields)));
        T token = op.Load(slot);
        ImageCatalog.Record<T> row = default;
        ImageCatalog.Locate(catalog, token, row);
        T rid = op.Subtract(op.And(token, op.Literal(0xffffff)), row[2]);
        var image = new ImageWindow<T, TOps, TSource>(op, bytes, row[0], row[1]);
        row[ImageCatalog.Info + 15] = op.IfEqual(row[2], op.Literal(0), row[ImageCatalog.Info + 15], op.Literal(0));
        EntryDependencies.Define(op, image, row[ImageCatalog.Methods..ImageCatalog.Info],
            row[(ImageCatalog.Info + 8)..(ImageCatalog.Info + 16)], rid, active, output[..4]);
        output[4] = count;
    }

    [InlineArray(1)]
    private struct Status<T> { private T first; }

    internal static void Join<T, TOps>(TOps op, Span<T> output) where TOps : IIndexedWords<T>
    {
        // Keep the root's initializer tokens for the following body maps.
        // Report the first callee failure in directory order, independent of completion order.
        T zero = op.Literal(0), count = op.Load(op.Literal(4));
        Status<T> status = default;
        status[0] = op.Load(zero);
        op.Fold(op.IfEqual(count, zero, zero, op.Subtract(count, op.Literal(1))), status,
            new Check<T, TOps>(op));
        output[0] = status[0];
        for (uint i = 1; i <= 3; i++)
            output[(int)i] = op.IfEqual(status[0], zero, op.Load(op.Literal(i)), zero);
    }

    private readonly struct Check<T, TOps>(TOps op) : IRowStep<T> where TOps : IIndexedWords<T>
    {
        public void Apply(T index, scoped Span<T> state)
        {
            T zero = op.Literal(0), one = op.Literal(1);
            T row = op.Multiply(op.Add(index, one), op.Literal(Width));
            T error = op.Load(row);
            T pending = op.Or(op.Load(op.Add(row, one)), op.Load(op.Add(row, op.Literal(2))));
            error = op.IfEqual(error, zero, op.IfEqual(pending, zero, zero, op.Literal(11)), error);
            state[0] = op.IfEqual(state[0], zero, error, state[0]);
        }
    }
}
