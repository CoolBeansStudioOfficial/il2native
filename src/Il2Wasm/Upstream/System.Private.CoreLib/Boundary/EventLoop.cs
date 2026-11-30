// The run loop of a build with one thread (IL2WASM_NO_THREADS=1, or a program that starts none): what the timer thread and the
// thread pool's workers do in a build with threads, the only thread does when it would otherwise block. Modelled on dotnet/runtime's
// single-threaded wasm variants (TimerQueue.Browser.cs and TimerQueue.Wasi.cs: the timers' due times are kept, and the host's
// loop calls back when the next is due; ThreadPool.Wasi.cs / ThreadPool.Browser.cs: the work queued to the pool runs on the one
// thread), with the host's one sleep import in place of the host's event loop.
//
// Every wait of the program (Monitor.Wait, Task.Wait/GetResult and everything built on it, WaitHandle, Thread.Sleep, SemaphoreSlim) comes
// down to Atomic.Wait32 on a word another thread would change: Wait32 here runs the due timers and the queued pool work, and sleeps
// (the host's sleep) until the next timer is due or the wait's time is up. A wait with nothing that can end it sleeps without end, as
// a .NET program that waits for what never comes hangs. Timers pending when Main returns do not run: as in .NET, a timer does not
// keep a process alive.
using System;
using System.Threading;

namespace Il2Wasm.Runtime
{
    public static class EventLoop
    {
        static bool s_workRequested;
        // (what the loop runs is registered by the first timer and the first request for work: a program that has neither does not
        // carry the timer queue or the pool's dispatch in its module for a wait)
        static Action? s_dispatch;
        public delegate bool FireDueTimers(long nowMs, out long nextDueMs);
        static FireDueTimers? s_timers;

        /// <summary>The thread pool was asked for a worker: this thread runs its queue (dispatch) the next time it waits.</summary>
        public static void RequestWork(Action dispatch) { s_dispatch = dispatch; s_workRequested = true; }

        /// <summary>The first timer: fire runs the due ones.</summary>
        public static void RegisterTimers(FireDueTimers fire) => s_timers ??= fire;

        /// <summary>Runs what is due now: the timers whose time has come (queued to the pool as .NET's timer thread does, in the order
        /// the timer thread would) and the pool's queue; whether anything ran. nextDueMs: the due time of the next timer (long.MaxValue
        /// when there is none).</summary>
        static bool Pump(out long nextDueMs)
        {
            bool ran = false;
            nextDueMs = long.MaxValue;
            if (s_timers != null && s_timers(Environment.TickCount64, out nextDueMs)) ran = true;
            while (s_workRequested)
            {
                s_workRequested = false;
                s_dispatch!();
                ran = true;
            }
            if (ran && s_timers != null) s_timers(Environment.TickCount64, out nextDueMs);
            return ran;
        }

        /// <summary>Atomic.Wait32 in a build with one thread: 0 the location changed while it waited, 1 it differed at the start,
        /// 2 the time (nanoseconds; negative: none) is up.</summary>
        public static int Wait32(ref int location, int expected, long timeoutNs)
        {
            if (Atomic.Load32(ref location) != expected) return 1;
            long end = timeoutNs < 0 ? long.MaxValue : Engine.MonotonicNs() + timeoutNs;
            for (;;)
            {
                bool ran = Pump(out long nextDueMs);
                if (Atomic.Load32(ref location) != expected) return 0;
                if (ran) continue;
                long now = Engine.MonotonicNs();
                if (now >= end) return 2;
                // sleep until the next timer is due or the wait is over, whichever is first (at most a second at a time when there
                // is neither: the wait that never ends)
                long wakeNs = end;
                if (nextDueMs != long.MaxValue)
                {
                    long dueNs = now + Math.Max(nextDueMs - Environment.TickCount64, 0) * 1000000L;
                    if (dueNs < wakeNs) wakeNs = dueNs;
                }
                long waitNs = wakeNs - now;
                if (waitNs > 1000000000L) waitNs = 1000000000L;
                // (a started millisecond is slept whole: the timers' due times are in milliseconds)
                int ms = (int)((waitNs + 999999) / 1000000);
                if (ms > 0) Engine.SleepMs(ms);
            }
        }
    }
}
