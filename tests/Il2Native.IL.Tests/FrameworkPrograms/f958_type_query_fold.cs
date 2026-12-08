// Type queries folded at import (Ir/Importer.cs): RuntimeHelpers.IsReferenceOrContainsReferences<T>() of a type argument
// the instantiation fixes folds to lowering's value, so the branch it guards is not imported. MemoryMarshal.AsBytes and
// Cast refuse a T with references by such a test; for int it passes.
// IL2NATIVE_TYPE_QUERY_FOLD_BREAK=1 (the rule broken: the opposite value) makes them refuse int and accept string:
// the module no longer runs as .NET does.
using System;
using System.Runtime.InteropServices;

struct Holder { public string S; }

static class P
{
    static void Main(string[] args)
    {
        Span<int> ints = [1, 2 + args.Length, 3];
        Console.WriteLine("bytes " + MemoryMarshal.AsBytes(ints).Length + " " + MemoryMarshal.Cast<int, short>(ints).Length);
        try { Console.WriteLine("strings " + MemoryMarshal.AsBytes(new Holder[2].AsSpan()).Length); }
        catch (ArgumentException) { Console.WriteLine("strings refused"); }
        Console.WriteLine("refs " + System.Runtime.CompilerServices.RuntimeHelpers.IsReferenceOrContainsReferences<string>() + " "
            + System.Runtime.CompilerServices.RuntimeHelpers.IsReferenceOrContainsReferences<int>());
    }
}
