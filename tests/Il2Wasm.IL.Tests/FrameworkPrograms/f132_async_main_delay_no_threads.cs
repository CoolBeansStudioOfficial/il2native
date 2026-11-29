// no-threads
// f130 in a build with one thread: the wait in HandleAsyncEntryPoint runs the timers (Task.Delay, a Timer that completes a
// TaskCompletionSource, WhenAll over delays) and ends when they fire.
using System;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;

static class Program
{
    static async Task<int> Main()
    {
        var sw = Stopwatch.StartNew();
        await Task.Delay(50);
        Console.WriteLine("after delay " + (sw.ElapsedMilliseconds >= 40));
        var tcs = new TaskCompletionSource<int>();
        using var timer = new Timer(_ => tcs.SetResult(7), null, 30, Timeout.Infinite);
        Console.WriteLine("timer result " + await tcs.Task);
        await Task.WhenAll(Task.Delay(20), Task.Delay(40));
        Console.WriteLine("all done");
        return 0;
    }
}
