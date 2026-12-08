// GC.GetGeneration's answer, for a program that asks for it (Rt.GenTrack is folded to true only then: Constants.Generations, set when a
// program assembly refers to GC.GetGeneration; every other program compiles to the code it always had).
//
// .NET's generation of an object is a fact of its heap: new objects are generation 0, a collection of generation g moves the survivors of
// generation g up one. Nothing moves here, so the generation is told from when the object was made: an open-addressing table keeps the
// collection count at each object's allocation (address -> count), written by the allocator and dropped when the object is freed. Then,
// with n collections since (every collection counts in generation 0's count): none is generation 0; the first collection after the
// allocation makes it 1; a collection of generation 1 or 2 after that first one makes it 2 (GC.cs keeps the index of the last).
using System.Threading;

namespace Il2Native.Runtime
{
    public static partial class Rt
    {
        /// <summary>Whether the allocator records when each object is made (the program asks GC.GetGeneration).</summary>
        [Intrinsic] public static extern bool GenTrack();

        // the table: capacity (a power of two), entries in use, the memory (key, value pairs); and a lock for threads
        // (in a class of their own: a program that does not ask has none of these laid out)
        static class GenState { public static int Cap, Used, Mem, Lock, Busy; }
        // (set while the allocator stamps what it just allocated: the stamping itself allocates nothing here, but the flag keeps a
        // re-entrant call from stamping twice)

        // The table is re-entered on one thread: growing it allocates (GenGrow's Alloc), and an allocation can make an object
        // (the heap's growth reserves its OutOfMemoryException, ThrowHelpers.ReserveOutOfMemory), which is stamped here
        // too. So the lock is the thread's (its id + 1): the thread that holds it goes on (taken 0), another waits; and the
        // table's state is whole at each allocation (GenGrow).
        static int GenLock()
        {
            if (!ShareCheck() && SingleThreaded()) return 0;
            int me = ThreadId() + 1;
            if (Atomic.Load32(ref GenState.Lock) == me) return 0;
            while (Atomic.CompareExchange32(ref GenState.Lock, 0, me) != 0) { }
            return 1;
        }
        static void GenUnlock(int taken) { if (taken != 0) Atomic.Store32(ref GenState.Lock, 0); }

        static int GenSlot(int addr, int cap) => (int)((uint)(addr >> 3) * 2654435761u) & (cap - 1);

        /// <summary>The collections made so far, as GC.CollectionCount(0) counts them.</summary>
        public static int GenCollections() => System.GC.CollectionsSoFar;

        /// <summary>Records that the object at addr was made when the collection count was `stamp`.</summary>
        public static void GenStamp(int addr, int stamp)
        {
            int taken = GenLock();
            // (a loop: an object made while the table grew may have grown it again, or filled it)
            while (GenState.Cap == 0 || GenState.Used * 2 >= GenState.Cap) GenGrow();
            int i = GenSlot(addr, GenState.Cap);
            while (true)
            {
                int k = Mem.LoadI32(GenState.Mem + 8 * i);
                if (k == 0) { Mem.StoreI32(GenState.Mem + 8 * i, addr); GenState.Used++; break; }
                if (k == addr) break;
                i = (i + 1) & (GenState.Cap - 1);
            }
            Mem.StoreI32(GenState.Mem + 8 * i + 4, stamp);
            GenUnlock(taken);
        }

        // (the table doubles; deleted keys are the tombstone -1, which a rehash drops. Each allocation here can stamp an
        // object (GenLock): when the new block's Alloc grew the table under it, that table is the one kept; the old block is
        // freed only once the new one is the table, so a stamp made by that free goes into the new one)
        static void GenGrow()
        {
            int oldCap = GenState.Cap, oldMem = GenState.Mem, live = 0;
            for (int j = 0; j < oldCap; j++) { int k = Mem.LoadI32(oldMem + 8 * j); if (k != 0 && k != -1) live++; }
            int cap = oldCap == 0 ? 256 : (live * 4 >= oldCap ? oldCap * 2 : oldCap);
            int mem = Alloc(cap * 8);
            if (GenState.Mem != oldMem) { Free(mem, cap * 8); return; }
            Mem.Fill(mem, 0, cap * 8);
            int used = 0;
            for (int j = 0; j < oldCap; j++)
            {
                int k = Mem.LoadI32(oldMem + 8 * j);
                if (k == 0 || k == -1) continue;
                int i = GenSlot(k, cap);
                while (Mem.LoadI32(mem + 8 * i) != 0) i = (i + 1) & (cap - 1);
                Mem.StoreI32(mem + 8 * i, k);
                Mem.StoreI32(mem + 8 * i + 4, Mem.LoadI32(oldMem + 8 * j + 4));
                used++;
            }
            GenState.Mem = mem; GenState.Cap = cap; GenState.Used = used;
            if (oldMem != 0) Free(oldMem, oldCap * 8);
        }

        /// <summary>The object at addr is gone: its entry is dropped (a tombstone: the probe sequences of others stay whole).</summary>
        public static void GenForget(int addr)
        {
            if (GenState.Cap == 0) return;
            int taken = GenLock();
            int i = GenSlot(addr, GenState.Cap);
            while (true)
            {
                int k = Mem.LoadI32(GenState.Mem + 8 * i);
                if (k == 0) break;
                if (k == addr) { Mem.StoreI32(GenState.Mem + 8 * i, -1); break; }
                i = (i + 1) & (GenState.Cap - 1);
            }
            GenUnlock(taken);
        }

        /// <summary>The collection count recorded for the object at addr, or -1 when none is.</summary>
        public static int GenStampOf(int addr)
        {
            if (GenState.Cap == 0) return -1;
            int taken = GenLock();
            int r = -1;
            int i = GenSlot(addr, GenState.Cap);
            while (true)
            {
                int k = Mem.LoadI32(GenState.Mem + 8 * i);
                if (k == 0) break;
                if (k == addr) { r = Mem.LoadI32(GenState.Mem + 8 * i + 4); break; }
                i = (i + 1) & (GenState.Cap - 1);
            }
            GenUnlock(taken);
            return r;
        }
    }
}
