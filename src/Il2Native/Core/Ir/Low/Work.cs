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
