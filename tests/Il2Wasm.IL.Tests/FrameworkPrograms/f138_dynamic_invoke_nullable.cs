// Delegate.DynamicInvoke over Nullable parameters and results: a null or a T's box goes in, a null or a T's box comes out;
// a counted payload (a struct holding a string) keeps its reference.
using System;

struct Named { public string Name; public int N; }

static class Program
{
    static int? Twice(int? x) => x * 2;
    static long? Pick(long? a, long b) => a ?? b;
    static Named? Same(Named? n) => n;

    static void Main()
    {
        Func<int?, int?> twice = Twice;
        Console.WriteLine(twice.DynamicInvoke(21));
        Console.WriteLine(twice.DynamicInvoke(new object[] { null }) == null);
        Func<long?, long, long?> pick = Pick;
        Console.WriteLine(pick.DynamicInvoke(null, 5L));
        Console.WriteLine(pick.DynamicInvoke(9L, 5L));
        Func<Named?, Named?> same = Same;
        var r = (Named?)same.DynamicInvoke(new Named { Name = "alpha", N = 3 });
        Console.WriteLine(r.Value.Name + r.Value.N);
        Console.WriteLine(same.DynamicInvoke(new object[] { null }) == null);
        try { twice.DynamicInvoke("x"); Console.WriteLine("no throw"); } catch (ArgumentException) { Console.WriteLine("ArgumentException"); }
    }
}
