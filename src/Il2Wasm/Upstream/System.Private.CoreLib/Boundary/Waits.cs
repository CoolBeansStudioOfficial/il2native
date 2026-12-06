// il2wasm: per-waiter waits (docs/design/SHIFT-3.md 2.4.1). A thread that has to wait sleeps on a word of its own and
// is woken by the one thread that hands it what it waits for, never by a broadcast: Monitor's waiters (System.Threading.
// Monitor, Monitor.Mono.cs) use these in place of Threads.WaitGeneration/WakeAll. Timers and joins keep theirs.

using System.Runtime.CompilerServices;

namespace Il2Wasm.Runtime
{
    public static partial class Rt
    {
        /// <summary>IL2WASM_OLD_MONITOR=1 (at compile time): the threaded build's Monitor is the table under the runtime lock
        /// with a wake of every waiter at each exit and pulse, as before shift 3 (Monitor.Mono.cs).</summary>
        [Intrinsic] internal static extern bool OldMonitor();
        /// <summary>Whether the object a Monitor call is given is one only the calling thread ever reaches (the thread
        /// escape's class Local at this site, Lower/MonitorElision.cs): folded per call site by lowering, so the lock
        /// takes the thread's own table with plain loads and stores.</summary>
        [Intrinsic] internal static extern bool LocalLock(object o);
    }

    public static class Waits
    {
        /// <summary>How long one sleep lasts at most: a thread that sleeps longer passes a safe point between sleeps, so a
        /// snapshot's park (docs/SNAPSHOT.md, Rt.ParkHere) and Threads.ParkAll reach it; 1 ms where the module has state
        /// exports, as the generation waits had, else 100 ms (an idle waiter wakes ten times a second).</summary>
        static long Slice => Rt.StateWanted() ? 1000000L : 100000000L;

        /// <summary>Waits while the word holds expected, at most ns nanoseconds (-1: no limit). True when the word
        /// changed, false when the time is up. safePoint: the thread holds only counted references (Monitor.Wait), so it
        /// is quiescent while it waits; else it keeps its epoch (a lock's wait: Threads.WaitGenerationHolding says why).
        /// A thread that may not block (the engine thread) spins.</summary>
        public static bool Park(ref int word, int expected, long ns, bool safePoint)
        {
            long end = ns < 0 ? long.MaxValue : Engine.MonotonicNs() + ns;
            while (true)
            {
                if (safePoint) Threads.SafePoint(); else Threads.ParkPoint();
                if (Atomic.Load32(ref word) != expected) return true;
                long t = Slice;
                if (ns >= 0)
                {
                    long left = end - Engine.MonotonicNs();
                    if (left <= 0) return false;
                    if (left < t) t = left;
                }
                if (safePoint) Threads.Block(ref word, expected, t); else Threads.BlockHolding(ref word, expected, t);
            }
        }

        /// <summary>Sets the word (the waiter's own) and wakes the one thread that sleeps on it. The word may be freed by
        /// then (its waiter saw the value and went on): a wake of a word nobody sleeps on, or a sleeper of whatever was
        /// put there since, which looks at its own word and sleeps again.</summary>
        public static void Unpark(ref int word, int value)
        {
            Atomic.Store32(ref word, value);
            Atomic.Notify(ref word, 1);
        }

        // ---------------- a waiter's word: 0 waiting, 1 handed its turn, 2 asleep ----------------

        /// <summary>How many times a waiter looks at its word before it sleeps: a hand-over between two threads that each
        /// do a little work (a queue's producer and consumer) then costs no sleep and no wake, which are system calls.</summary>
        public const int SpinLooks = 40000;

        /// <summary>How long a waiter that found no spinner's place sleeps before it looks for one again: 50 us at first,
        /// twice as long each time after, at most 1 ms (eight threads on one lock would otherwise make a sleeper's wake every
        /// 50 us each, system calls).</summary>
        const long SpinnerRetryNs = 50000, SpinnerRetryMaxNs = 1000000;

