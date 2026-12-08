// Functions with the same body and different types are two functions: (int, double) -> void and (int) -> double both
// only throw, and the back end's key of a function (identical bodies are made one, shared bodies take the constants out)
// told the parts of the type apart by '|', which is also the character of f64 (0x7C): the two had one key, and the
// call of one went to the other, an invalid module. The same for (long) -> int and () -> long and the like.
using System;
using System.Runtime.CompilerServices;

static class Program
{
    [MethodImpl(MethodImplOptions.NoInlining)] static void Two(int a, double b) { throw new InvalidOperationException("two"); }
    [MethodImpl(MethodImplOptions.NoInlining)] static double One(int a) { throw new InvalidOperationException("one"); }
    [MethodImpl(MethodImplOptions.NoInlining)] static void Pair(long a, double b) { throw new InvalidOperationException("pair"); }
    [MethodImpl(MethodImplOptions.NoInlining)] static long Single(long a) { throw new InvalidOperationException("single"); }
    [MethodImpl(MethodImplOptions.NoInlining)] static void F32s(float a, double b) { throw new InvalidOperationException("f32s"); }
    [MethodImpl(MethodImplOptions.NoInlining)] static double F32(float a) { throw new InvalidOperationException("f32"); }

    static void Run(Action a)
    {
        try { a(); Console.WriteLine("returned"); } catch (InvalidOperationException e) { Console.WriteLine(e.Message); }
    }

    static void Main()
    {
        Run(() => Two(1, 2.5));
        Run(() => One(1));
        Run(() => Pair(1, 2.5));
        Run(() => Single(1));
        Run(() => F32s(1, 2.5));
        Run(() => F32(1));
        double d = 0;
        try { d = One(2); } catch (InvalidOperationException e) { Console.WriteLine(e.Message + d); }
        try { Two(3, d); } catch (InvalidOperationException e) { Console.WriteLine(e.Message); }
    }
}
