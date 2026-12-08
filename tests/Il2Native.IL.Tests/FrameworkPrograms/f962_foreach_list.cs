// foreach over a List<T> (Ir/ForeachList.cs): the enumerator is taken apart into the loop's own tests, and the first is
// the version check MoveNext makes: a list changed during the loop throws InvalidOperationException at the next step.
// IL2NATIVE_FOREACH_LIST_BREAK=1 (the rule broken: the check compares the version with itself) lets the loop go on over
// the changed list: the module no longer runs as .NET does.
using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;

static class P
{
    [MethodImpl(MethodImplOptions.NoInlining)]
    static int Sum(List<int> l)
    {
        int sum = 0;
        foreach (var x in l) sum += x;
        return sum;
    }

    // (one foreach a method: two in one method share the enumerator's local, which the rewrite does not take)
    [MethodImpl(MethodImplOptions.NoInlining)]
    static void Walk(List<int> l, List<int> seen, int drop)
    {
        foreach (var x in l)
        {
            seen.Add(x);
            if (x == drop) l.Remove(x);
        }
    }

    static void Main(string[] args)
    {
        var l = new List<int> { 1, 2, 3, 4, 5 };
        Console.WriteLine("sum " + Sum(l));
        var seen = new List<int>();
        try { Walk(l, seen, 2 + args.Length); Console.WriteLine("no throw"); }
        catch (InvalidOperationException) { Console.WriteLine("modified"); }
        Console.WriteLine("seen " + string.Join(",", seen) + " left " + l.Count);
    }
}
