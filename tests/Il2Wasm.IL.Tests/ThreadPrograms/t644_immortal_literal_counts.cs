// live: 0
// Shift 3, the immortal-literal count rule (Memory/Threads.cs, ThreadEscape.ImmortalToken): a string literal is one object
// every thread reaches (count -1, immortal), so its counts may be plain: the plain paths leave a word <= -1 alone. Four
// threads churn it through a counted loop, and through the same variables a string built at run time that all of them reach
// (s_built, kept atomic: its token is shared and not a literal) and one interned with string.Intern (the literal's object
// in .NET, its text being a literal's; il2wasm's Intern gives its argument, reported to the lead). The sums do not depend on the interleaving.
using System;
using System.Collections.Generic;
using System.Threading;

static class Program
{
    static string s_built = "";
    static string s_interned = "";

    static string Pick(int i) => (i & 3) switch { 0 => "alpha-literal", 1 => s_built, 2 => s_interned, _ => "beta-literal" };

    static long Churn(int seed)
    {
        long sum = 0;
        var keep = new List<string>();
        string only = "gamma-literal";
        for (int i = 0; i < 20000; i++)
        {
            string s = Pick(i + seed);
            keep.Add(s);
            if (keep.Count > 16) keep.RemoveAt(0);
            string t = (i & 1) == 0 ? only : "delta-literal";
            sum += s.Length + t.Length + keep[keep.Count / 2].Length;
        }
        return sum + keep.Count;
    }

    static void Main()
    {
        s_built = string.Concat("built-", Environment.ProcessorCount > 0 ? "at-run" : "never", "-time");
        s_interned = string.Intern(string.Concat("alpha-", "literal"));
        var results = new long[4];
        var threads = new Thread[4];
        for (int w = 0; w < threads.Length; w++)
        {
            int me = w;
            threads[w] = new Thread(() => results[me] = Churn(me));
            threads[w].Start();
        }
        foreach (var t in threads) t.Join();
        Console.WriteLine("interned " + s_interned + " built " + s_built);
        Console.WriteLine("sums " + string.Join(" ", results));
    }
}
