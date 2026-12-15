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
    public static void Each(int count, Action<int> item, int per = 16, [System.Runtime.CompilerServices.CallerFilePath] string file = "", [System.Runtime.CompilerServices.CallerLineNumber] int line = 0)
    {
        if (count == 0) return;
        int limit = Math.Min(Workers, Math.Max(1, count / Math.Max(1, per)));
        double t0 = Il2Native.IL.Probe.On ? Il2Native.IL.Probe.Now : 0;
        var job = new Job(item, count, limit);
        Pool.Instance.Run(job);
        if (Il2Native.IL.Probe.On) Il2Native.IL.Probe.Job(t0, Il2Native.IL.Probe.Now, count, limit, job.Sum, job.Max, job.Distinct, System.IO.Path.GetFileNameWithoutExtension(file) + ":" + line);
    }

    /// <summary>The order to start a list's items in when a few are much longer than the rest: the items of at least
    /// <paramref name="threshold"/> weight (a size: the result never depends on it) first, heaviest first (ties in list order), then
    /// the others in list order; null when no item is that heavy. A pooled step waits for its last item: one large function begun
    /// late was most of the back end's steps (f449's IlInterpreter.Execute). Each item writes only its own, so the order changes
    /// no result.</summary>
    public static int[]? HeavyFirst(int count, Func<int, int> weight, int threshold)
    {
        List<(int W, int I)>? heavy = null;
        for (int i = 0; i < count; i++) if (weight(i) is int w && w >= threshold) (heavy ??= []).Add((w, i));
        if (heavy == null) return null;
        heavy.Sort((a, b) => a.W != b.W ? b.W.CompareTo(a.W) : a.I.CompareTo(b.I));
        var order = new int[count];
        var first = new bool[count];
        int k = 0;
        foreach (var (_, i) in heavy) { order[k++] = i; first[i] = true; }
        for (int i = 0; i < count; i++) if (!first[i]) order[k++] = i;
        return order;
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
        else { double pt0 = Il2Native.IL.Probe.On ? Il2Native.IL.Probe.Now : 0; Each(Workers, _ => d.Drain(), per: 1); if (Il2Native.IL.Probe.On) Il2Native.IL.Probe.Rec($"J	{pt0:F2}	{Il2Native.IL.Probe.Now:F2}	{d.Items}	{Workers}	{Il2Native.IL.Probe.Ms(d.Sum):F2}	{Il2Native.IL.Probe.Ms(d.Max):F2}	{Workers}	Demand items"); }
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

        public long Sum, Max; public int Items;
        void Run(int k)
        {
            long pt = Il2Native.IL.Probe.T0();
            try { _item(k, _push ??= Push); }
            catch (Exception e) { lock (this) if (k < _failedAt) { _failedAt = k; Failure = e; } }
            if (pt != 0) { long dd = System.Diagnostics.Stopwatch.GetTimestamp() - pt; Interlocked.Add(ref Sum, dd); Interlocked.Increment(ref Items); long mm; while ((mm = Volatile.Read(ref Max)) < dd && Interlocked.CompareExchange(ref Max, dd, mm) != mm) { } if (Il2Native.IL.Probe.Ms(dd) > 15) Il2Native.IL.Probe.Rec($"DX	{Il2Native.IL.Probe.Now:F1}	{Il2Native.IL.Probe.Ms(dd):F1}	{k}"); }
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
            int pslot = (Pool.t_worker ? Pool.t_index + 1 : 0) * 16; bool idle = false;
            try {
            for (; ; )
            {
                if (_queue.TryDequeue(out int k)) { if (idle) { idle = false; Il2Native.IL.Probe.Busy[pslot]++; } spin.Reset(); Run(k); continue; }
                if (!idle && Il2Native.IL.Probe.On) { idle = true; Il2Native.IL.Probe.Busy[pslot]--; }
                if (_done) return;
                if (!spin.NextSpinWillYield) { spin.SpinOnce(); continue; }
                // (park: counted first, then the queue looked at again, so a push either sees the sleeper or its item is seen here)
                Interlocked.Increment(ref _sleepers);
                // (the wait is bounded: a wake-up missed for any reason costs a few milliseconds, never the compile)
                if (_queue.IsEmpty && !_done) _wake.Wait(20);
                Interlocked.Decrement(ref _sleepers);
                spin.Reset();
            }
            } finally { if (idle) Il2Native.IL.Probe.Busy[pslot]++; }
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
        public int Next = -1, Done, Takers, FailedAt = int.MaxValue, Distinct;
        public long Sum, Max;
        public Exception? Failure;
        public readonly ManualResetEventSlim Finished = new(false);

        /// <summary>Takes items until none is left; each index is taken once, an index past a failure counted and not run.</summary>
        public void Drain()
        {
            bool probe = Il2Native.IL.Probe.On;
            int slot = (Pool.t_worker ? Pool.t_index + 1 : 0) * 16;
            bool any2 = false;
            for (; ; )
            {
                int i = Interlocked.Increment(ref Next);
                if (i >= Count) break;
                long t0 = probe ? System.Diagnostics.Stopwatch.GetTimestamp() : 0;
                if (probe) Il2Native.IL.Probe.Busy[slot]++;
                if (i <= Volatile.Read(ref FailedAt))
                {
                    try { Item(i); }
                    catch (Exception e) { lock (this) if (i < FailedAt) { FailedAt = i; Failure = e; } }
                }
                if (probe)
                {
                    Il2Native.IL.Probe.Busy[slot]--; long d = System.Diagnostics.Stopwatch.GetTimestamp() - t0;
                    Interlocked.Add(ref Sum, d);
                    long m; while ((m = Volatile.Read(ref Max)) < d && Interlocked.CompareExchange(ref Max, d, m) != m) { }
                    if (!any2) { any2 = true; Interlocked.Increment(ref Distinct); }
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
        // (ME-R4.19: no lock a worker takes. The jobs with items left are published whole, oldest first: the workers read the array
        // as it stands, a caller that adds or takes out a job writes a new one (under _write, which only the callers take). A job's
        // takers are counted by atomic changes. Each worker parks on its own semaphore and says so in _parked; a caller wakes the
        // parked ones it needs, each through its own semaphore. Before, one lock over the job list (every Take and every finish) and
        // one semaphore every worker waited on: f449's most contended locks, 13,000 waits.)
        Job[] _jobs = [];
        readonly object _write = new();
        readonly SemaphoreSlim[] _wake;
        readonly int[] _parked;
        public int Size => _threads.Length;

        Pool(int size)
        {
            _threads = new Thread[size];
            _wake = new SemaphoreSlim[size];
            _parked = new int[size];
            for (int t = 0; t < size; t++) _wake[t] = new SemaphoreSlim(0);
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
                while (Take() is { } job)
                {
                    job.Drain();
                    Interlocked.Decrement(ref job.Takers);
                }
                // (parked: said first, then the jobs looked at again, so a caller that adds one either sees this worker parked and wakes
                // it, or its job is seen here. A wake that came after the look is taken by the wait at once)
                Interlocked.Exchange(ref _parked[index], 1);
                if (HasWork() && Interlocked.CompareExchange(ref _parked[index], 0, 1) == 1) continue;
                _wake[index].Wait();
            }
        }

        /// <summary>A job with items left and room for one more worker (the oldest first), counted as taken.</summary>
        Job? Take()
        {
            foreach (var j in Volatile.Read(ref _jobs))
            {
                if (Volatile.Read(ref j.Next) + 1 >= j.Count || Volatile.Read(ref j.Takers) >= j.Limit) continue;
                if (Interlocked.Increment(ref j.Takers) <= j.Limit) return j;
                Interlocked.Decrement(ref j.Takers);
            }
            return null;
        }

        /// <summary>A job a worker could take now.</summary>
        bool HasWork()
        {
            foreach (var j in Volatile.Read(ref _jobs))
                if (Volatile.Read(ref j.Next) + 1 < j.Count && Volatile.Read(ref j.Takers) < j.Limit) return true;
            return false;
        }

        /// <summary>Up to n parked workers woken, each through its own semaphore.</summary>
        void Wake(int n)
        {
            for (int t = 0; t < _parked.Length && n > 0; t++)
                if (Volatile.Read(ref _parked[t]) == 1 && Interlocked.CompareExchange(ref _parked[t], 0, 1) == 1) { _wake[t].Release(); n--; }
        }

        public void Run(Job job)
        {
            bool nested = t_worker;
            if (nested) Interlocked.Increment(ref job.Takers);
            lock (_write)
            {
                var a = _jobs;
                var b = new Job[a.Length + 1];
                a.CopyTo(b, 0);
                b[a.Length] = job;
                Volatile.Write(ref _jobs, b);
            }
            // (the job is seen before the parked workers are read: Loop's order mirrored)
            Interlocked.MemoryBarrier();
            // (a worker that asks takes items itself, counted as one of the job's; the others are woken)
            int wake = Math.Min(_threads.Length, nested ? job.Limit - 1 : job.Limit);
            if (wake > 0) Wake(wake);
            if (nested) { job.Drain(); Interlocked.Decrement(ref job.Takers); }
            job.Finished.Wait();
            lock (_write)
            {
                var a = _jobs;
                int at = Array.IndexOf(a, job);
                var b = new Job[a.Length - 1];
                Array.Copy(a, 0, b, 0, at);
                Array.Copy(a, at + 1, b, at, a.Length - at - 1);
                Volatile.Write(ref _jobs, b);
            }
            job.Finished.Dispose();
            if (job.Failure != null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(job.Failure).Throw();
        }
    }
}
