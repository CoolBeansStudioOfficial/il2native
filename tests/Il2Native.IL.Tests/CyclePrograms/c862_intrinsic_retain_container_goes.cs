// live: 0
// The caller guarantee of one-operation borrows (Plan.cs Kinds' Next borrows): Retain(Borrow<object>(was)) holds the slot's object across the
// one Retain without a count of its own. The container of the slot can go right after: here it is the last thing that
// holds the object (a cell made for the call and dropped at its return, a cell held only by the object it holds, a span
// whose array only the returning function's object kept), and the object must outlive it by the result's count alone.
// No operation runs between the borrow and its Retain (Verify's check 3), and Retain releases nothing. The output is
// .NET's and every object is freed (the leak check), the cycles through the cells included.
using System;
using System.Threading;

sealed class Item { public int Id; public Cell? Back; public byte[] Pad = new byte[24]; public Item(int id) { Id = id; } }
sealed class Cell { public object? Slot; public int Tag; }
sealed class Owner { public int[] Data; public Owner(int n) { Data = new int[n]; for (int i = 0; i < n; i++) Data[i] = n * 10 + i; } }

static class Program
{
    // (the cell is the call's own: its last count goes at the return, after the exchange took the result's)
    static object? TakeFrom(Cell c) => Interlocked.Exchange(ref c.Slot, null);
    static object? SwapIn(Cell c, object v) => Interlocked.CompareExchange(ref c.Slot, v, c.Slot);
    static Cell Fresh(int id) { var c = new Cell { Tag = id }; var it = new Item(id) { Back = c }; c.Slot = it; return c; }
    // (the span's array is held only by the Owner made here, which goes at the return: the keeper holds it)
    static Span<int> Data(int n) => new Owner(n).Data;

    static void Main()
    {
        long sum = 0;
        for (int i = 0; i < 30; i++)
        {
            var got = (Item)TakeFrom(Fresh(i))!;
            // (the cell is now held only by got.Back: a cycle no more, the slot cleared)
            sum += got.Id * 3 + got.Back!.Tag + (got.Back.Slot == null ? 1 : 0);
            var c = Fresh(100 + i);
            var prev = (Item)SwapIn(c, new Item(-i))!;
            c = null;
            // (prev's cell holds only the new item now; prev holds the cell)
            sum += prev.Id + ((Item)prev.Back!.Slot!).Id;
            var d = Data(3 + i % 4);
            for (int k = 0; k < d.Length; k++) sum += d[k];
        }
        Console.WriteLine(sum);
    }
}
