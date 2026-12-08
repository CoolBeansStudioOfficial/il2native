// live: 0
// The negatives of one-operation borrows (Plan.cs Kinds' Next borrows): a Borrow<object> whose use is not one intrinsic right after it keeps
// its count. The runtime's own shapes reached here: two borrows passed to object.Equals (a call with a result, not an
// intrinsic: ValueType.Equals over a struct's reference fields), a borrow kept in a local and used by a virtual call
// after a test (ValueType.GetHashCode), and a borrow returned (an enum's name, EnumFormat.NameAt). Checked builds
// assert at lowering that only Next borrows go without their count. The output is .NET's; every object is freed.
using System;
using System.Collections.Generic;

enum Color { Red = 1, Green = 2, Blue = 4 }
sealed class Key { public int K; public override bool Equals(object? o) => o is Key k && k.K == K; public override int GetHashCode() => K * 31; }
struct Pair { public Key A; public string B; public int N; }

static class Program
{
    static void Main()
    {
        var set = new HashSet<Pair>();
        int eq = 0;
        for (int i = 0; i < 40; i++)
        {
            var p = new Pair { A = new Key { K = i % 7 }, B = "s" + (i % 5), N = i % 3 };
            var q = new Pair { A = new Key { K = i % 7 }, B = "s" + (i % 5), N = i % 3 };
            if (p.Equals(q)) eq++;
            if (p.Equals((object)new Pair { A = new Key { K = 99 }, B = p.B, N = p.N })) eq += 100;
            set.Add(p);
        }
        Console.WriteLine($"equal {eq}, distinct {set.Count}");
        var names = "";
        foreach (var c in new[] { Color.Red, Color.Blue, Color.Green, Color.Red | Color.Blue, (Color)8 }) names += c.ToString() + ";";
        Console.WriteLine(names);
    }
}
