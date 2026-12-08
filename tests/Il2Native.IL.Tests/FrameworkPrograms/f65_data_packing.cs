// The data segment travels LZ-packed and is expanded into place by init (IlCompiler.Layout, IL2NATIVE_NO_DATA_PACKING=1
// to keep it plain): literals (repeated and unique), static array data, type names and the first allocations (on the
// memory the packed bytes passed through, which must be zero again) read back as .NET has them.
// IL2NATIVE_DATA_PACKING_BREAK=1 (that memory not zeroed again) leaves packed bytes in the first allocations.
using System;
using System.Collections.Generic;

class Node { public int Value; public Node Next; }

static class Program
{
    static readonly int[] Primes = { 2, 3, 5, 7, 11, 13, 17, 19, 23, 29, 31, 37, 41, 43, 47, 53, 59, 61, 67, 71 };
    static readonly byte[] Bytes = { 0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15, 200, 201, 202, 255 };
    static readonly long[] Longs = { long.MinValue, -1, 0, 1, long.MaxValue, 0x0102030405060708 };

    static void Main()
    {
        // the first objects, on memory the packed bytes passed through: fields start zero
        var big = new long[4096];
        long sum = 0;
        foreach (var x in big) sum += x;
        Console.WriteLine("zeros: " + sum);
        Node head = null;
        for (int i = 0; i < 1000; i++) head = new Node { Value = i, Next = head };
        int n = 0; for (var p = head; p != null; p = p.Next) n += p.Value;
        Console.WriteLine("nodes: " + n);
        Console.WriteLine(string.Join(",", Primes) + " | " + string.Join(",", Bytes) + " | " + string.Join(",", Longs));
        Console.WriteLine("The quick brown fox jumps over the lazy dog. The quick brown fox jumps over the lazy dog!");
        Console.WriteLine("The quick brown fox jumps over the lazy cat. 0123456789 0123456789 0123456789 abcdefghij");
        Console.WriteLine(new Dictionary<string, List<int>>().GetType().FullName);
        Console.WriteLine(typeof(Node).FullName + " " + typeof(Program).Name + " " + typeof(int[]).FullName);
        var e = new InvalidOperationException("message from a literal");
        Console.WriteLine(e.GetType().FullName + ": " + e.Message);
    }
}
