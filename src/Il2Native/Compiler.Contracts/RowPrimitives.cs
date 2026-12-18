namespace Il2Native.Compiler.Resident;

// One iteration sees the previous state and updates its own lane only.
internal interface IRowStep<T>
{
    void Apply(T index, scoped Span<T> state);
}

// Total operations on unsigned 32-bit lanes. Both arms of a selection must be safe
// to evaluate, including on inactive rows.
internal interface IWordOps<T>
{
    T Literal(uint value);
    T And(T a, T b);
    T Or(T a, T b);
    T Add(T a, T b);
    T Multiply(T a, T b);
    T IfFits(T start, T count, T stride, T limit, T yes, T no);
    // An optional exclusive queue tail is re-read after each step. Count remains a hard bound.
    void Fold<TStep>(T count, scoped Span<T> state, TStep step, int tailSlot = -1) where TStep : IRowStep<T>, allows ref struct;
    T ShiftLeft(T value, int bits);
    T ShiftRight(T value, int bits);
    T PopCount(T value);
    T Subtract(T a, T b);
    T IfEqual(T a, T b, T yes, T no);
    T IfLess(T a, T b, T yes, T no);
}

// Random access is confined to one lane's private output range. Speculative
// reads outside that range return zero. A producer must prove every live write.
internal interface IIndexedWords<T> : IWordOps<T>
{
    int Capacity { get; }
    T Load(T index);
    void Store(T index, T value, T enabled);
}

// Plan disjoint work in queue order, synchronize, then merge in the same
// order. Only the merge advances the head and extends or cancels the queue.
internal interface IWorker<T>
{
    void Run(T index);
}

internal interface IByteWords<T> : IIndexedWords<T>
{
    void StoreByte(T offset, T value, T enabled);
}

internal interface IQueueWords<T> : IByteWords<T>
{
    void Drain<TPlan, TWork, TJoin>(int width, scoped Span<T> state, int head, int tail,
        TPlan plan, TWork work, TJoin join)
        where TPlan : IRowStep<T>, allows ref struct
        where TWork : IWorker<T>, allows ref struct
        where TJoin : IRowStep<T>, allows ref struct;
}
