// expect: before\nfin\nUnhandled exception. System.InvalidOperationException: A finalizer would wait for a pulse that nothing can give (the finalizer runs inline, at the release that freed its object).\n
// SPEC 5.4: in a module with one thread a finalizer runs inline, so a wait without a timeout on an event that only the
// interrupted code could set never ends. It is reported as a block on a held lock is (f663, f664): the wait for a
// LowLevelMonitor that ManualResetEventSlim and ReaderWriterLockSlim end in sees no other thread, no timer due and no
// queued work (EventLoop.NothingCanRun) and calls FinalizerThread.WaitNeverEnds. IL2NATIVE_NO_ENDLESS_WAIT_REPORT=1 waits
// for ever. (Under .NET the program waits for ever too; the oracle cannot run it, so the expected text is il2native's
// report.) The waits with a timeout before it time out and go on.
using System;
using System.Runtime.CompilerServices;
using System.Threading;

sealed class Probe
{
    public static readonly ManualResetEventSlim Ev = new(false);
    public static readonly ReaderWriterLockSlim Rw = new();
    ~Probe()
    {
        Console.WriteLine("fin");
        if (Ev.Wait(5) || Rw.TryEnterReadLock(5)) Console.WriteLine("wrong: a timed wait was satisfied");
        Ev.Wait();
        Console.WriteLine("wrong: the wait ended");
    }
}

static class Program
{
    [MethodImpl(MethodImplOptions.NoInlining)] static void Make() { _ = new Probe(); }
    static void Main()
    {
        Probe.Rw.EnterWriteLock();
        Console.WriteLine("before");
        Make();
        GC.Collect();
        GC.WaitForPendingFinalizers();
        Console.WriteLine("after");
    }
}
