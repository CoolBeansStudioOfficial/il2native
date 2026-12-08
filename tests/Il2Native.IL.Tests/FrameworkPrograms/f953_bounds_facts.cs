// Bounds facts (Ir/BoundsFacts.cs): an array access needs no bounds check when its index is proven in range, among the
// rules a constant index below the constant length of a newarr. The index equal to the length is out of range and keeps
// its check, which throws.
// IL2NATIVE_BOUNDS_FACTS_BREAK=1 (the rule broken: an index up to the length, the length included) drops the check of
// a[3] on a 3-element array, so nothing throws: the module no longer runs as .NET does.
using System;

static class P
{
    static void Main(string[] args)
    {
        var a = new int[3];
        a[0] = 1 + args.Length; a[2] = 3;
        Console.WriteLine("in " + (a[0] + a[2]));
        try { a[3] = 9; Console.WriteLine("stored"); }
        catch (IndexOutOfRangeException) { Console.WriteLine("store threw"); }
        var b = new long[2];
        try { Console.WriteLine("read " + b[2]); }
        catch (IndexOutOfRangeException) { Console.WriteLine("read threw"); }
    }
}
