// live: 1
// Delegates over static methods (no target: the pseudo-type (D, none), docs/design/SHIFT-5.md 2.2a) beside delegates of the same
// type over instance methods and lambdas that capture: a Table keeps a Func<Item, int> per column, some static, some over a
// long-lived Rules object, and short-lived Items make their own Func<Item, int> over themselves (an Item points at its group).
using System;
using System.Collections.Generic;

class Tracked
{
    public static int Live;
    public Tracked() { Live++; }
    ~Tracked() { Live--; }
}

sealed class Rules { public int Bonus = 3; public int Score(Item i) => i.Value * Bonus; }

sealed class Group : Tracked { public readonly List<Item> Items = new(); public Func<Item, int>? Pick; }

sealed class Item : Tracked
{
    public readonly int Value;
    public Group? Owner;
    public Func<Item, int>? Self;
    public Item(int v) { Value = v; Self = other => other.Value + Value; }
}

sealed class Table
{
    public readonly List<Func<Item, int>> Columns = new();
    public static int Plain(Item i) => i.Value;
    public static int Twice(Item i) => i.Value * 2;
}

static class Program
{
    static void Main()
    {
        var rules = new Rules();
        var table = new Table();
        table.Columns.Add(Table.Plain);
        table.Columns.Add(Table.Twice);
        table.Columns.Add(rules.Score);
        table.Columns.Add(static i => i.Value - 1);
        long total = 0;
        for (int r = 0; r < 30; r++)
        {
            var groups = new List<Group>();
            for (int g = 0; g < 4; g++)
            {
                var grp = new Group();
                for (int k = 0; k < 5; k++) { var it = new Item(r + g + k) { Owner = grp }; grp.Items.Add(it); }
                grp.Pick = grp.Items[0].Self;
                groups.Add(grp);
            }
            foreach (var grp in groups)
                foreach (var it in grp.Items)
                {
                    foreach (var col in table.Columns) total += col(it);
                    total += grp.Pick!(it) + it.Self!(it);
                }
            if (r % 10 == 9)
            {
                groups.Clear();
                for (int i = 0; i < 3; i++) { GC.Collect(); GC.WaitForPendingFinalizers(); }
                Console.WriteLine(r + ": " + Tracked.Live + " live");
            }
        }
        Console.WriteLine(total);
        Console.WriteLine(table.Columns[0].Target == null ? "static" : "bound");
        Console.WriteLine(table.Columns[2].Target == rules ? "rules" : "other");
    }
}
