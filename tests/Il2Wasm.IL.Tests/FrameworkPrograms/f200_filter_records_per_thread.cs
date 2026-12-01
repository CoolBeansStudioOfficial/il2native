// Exception filters on several threads: the first pass's records of the tries under way are one stack per thread. A worker
// that throws and catches while the main thread throws into a filtered catch must not see or move the other's records
// (the failure was one in a few hundred: the main thread's filter was not taken and the exception escaped).
using System;
using System.Threading;
using System.Threading.Tasks;

static class Program
{
    static int Once()
    {
        var ran = 0;
        Task.WaitAll(Task.Run(() => Interlocked.Increment(ref ran)), Task.Run(() => Interlocked.Increment(ref ran)));
        try
        {
            Task.Run((Action)(() => throw new InvalidOperationException("inside"))).Wait();
            return 1;
        }
        catch (AggregateException ex) when (ex.InnerException is InvalidOperationException { Message: "inside" })
        {
        }
        return ran == 2 ? 0 : 2;
    }

    static void Main()
    {
        int ok = 0, bad = 0;
        for (int i = 0; i < 1500; i++)
        {
            try { if (Once() == 0) ok++; else bad++; }
            catch (Exception) { bad++; }
        }
        Console.WriteLine("ok " + ok + " bad " + bad);

        // a worker's own filtered catches while the main thread runs its own
        int sum = 0;
        var t = new Thread(() =>
        {
            for (int i = 0; i < 2000; i++)
            {
                try { throw new ArgumentException("w" + i); }
                catch (ArgumentException e) when (e.Message.Length > 0) { Interlocked.Increment(ref sum); }
            }
        });
        t.Start();
        int mine = 0;
        for (int i = 0; i < 2000; i++)
        {
            try { throw new InvalidOperationException("m" + i); }
            catch (InvalidOperationException e) when (e.Message.Length > 0) { mine++; }
        }
        t.Join();
        Console.WriteLine("worker " + sum + " main " + mine);
    }
}