        /// <summary>The waiters looking at their words now, and how many may at once. A waiter that looks keeps its core
        /// busy: with as many lookers as cores, the thread that holds the lock, or the one just handed it, waits for a
        /// core of its own for a time slice of the system's scheduler, milliseconds (lock4's worst frames). So at most
        /// half the cores look (one at least), and the rest sleep in short slices, looking for a free place between.</summary>
        static int s_spinners, s_maxSpinners;

        static int MaxSpinners
        {
            get
            {
                int m = s_maxSpinners;
                if (m == 0) { m = Engine.ProcessorCount() / 2; if (m < 1) m = 1; s_maxSpinners = m; }
                return m;
            }
        }

        /// <summary>Waits until the word (a waiter's own, 0 at first) is 1, at most ns nanoseconds (-1: no limit): it looks
        /// a while when a spinner's place is free, else (or then) marks the word asleep (2) and sleeps, so the hand-over
        /// wakes it only then (Hand). A sleeper without a place wakes now and then to look for one (SpinnerRetryNs). True when
        /// handed, false when the time is up (the word may say 2 then: anything but 1 is not handed).</summary>
        public static bool AwaitHand(ref int word, long ns, bool safePoint)
        {
            long end = ns < 0 ? long.MaxValue : Engine.MonotonicNs() + ns;
            long retry = SpinnerRetryNs;
            while (true)
            {
                bool spun = false;
                if (Atomic.Load32(ref s_spinners) < MaxSpinners && Atomic.Add32(ref s_spinners, 1) < MaxSpinners)
                {
                    spun = true;
                    bool got = false;
                    for (int i = 0; i < SpinLooks; i++)
                        if (Atomic.Load32(ref word) == 1) { got = true; break; }
                    Atomic.Add32(ref s_spinners, -1);
                    if (got) return true;
                }
                else Atomic.Add32(ref s_spinners, -1);
                int was = Atomic.CompareExchange32(ref word, 0, 2);
                if (was == 1) return true;
                long left = ns < 0 ? -1 : end - Engine.MonotonicNs();
                if (ns >= 0 && left <= 0) return false;
                // (after a full look, a sleep until handed; without a place, a short one, then a look for a place)
                long t = spun ? left : (left < 0 || left > retry ? retry : left);
                if (!spun && retry < SpinnerRetryMaxNs) retry *= 2;
                if (Park(ref word, 2, t, safePoint)) return true;
                if (spun) return false;
                // (back to waiting awake: the hand-over sees 0 and wakes no one, or it has handed it already)
                if (Atomic.CompareExchange32(ref word, 2, 0) == 1) return true;
            }
        }

        /// <summary>Hands the waiter its turn: true when it sleeps and must be woken (Wake, once no lock of the caller's is
        /// held any more).</summary>
        public static bool Hand(ref int word) => Atomic.Exchange32(ref word, 1) == 2;

        public static void Wake(ref int word) => Atomic.Notify(ref word, 1);

        // ---------------- a small lock: 0 free, 1 held, 2 held and some thread sleeps for it ----------------

        /// <summary>Takes a short lock (held for a few loads and stores, never across a wait): a compare-and-swap when it is
        /// free; else it spins a little, then sleeps on the word until the holder lets go.</summary>
        public static void Lock(ref int word)
        {
            if (Atomic.CompareExchange32(ref word, 0, 1) == 0) return;
            for (int i = 0; i < 64; i++)
                if (Atomic.Load32(ref word) == 0 && Atomic.CompareExchange32(ref word, 0, 1) == 0) return;
            while (Atomic.Exchange32(ref word, 2) != 0)
                Threads.BlockHolding(ref word, 2, Slice);
        }

        /// <summary>Lets go of a short lock; wakes one sleeper when there is one.</summary>
        public static void Unlock(ref int word)
        {
            if (Atomic.Exchange32(ref word, 0) == 2) Atomic.Notify(ref word, 1);
        }
    }
}
