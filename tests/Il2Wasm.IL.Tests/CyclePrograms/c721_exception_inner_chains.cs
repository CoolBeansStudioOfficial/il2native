// live: 0
// Holder keys (docs/design/SHIFT-5.md 2.3): Exception._innerException of a library exception holds only what it was given. A program
// exception type whose objects are on a cycle with the work that threw them (Failure.Owner -> Job -> Failure), wrapped in library
// exceptions kept by a log that lives on, and library exceptions wrapping only library exceptions: each wrapped chain is kept as long as
// the log keeps it, every job and failure the log does not keep is freed, and the messages and inner chains read back as .NET's.
using System;
using System.Collections.Generic;

class Tracked
{
    public static int Live;
    public Tracked() { System.Threading.Interlocked.Increment(ref Live); }
    ~Tracked() { System.Threading.Interlocked.Decrement(ref Live); }
}

sealed class Job : Tracked
{
    public string Name;
    public Failure LastFailure;
    public List<Job> Deps = new();
    public Job(string name) { Name = name; }
}

sealed class Failure : Exception
{
    public Job Owner;
    public Failure(Job owner, string message) : base(message) { Owner = owner; }
}

sealed class Log
{
    public List<Exception> Kept = new();
}

static class P
{
    static void Collect() { for (int i = 0; i < 3; i++) { GC.Collect(); GC.WaitForPendingFinalizers(); } }

    static void Work(Log log, int round)
    {
        var jobs = new List<Job>();
        for (int i = 0; i < 8; i++)
        {
            var j = new Job("j" + round + "." + i);
            if (i > 0) { j.Deps.Add(jobs[i - 1]); jobs[i - 1].Deps.Add(j); }
            jobs.Add(j);
        }
        foreach (var j in jobs)
        {
            try { throw new Failure(j, "failed " + j.Name); }
            catch (Failure f)
            {
                j.LastFailure = f;
                // (library exceptions given only library exceptions: what the log keeps for good)
                var lib = new InvalidOperationException("wrapped " + j.Name, new ArgumentException("arg of " + j.Name));
                log.Kept.Add(new AggregateException("all of " + j.Name, lib));
                // (and one in four kept with the program's failure inside: that job and its chain stay as long as the log does)
                if (j.Name.EndsWith("3")) log.Kept.Add(new InvalidOperationException("kept " + j.Name, f));
            }
        }
    }

    static void Run()
    {
        var log = new Log();
        for (int r = 0; r < 3; r++)
        {
            Work(log, r);
            Collect();
            Console.WriteLine($"round {r}: kept {log.Kept.Count}, live {Tracked.Live}");
        }
        foreach (var e in log.Kept)
        {
            var inner = e.InnerException;
            string chain = e.Message;
            for (var x = inner; x != null; x = x.InnerException) chain += " <- " + x.GetType().Name + ": " + x.Message;
            if (inner is Failure f) chain += " (owner " + f.Owner.Name + ", deps " + f.Owner.Deps.Count + ")";
            if (e is AggregateException ae) chain += " [" + ae.InnerExceptions.Count + "]";
            Console.WriteLine(chain);
        }
        log.Kept.Clear();
        Collect();
        Console.WriteLine("after clear: live " + Tracked.Live);
    }

    static void Main()
    {
        Run();
        Collect();
        Console.WriteLine("live " + Tracked.Live);
    }
}
