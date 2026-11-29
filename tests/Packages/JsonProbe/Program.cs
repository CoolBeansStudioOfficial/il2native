// Proof 2 (SPEC 13): a project with real NuGet packages (Newtonsoft.Json, System.Collections.Immutable). The output
// must be .NET's (tools/packages.mjs runs both).
using System;
using System.Collections.Immutable;
using System.Linq;
using Newtonsoft.Json;

public sealed class Order
{
    public int Id { get; set; }
    public string Customer { get; set; }
    public decimal Total { get; set; }
    public string[] Items { get; set; }
}

static class Program
{
    static void Main()
    {
        var order = new Order { Id = 7, Customer = "Ada", Total = 12.50m, Items = ["tea", "cake"] };
        var json = JsonConvert.SerializeObject(order);
        Console.WriteLine(json);
        var back = JsonConvert.DeserializeObject<Order>(json);
        Console.WriteLine($"{back.Customer} {back.Total} {back.Items.Length}");
        var list = ImmutableList.Create(5, 3, 9).Add(1).Sort();
        Console.WriteLine(string.Join(" ", list));
        var dict = ImmutableDictionary<string, int>.Empty.Add("b", 2).Add("a", 1);
        Console.WriteLine(string.Join(" ", dict.OrderBy(kv => kv.Key).Select(kv => kv.Key + "=" + kv.Value)));
    }
}
