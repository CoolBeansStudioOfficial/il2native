// Proof 2 (SPEC 16): a project with a real NuGet package (System.Collections.Immutable). The output must be .NET's
// (tools/packages.mjs runs both). The Newtonsoft.Json probe is JsonProbe (opt-in: its compile is past 8 GB today).
using System;
using System.Collections.Immutable;
using System.Linq;

static class Program
{
    static void Main()
    {
        var list = ImmutableList.Create(5, 3, 9).Add(1).Sort();
        Console.WriteLine(string.Join(" ", list));
        var dict = ImmutableDictionary<string, int>.Empty.Add("b", 2).Add("a", 1);
        Console.WriteLine(string.Join(" ", dict.OrderBy(kv => kv.Key).Select(kv => kv.Key + "=" + kv.Value)));
        var arr = ImmutableArray.CreateRange(new[] { 4, 2, 8 }).Add(6);
        Console.WriteLine($"{arr.Length} {arr.Max()} {string.Join(",", arr.Sort())}");
        var set = ImmutableHashSet.Create("x", "y").Add("z").Remove("x");
        Console.WriteLine(string.Join("", set.OrderBy(s => s)));
        var sorted = ImmutableSortedDictionary<int, string>.Empty.Add(3, "c").Add(1, "a").SetItem(3, "C");
        Console.WriteLine(string.Join(" ", sorted.Select(kv => $"{kv.Key}{kv.Value}")));
    }
}
