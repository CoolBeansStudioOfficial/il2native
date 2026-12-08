#nullable enable
using System;
using System.Collections.Generic;
using System.Runtime.ExceptionServices;
using System.Threading;

namespace Il2Native.IL.Cache;

/// <summary>Runs one batch of imports for shift 6's engine (docs/design/SHIFT-1.md 4.6, SHIFT-6.md 2.6). A batch is the
/// engine's whole queue of method nodes at that point, never sized by the thread count, and the engine applies the
/// results in node-id order after Run returns (DECISION 20261205-212605, amendment a): so range widening and the module
/// bytes do not depend on the executor. Run returns when every item is done. When items throw, Run rethrows the
/// exception of the earliest item in the batch, the one the serial loop would have met first; items after it may still
/// have run (an import has no effect beyond its own result, which the engine then does not apply).
/// Generic over the item so that it does not depend on the engine's node type: the engine calls
/// <c>executor.Run(batch, importOne)</c> with its <c>IReadOnlyList&lt;MethodNode&gt;</c>.</summary>
public interface IImportExecutor
{
    void Run<T>(IReadOnlyList<T> batch, Action<T> importOne);
}

/// <summary>Today's loop: each item in batch order, on the calling thread; the first exception ends the batch.</summary>
public sealed class SerialImportExecutor : IImportExecutor
{
    public static readonly SerialImportExecutor Instance = new();
    public void Run<T>(IReadOnlyList<T> batch, Action<T> importOne)
    {
        for (int i = 0; i < batch.Count; i++) importOne(batch[i]);
    }
}

/// <summary>The batch on several threads. Items are taken one at a time from a shared counter in batch order (imports
/// differ in cost by orders of magnitude, so a fixed split would leave threads idle). The worker threads are made once
/// per executor with a large stack (the importer and the constant propagation recurse over the IR) and kept for the
/// next batch; the calling thread works too. Exceptions are kept per item and the earliest is rethrown.</summary>
public sealed class ParallelImportExecutor : IImportExecutor, IDisposable
{
    /// <summary>The workers IL2NATIVE_PARALLEL asks for: 0 serial, 1 one per core (at most 16), n that many; unset or not a
    /// number: serial (the default until piece 4 shows every suite byte-identical, docs/design/SHIFT-1.md 3.4). Read per
    /// compile by the caller (RULE 20261205-215248), never into a static.</summary>
    public static int Workers(string? value)
    {
        int cores = Math.Min(Environment.ProcessorCount, 16);
        if (value == "1") return cores;
        return int.TryParse(value, out int n) && n > 1 ? n : 0;
    }

    public static int Workers() => Workers(Environment.GetEnvironmentVariable("IL2NATIVE_PARALLEL"));

    /// <summary>The executor for that many workers: serial for 0 or 1.</summary>
    public static IImportExecutor For(int workers) => workers > 1 ? new ParallelImportExecutor(workers) : SerialImportExecutor.Instance;

    /// <summary>Below this many items a batch runs on the calling thread: waking the workers costs more than it saves.</summary>
    public int ParallelFrom = 4;
    const int StackSize = 64 << 20;

    readonly int _workers;
    readonly Thread[] _threads;
    readonly object _lock = new();
    // (the current batch, as one closure over its items: the workers do not know T)
    Action<int>? _item;
    int _count, _next, _busy, _generation;
    Exception?[]? _failures;
    bool _disposed;
    readonly ManualResetEventSlim _done = new(false);

    public ParallelImportExecutor(int workers)
    {
        _workers = Math.Max(1, workers);
        _threads = new Thread[_workers - 1];
        for (int i = 0; i < _threads.Length; i++)
        {
            _threads[i] = new Thread(Work, StackSize) { IsBackground = true, Name = "il2native import " + (i + 1) };
            _threads[i].Start();
        }
    }

    public int WorkerCount => _workers;

    public void Run<T>(IReadOnlyList<T> batch, Action<T> importOne)
    {
        int n = batch.Count;
        if (n == 0) return;
        if (_threads.Length == 0 || n < ParallelFrom)
        {
            SerialImportExecutor.Instance.Run(batch, importOne);
            return;
        }
        var failures = new Exception?[n];
        lock (_lock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            _item = i => importOne(batch[i]);
            _count = n; _next = 0; _failures = failures;
            _busy = _threads.Length;
            _done.Reset();
            _generation++;
            Monitor.PulseAll(_lock);
        }
        Drain(_item!, n, failures);
        _done.Wait();
        lock (_lock) { _item = null; _failures = null; }
        for (int i = 0; i < n; i++)
            if (failures[i] is { } e) ExceptionDispatchInfo.Capture(e).Throw();
    }

    void Drain(Action<int> item, int n, Exception?[] failures)
    {
        for (; ; )
        {
            int i = Interlocked.Increment(ref _next) - 1;
            if (i >= n) return;
            try { item(i); }
            catch (Exception e) { failures[i] = e; }
        }
    }

    void Work()
    {
        int seen = 0;
        for (; ; )
        {
            Action<int> item; int n; Exception?[] failures;
            lock (_lock)
            {
                while (_generation == seen && !_disposed) Monitor.Wait(_lock);
                if (_disposed) return;
                seen = _generation;
                item = _item!; n = _count; failures = _failures!;
            }
            Drain(item, n, failures);
            if (Interlocked.Decrement(ref _busy) == 0) _done.Set();
        }
    }

    public void Dispose()
    {
        lock (_lock) { _disposed = true; Monitor.PulseAll(_lock); }
    }
}
