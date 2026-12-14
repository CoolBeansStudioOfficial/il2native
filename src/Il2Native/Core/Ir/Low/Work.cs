#nullable enable
using System;
using System.Collections.Generic;
using System.Threading;

namespace Il2Native.IL.Ir;

/// <summary>Work over a list fixed beforehand, on every core (docs/MIDDLE-END-PLAN.md, ME-C.1): each item is computed from
/// frozen data into its own object, so the result is the same with one worker and with many. Every parallel step of a compile
/// runs here (the engine's batches, the specialisation, the solve's stage 1, the lowering jobs, the low passes, the back end):
/// one pool of deep-stack workers (the passes recurse along dominator trees), made once and reused, never a thread per call.
/// A failure is the lowest item's that failed, as a serial loop's.</summary>
public static class Work
{
    /// <summary>The workers a list gets: IL2NATIVE_PROCESSORS when set (the workers gate's switch), else the cores, at most 16.</summary>
    public static int Workers =>
        int.TryParse(Environment.GetEnvironmentVariable("IL2NATIVE_PROCESSORS"), out int n) && n > 0 ? n : Math.Min(Environment.ProcessorCount, 16);

    /// <summary>item(0..count-1) on the pool, at most <see cref="Workers"/> at once (fewer for a short list: one per 16 items, or
    /// per <paramref name="per"/>); returns when every item is done. One worker takes the items in list order (rule 7). Called from
    /// a worker of the pool (a nested list), the caller takes items too, so a nested list never waits on a full pool.</summary>
    public static void Each(int count, Action<int> item, int per = 16)
    {
        if (count == 0) return;
        int limit = Math.Min(Workers, Math.Max(1, count / Math.Max(1, per)));
        Pool.Instance.Run(new Job(item, count, limit));
    }

