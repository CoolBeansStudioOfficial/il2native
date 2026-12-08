// Empty finally blocks (Ir/Importer.cs): a finally that only calls a struct's Dispose whose body is `ret` (foreach over
// a List's struct enumerator) does nothing on either pass of an exception, so its region goes. A Dispose that does
// something keeps its finally.
// IL2NATIVE_EMPTY_FINALLY_BREAK=1 (the rule broken: any Dispose's finally goes) drops the resource's Dispose: the module
// no longer runs as .NET does.
using System;
using System.Collections.Generic;

struct Res : IDisposable
{
    public string Name;
    public void Dispose() => Console.WriteLine("disposed " + Name);
}

static class P
{
    static void Main(string[] args)
    {
        using (var r = new Res { Name = "a" + args.Length }) Console.WriteLine("using " + r.Name);
        int sum = 0;
        foreach (var x in new List<int> { 1, 2, 3 }) sum += x;
        Console.WriteLine("sum " + sum);
        try
        {
            using var t = new Res { Name = "b" };
            if (args.Length == 0) throw new InvalidOperationException("boom");
        }
        catch (InvalidOperationException e) { Console.WriteLine("caught " + e.Message); }
    }
}
