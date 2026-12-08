// expect: timed out\ntimed out\nUnhandled exception. System.InvalidOperationException: A wait for a pulse that nothing can give: the program has no other thread, no timer and no queued work.\n
// SPEC 5.4: in a module with one thread (no thread, timer or pool work is started, so it is built without threads) a wait
// without a timeout pumps timers and queued work (EventLoop.Wait32); one that nothing left can end (no other thread, no
// timer due, no queued work) would never end, so it is reported (FinalizerThread.WaitNeverEnds) instead of sleeping for
// ever. IL2NATIVE_NO_ENDLESS_WAIT_REPORT=1 waits for ever. Waits with a timeout time out first. (Under .NET the last wait
// never ends; the oracle cannot run it, so the expected text is il2native's report. A module with threads waits for ever,
// as .NET does.)
using System;
using System.Threading;

static class Program
{
    static void Main()
    {
        var c = new ManualResetEventSlim(false);
        Console.WriteLine(c.Wait(5) ? "wrong" : "timed out");
        var s = new SemaphoreSlim(0, 1);
        Console.WriteLine(s.Wait(5) ? "wrong" : "timed out");
        c.Wait();
        Console.WriteLine("wrong: the wait ended");
    }
}
