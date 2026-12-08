// live: 1
// Lambdas of every kind in one delegate type (docs/design/SHIFT-5.md 2.2a): a long-lived Registry keeps Func<string, int> by name:
// a static lambda (its target is the compiler's singleton), a closure over locals (a display class), one over the registry itself.
// Each request makes closures of the same type over its own state and the request (a display class that points at the request,
// which holds the closure: a cycle), registered for a while and unregistered. Requests are freed each round.
using System;
using System.Collections.Generic;

class Tracked
{
    public static int Live;
    public Tracked() { Live++; }
    ~Tracked() { Live--; }
}

sealed class Registry
{
    public readonly Dictionary<string, Func<string, int>> ByName = new();
    public int Calls;
    public Registry()
    {
        int seed = 7;
        ByName["len"] = static s => s.Length;
        ByName["seed"] = s => s.Length + seed;
        ByName["calls"] = s => ++Calls;
    }
}

sealed class Request : Tracked
{
    public readonly string Path;
    public Func<string, int>? Handler;
    public Request(string path) { Path = path; }
}

static class Program
{
    static int Serve(Registry reg, int r)
    {
        var reqs = new List<Request>();
        for (int i = 0; i < 8; i++)
        {
            var req = new Request("/p/" + r + "/" + i);
            int extra = i * 3;
            req.Handler = s => s.Length + req.Path.Length + extra;
            reg.ByName["req" + i] = req.Handler;
            reqs.Add(req);
        }
        int sum = 0;
        foreach (var kv in reg.ByName) sum += kv.Value(kv.Key);
        for (int i = 0; i < 8; i++) reg.ByName.Remove("req" + i);
        foreach (var req in reqs) sum += req.Handler!(req.Path);
        return sum;
    }

    static void Main()
    {
        var reg = new Registry();
        long total = 0;
        for (int r = 0; r < 30; r++)
        {
            total += Serve(reg, r);
            if (r % 10 == 9)
            {
                for (int i = 0; i < 3; i++) { GC.Collect(); GC.WaitForPendingFinalizers(); }
                Console.WriteLine(r + ": " + Tracked.Live + " live, " + reg.ByName.Count + " names");
            }
        }
        Console.WriteLine(total + " " + reg.Calls);
    }
}