    /// <summary>A work list that grows while it runs (lowering's demand-driven jobs, IL/Lower/LowerJobs.cs): items 0..count-1, each run
    /// at most once; <paramref name="roots"/> are claimed first, and an item demands others with the action it is given (claimed by an
    /// atomic change of the item's state, queued if it was unclaimed). Returns which items ran, the least set closed under the demands
    /// from the roots: when no item's demands depend on which items ran before it, that set does not depend on the workers or the order
    /// the items ran in. Workers pull from a lock-free queue; an idle worker parks only while the queue is empty and an item still runs.
    /// It returns when the queue is empty and no worker is busy. A failure is the lowest item's that failed, as Each's.</summary>
    public static bool[] Demand(int count, IEnumerable<int> roots, Action<int, Action<int>> item, bool serial = false)
    {
        var d = new DemandList(count, item);
        foreach (int r in roots) d.Push(r);
        if (d.Empty) { }
        else if (serial || Workers == 1) d.Serial();
        else Each(Workers, _ => d.Drain(), per: 1);
        if (d.Failure != null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(d.Failure).Throw();
        var ran = new bool[count];
        for (int i = 0; i < count; i++) ran[i] = d.Claimed(i);
        return ran;
    }

    sealed class DemandList(int count, Action<int, Action<int>> item)
    {
        readonly int[] _state = new int[count];
        readonly System.Collections.Concurrent.ConcurrentQueue<int> _queue = new();
        readonly SemaphoreSlim _wake = new(0);
        readonly Action<int, Action<int>> _item = item;
        /// <summary>Items claimed and not finished (queued or running): 0 means done.</summary>
        int _pending, _sleepers;
        volatile bool _done;
        int _failedAt = int.MaxValue;
        public Exception? Failure;
        Action<int>? _push;

        public bool Claimed(int i) => Volatile.Read(ref _state[i]) != 0;
        public bool Empty => Volatile.Read(ref _pending) == 0;

        public void Push(int k)
        {
            if ((uint)k >= (uint)_state.Length) throw new ArgumentOutOfRangeException(nameof(k), k, "an item outside the work list");
            if (Interlocked.CompareExchange(ref _state[k], 1, 0) != 0) return;
            Interlocked.Increment(ref _pending);
            _queue.Enqueue(k);
            Interlocked.MemoryBarrier(); // (the item is visible before the sleepers are read: a parked worker's count is read after it)
            // (a parked worker woken only when one is parked: the semaphore is off the path while every worker is busy)
            if (Volatile.Read(ref _sleepers) > 0) _wake.Release();
        }

        void Run(int k)
        {
            try { _item(k, _push ??= Push); }
            catch (Exception e) { lock (this) if (k < _failedAt) { _failedAt = k; Failure = e; } }
            if (Interlocked.Decrement(ref _pending) == 0) { _done = true; _wake.Release(Math.Max(1, PoolSize + 1)); }
        }

        /// <summary>One thread, the queue in its order.</summary>
        public void Serial()
        {
            while (_queue.TryDequeue(out int k)) Run(k);
            _done = true;
        }

        /// <summary>One worker: takes items until the list is done.</summary>
        public void Drain()
        {
            var spin = new SpinWait();
            for (; ; )
            {
                if (_queue.TryDequeue(out int k)) { spin.Reset(); Run(k); continue; }
                if (_done) return;
                if (!spin.NextSpinWillYield) { spin.SpinOnce(); continue; }
                // (park: counted first, then the queue looked at again, so a push either sees the sleeper or its item is seen here)
                Interlocked.Increment(ref _sleepers);
                // (the wait is bounded: a wake-up missed for any reason costs a few milliseconds, never the compile)
                if (_queue.IsEmpty && !_done) _wake.Wait(20);
                Interlocked.Decrement(ref _sleepers);
                spin.Reset();
            }
        }
    }

    /// <summary>The worker index of the calling thread in the pool (0..), or -1 off the pool: the key of per-worker scratch.</summary>
    public static int WorkerIndex => Pool.t_worker ? Pool.t_index : -1;

    /// <summary>The size of the pool: per-worker scratch tables are this long.</summary>
    public static int PoolSize => Pool.Instance.Size;

    /// <summary>Scratch of one kind per pool worker, cleared and reused by the next item the worker takes (rustc's per-worker arenas,
    /// Cranelift's reused context): keyed by <see cref="WorkerIndex"/>, so no two threads share one. Off the pool a fresh one each time.
    /// The user clears it before use and lets go of what it holds after (a work list, a set of blocks).</summary>
    public sealed class PerWorker<T>(Func<T> make) where T : class
    {
        T?[]? _byWorker;
        public T Get()
        {
            int i = WorkerIndex;
            if (i < 0) return make();
            var w = Volatile.Read(ref _byWorker) ?? Interlocked.CompareExchange(ref _byWorker, new T?[PoolSize], null) ?? _byWorker!;
            return w[i] ??= make();
        }
    }

    sealed class Job(Action<int> item, int count, int limit)
    {
        public readonly Action<int> Item = item;
        public readonly int Count = count, Limit = limit;
        public int Next = -1, Done, Takers, FailedAt = int.MaxValue;
        public Exception? Failure;
        public readonly ManualResetEventSlim Finished = new(false);

        /// <summary>Takes items until none is left; each index is taken once, an index past a failure counted and not run.</summary>
        public void Drain()
        {
            for (; ; )
            {
                int i = Interlocked.Increment(ref Next);
                if (i >= Count) return;
                if (i <= Volatile.Read(ref FailedAt))
                {
                    try { Item(i); }
                    catch (Exception e) { lock (this) if (i < FailedAt) { FailedAt = i; Failure = e; } }
                }
                if (Interlocked.Increment(ref Done) == Count) Finished.Set();
            }
        }
    }

    sealed class Pool
    {
        // (made on first use, as many workers as the cores allow at most (16), or IL2NATIVE_PROCESSORS more; background threads that wait)
        static Pool? s_instance;
        static readonly object s_make = new();
        public static Pool Instance { get { if (s_instance is { } p) return p; lock (s_make) return s_instance ??= new Pool(Math.Max(Workers, Math.Min(Environment.ProcessorCount, 16))); } }

        [ThreadStatic] internal static int t_index;
        [ThreadStatic] internal static bool t_worker;

        readonly Thread[] _threads;
        readonly List<Job> _jobs = [];
        readonly SemaphoreSlim _wake = new(0);
        public int Size => _threads.Length;

        Pool(int size)
        {
            _threads = new Thread[size];
            for (int t = 0; t < size; t++)
            {
                int index = t;
                _threads[t] = new Thread(() => Loop(index), 256 << 20) { IsBackground = true, Name = "il2native work " + (t + 1) };
                _threads[t].Start();
            }
        }

        void Loop(int index)
        {
            t_worker = true; t_index = index;
            for (; ; )
            {
                _wake.Wait();
                while (Take() is { } job)
                {
                    job.Drain();
                    lock (_jobs) job.Takers--;
                }
            }
        }

        /// <summary>A job with items left and room for one more worker (the oldest first), counted as taken.</summary>
        Job? Take()
        {
            lock (_jobs)
            {
                foreach (var j in _jobs)
                    if (j.Takers < j.Limit && Volatile.Read(ref j.Next) + 1 < j.Count) { j.Takers++; return j; }
                return null;
            }
        }

        public void Run(Job job)
        {
            bool nested = t_worker;
            lock (_jobs) { _jobs.Add(job); if (nested) job.Takers++; }
            // (a worker that asks takes items itself, counted as one of the job's; the others are woken)
            int wake = Math.Min(_threads.Length, nested ? job.Limit - 1 : job.Limit);
            if (wake > 0) _wake.Release(wake);
            if (nested) { job.Drain(); lock (_jobs) job.Takers--; }
            job.Finished.Wait();
            lock (_jobs) _jobs.Remove(job);
            job.Finished.Dispose();
            if (job.Failure != null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(job.Failure).Throw();
        }
    }
}
