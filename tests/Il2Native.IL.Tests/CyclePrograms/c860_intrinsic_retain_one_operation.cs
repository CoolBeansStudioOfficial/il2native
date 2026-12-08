// live: 0
// B10 (Plan.cs Kinds' Next borrows): the runtime's Retain(Borrow<object>(p)) and Release(Borrow<object>(p)) are one
// count operation each, the borrow held across the one intrinsic that uses it, not a retain, the operation and a
// release. The paths through them: Interlocked.Exchange and CompareExchange of objects (the result's count, taken from
// the slot's object), and functions that return a span into an object they made or were handed (Rt.ReturnKeepers.Hold
// and HoldFrom: the keeper's count). Every object is freed (the leak check) and the output is .NET's;
// IL2NATIVE_NO_ONE_OP_BORROWS=1 gives the same output with the three operations.
using System;
using System.Threading;

sealed class Item { public int Id; public Item(int id) { Id = id; } }
sealed class Cell { public object? Slot; }
sealed class Arr { public int[] Data = new int[8]; }

static class Program
{
    static object? s_slot;

    static Span<int> Fresh(int n) { var a = new int[n]; for (int i = 0; i < n; i++) a[i] = i * 3; return a; }
    static Span<int> Of(Arr a) => a.Data.AsSpan(2, 4);
    static Span<int> OfNew(int k) { var a = new Arr(); a.Data[3] = k; return a.Data; }

    static void Main()
    {
        var c = new Cell();
        long sum = 0;
        for (int i = 0; i < 50; i++)
        {
            var old = Interlocked.Exchange(ref c.Slot, new Item(i));
            if (old is Item it) sum += it.Id;
            var was = Interlocked.CompareExchange(ref c.Slot, new Item(i + 1000), i % 2 == 0 ? c.Slot : null);
            if (was is Item w) sum += w.Id;
            var st = Interlocked.Exchange(ref s_slot, new Item(-i));
            if (st is Item s) sum += s.Id;
        }
        Console.WriteLine($"exchanges: {sum}");
        c.Slot = null;
        s_slot = null;

        long spans = 0;
        var keep = new Arr();
        for (int i = 0; i < 40; i++)
        {
            var f = Fresh(4 + i % 5);
            foreach (var x in f) spans += x;
            keep.Data[3] = i;
            var o = Of(keep);
            spans += o[1] * 7;
            var n = OfNew(i);
            spans += n[3] + n.Length;
        }
        Console.WriteLine($"spans: {spans}");
        keep = null;
        c = null;
    }
}
