// Array.CreateInstance of pointer element types the program names but never makes an array of otherwise (int*, void*): the arrays
// are made, their length is right and GetValue/SetValue refuse them (NotSupportedException), as in .NET. NativeAOT roots the array
// type of each typeof(T) that reaches Array.CreateInstance (its dataflow for the intrinsic), as the compiler does here.
using System;

static unsafe class Program
{
    static void Main()
    {
        var pointers = Array.CreateInstance(typeof(int*), 2);
        Console.WriteLine(pointers is int*[]);
        Console.WriteLine(pointers.Length);
        try { pointers.GetValue(0); Console.WriteLine("no throw"); } catch (NotSupportedException) { Console.WriteLine("NotSupported"); }
        var voidPointers = Array.CreateInstance(typeof(void*), 3);
        Console.WriteLine(voidPointers.Length);
        Console.WriteLine(voidPointers.GetType());
        try { Array.CreateInstance(typeof(Span<int>), 1); Console.WriteLine("no throw"); } catch (NotSupportedException) { Console.WriteLine("span NotSupported"); }
        try { Array.CreateInstance(typeof(void), 1); Console.WriteLine("no throw"); } catch (NotSupportedException) { Console.WriteLine("void NotSupported"); }
    }
}
