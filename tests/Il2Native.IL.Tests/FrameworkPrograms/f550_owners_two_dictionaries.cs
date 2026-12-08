// Shift 2's uniqueness (docs/design/SHIFT-2.md 2.3): one object stored as a value in two dictionaries is in two heap slots,
// so the entries' value slot is Shared; a write through one dictionary's value is seen through the other's. A dictionary
// a holder made itself and stores once is Unique in its field.
// owners: shared Entry.value
// owners: unique Holder.Prices
using System;
using System.Collections.Generic;

sealed class Price { public int Cents; public Price(int c) { Cents = c; } }
sealed class Holder { public Dictionary<string, Price> Prices = new(); }

static class Program
{
    static void Main()
    {
        var byName = new Dictionary<string, Price>();
        var byCode = new Dictionary<int, Price>();
        var h = new Holder();
        for (int i = 0; i < 5; i++)
        {
            var p = new Price(100 * i + 7);
            byName["item" + i] = p;
            byCode[i] = p;
            h.Prices["item" + i] = new Price(i);
        }
        byName["item3"].Cents += 1000;
        byCode[4].Cents *= 2;
        int sum = 0;
        foreach (var kv in byCode) sum += kv.Value.Cents;
        Console.WriteLine(byCode[3].Cents + " " + byName["item4"].Cents + " " + sum);
        int hs = 0;
        foreach (var kv in h.Prices) hs += kv.Value.Cents;
        Console.WriteLine(hs);
    }
}
