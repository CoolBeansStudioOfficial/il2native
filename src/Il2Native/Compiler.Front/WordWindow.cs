namespace Il2Native.Compiler.Resident;

// Dynamic subrange of lane-local storage. Out-of-range indices stay out of range
// even when adding the base would wrap around.
internal readonly struct WordWindow<T, TOps>(TOps op, T start, T length) : IIndexedWords<T>
    where TOps : IIndexedWords<T>
{
    public int Capacity => op.Capacity;
    private T Address(T index) => op.IfLess(index, length, op.Add(start, index), op.Literal(uint.MaxValue));
    public T Load(T index) => op.Load(Address(index));
    public void Store(T index, T value, T enabled) => op.Store(Address(index), value, enabled);
    public void Fold<TStep>(T count, scoped Span<T> state, TStep step, int tailSlot = -1)
        where TStep : IRowStep<T>, allows ref struct => op.Fold(count, state, step, tailSlot);
    public T Literal(uint value) => op.Literal(value);
    public T And(T a, T b) => op.And(a, b);
    public T Or(T a, T b) => op.Or(a, b);
    public T Add(T a, T b) => op.Add(a, b);
    public T Multiply(T a, T b) => op.Multiply(a, b);
    public T IfFits(T start, T count, T stride, T limit, T yes, T no) => op.IfFits(start, count, stride, limit, yes, no);
    public T ShiftLeft(T value, int bits) => op.ShiftLeft(value, bits);
    public T ShiftRight(T value, int bits) => op.ShiftRight(value, bits);
    public T PopCount(T value) => op.PopCount(value);
    public T Subtract(T a, T b) => op.Subtract(a, b);
    public T IfEqual(T a, T b, T yes, T no) => op.IfEqual(a, b, yes, no);
    public T IfLess(T a, T b, T yes, T no) => op.IfLess(a, b, yes, no);
}
