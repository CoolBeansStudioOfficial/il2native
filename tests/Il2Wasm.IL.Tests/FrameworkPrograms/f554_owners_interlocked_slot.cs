// Shift 2's uniqueness (2.3 rule 4): Interlocked.Exchange and CompareExchange store a reference through the slot's address;
// a value that is also in another field becomes Shared there, and the value read back is the one stored.
// owners: shared Box.Current, Box.Last
using System;
using System.Threading;

sealed class Value { public int N; public Value(int n) { N = n; } }
sealed class Box { public Value? Current; public Value? Last; }

static class Program
{
    static void Main()
    {
        var box = new Box();
        int total = 0;
        for (int i = 0; i < 5; i++)
        {
            var v = new Value(i + 1);
            box.Last = v;
            var old = Interlocked.Exchange(ref box.Current, v);
            if (old != null) total += old.N;
        }
        box.Last!.N = 50;
        Interlocked.CompareExchange(ref box.Current, new Value(9), null);
        Console.WriteLine(total + " " + box.Current!.N + " " + (ReferenceEquals(box.Current, box.Last) ? "same" : "different"));
    }
}
