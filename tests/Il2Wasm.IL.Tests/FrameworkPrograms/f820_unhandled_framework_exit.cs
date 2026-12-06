// oracle: process
// An exception a framework call throws that nothing catches: .NET writes what came before, then its report ("Unhandled
// exception. Type: message" and the stack, on stderr) and the process ends with .NET's exit code (SIGABRT's, 134, off
// Windows), the end-of-run reports of the host made first (the heap report's walk, which once trapped here).
using System;
using System.Collections.Generic;

class Program
{
    static readonly List<string> s_seen = new();

    static int Parse(string s)
    {
        s_seen.Add(s);
        return int.Parse(s);
    }

    static void Main()
    {
        var parts = new Dictionary<string, int>();
        foreach (var s in new[] { "1", "22", "333" }) parts[s] = Parse(s);
        Console.WriteLine($"parsed {parts.Count}: {string.Join(",", parts.Values)}");
        var big = new byte[100_000];
        big[99_999] = 7;
        Console.WriteLine(big[99_999]);
        Console.Out.Flush();
        Parse("x");
        Console.WriteLine("not reached");
    }
}
