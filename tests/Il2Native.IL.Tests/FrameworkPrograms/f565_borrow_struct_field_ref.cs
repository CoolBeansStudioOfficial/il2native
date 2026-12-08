// Shift 2 piece 2 (SHIFT-2.md 2.6): a reference read out of a field of a struct that a `ref` argument names (`this` of a
// struct enumerator's MoveNext: `_list._items`), the case main's strict groups borrow only over a stretch with no call,
// store or release. The struct may be overwritten whole, or an array of such structs cleared, through aliases the field's
// key does not name: each such write must end the borrow.
using System;
using System.Runtime.CompilerServices;

sealed class Box { public long V; public Box(long v) { V = v; } }
struct Cursor
{
    public Box Cur; public Box[] Items; public int I;
    [MethodImpl(MethodImplOptions.NoInlining)]
    public long Step(ref Cursor alias, Cursor[] all)
    {
        var t = Cur;
        var items = Items;
        alias = new Cursor { Cur = new Box(-1), Items = new[] { new Box(-2) } };
        Program.Churn(1);
        long s = t.V * 10 + items[0].V;
        var u = Cur;
        Array.Clear(all);
        Program.Churn(2);
        return s * 100 + u.V + (Cur == null ? 7 : 3);
    }
}

static class Program
{
    static Box[] s_keep = new Box[48];
    public static void Churn(int k) { for (int i = 0; i < s_keep.Length; i++) s_keep[i] = new Box(k * 1000 + i); }

    static int Main()
    {
        var all = new Cursor[] { new Cursor { Cur = new Box(4), Items = new[] { new Box(5) } } };
        Console.WriteLine("self " + all[0].Step(ref all[0], all));
        all = new Cursor[] { new Cursor { Cur = new Box(8), Items = new[] { new Box(9) } } };
        var other = new Cursor { Cur = new Box(6), Items = new[] { new Box(7) } };
        Console.WriteLine("other " + all[0].Step(ref other, all) + " " + other.Cur.V);
        Console.WriteLine("keep " + s_keep[47].V);
        return 0;
    }
}
