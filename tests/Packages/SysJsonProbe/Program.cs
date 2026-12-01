using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

public enum Kind { Small, Big, Huge }

public class Item
{
    public string Name { get; set; }
    public int Count { get; set; }
    public double Price { get; set; }
    public Kind Kind { get; set; }
    public DateTime When { get; set; }
    public int? Maybe { get; set; }
    public List<string> Tags { get; set; }
    [JsonPropertyName("renamed")] public string Other { get; set; }
    [JsonIgnore] public string Hidden { get; set; }
}

public record Order(int Id, List<Item> Items, Dictionary<string, int> Extra, Item[] Arr);

public class Money { public decimal Amount { get; set; } public string Cur { get; set; } }

public class MoneyConverter : JsonConverter<Money>
{
    public override Money Read(ref Utf8JsonReader r, Type t, JsonSerializerOptions o)
    {
        var s = r.GetString().Split(' ');
        return new Money { Amount = decimal.Parse(s[0], System.Globalization.CultureInfo.InvariantCulture), Cur = s[1] };
    }
    public override void Write(Utf8JsonWriter w, Money v, JsonSerializerOptions o) => w.WriteStringValue(v.Amount.ToString(System.Globalization.CultureInfo.InvariantCulture) + " " + v.Cur);
}

public class Wallet { [JsonConverter(typeof(MoneyConverter))] public Money Balance { get; set; } public Dictionary<Kind, double> ByKind { get; set; } }

[JsonSourceGenerationOptions(WriteIndented = false, PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(Order))]
[JsonSerializable(typeof(Item))]
[JsonSerializable(typeof(Wallet))]
[JsonSerializable(typeof(List<int>))]
[JsonSerializable(typeof(Dictionary<string, List<double>>))]
internal partial class Ctx : JsonSerializerContext { }

[JsonSourceGenerationOptions(WriteIndented = true)]
[JsonSerializable(typeof(Item))]
internal partial class IndentCtx : JsonSerializerContext { }

static class Program
{
    static void Main()
    {
        var order = new Order(7, new List<Item>
        {
            new Item { Name = "a\"b\né", Count = 3, Price = 1.5, Kind = Kind.Big, When = new DateTime(2020, 1, 2, 3, 4, 5, DateTimeKind.Utc), Maybe = null, Tags = new List<string> { "x", "y" }, Other = "o", Hidden = "h" },
            new Item { Name = "c", Count = -1, Price = 1e21, Kind = Kind.Huge, Maybe = 5, Tags = null, Other = null },
        }, new Dictionary<string, int> { ["k1"] = 1, ["k2"] = 2 }, new[] { new Item { Name = "arr", Price = 0.1 + 0.2 } });
        string json = JsonSerializer.Serialize(order, Ctx.Default.Order);
        Console.WriteLine(json);
        var back = JsonSerializer.Deserialize(json, Ctx.Default.Order);
        Console.WriteLine(back.Id + " " + back.Items.Count + " " + back.Items[0].Name.Length + " " + back.Items[1].Maybe + " " + back.Extra["k2"] + " " + back.Arr[0].Price + " " + back.Items[0].Kind + " " + back.Items[0].Hidden);
        Console.WriteLine(JsonSerializer.Serialize(order.Items[0], IndentCtx.Default.Item));
        Console.WriteLine(JsonSerializer.Serialize(new List<int> { 1, 2, 3 }, Ctx.Default.ListInt32));
        Console.WriteLine(JsonSerializer.Serialize(new Dictionary<string, List<double>> { ["a"] = new List<double> { 1, 2.5, double.Epsilon } }, Ctx.Default.DictionaryStringListDouble));
        var w = new Wallet { Balance = new Money { Amount = 12.50m, Cur = "EUR" }, ByKind = new Dictionary<Kind, double> { [Kind.Small] = 1, [Kind.Huge] = 2 } };
        string wj = JsonSerializer.Serialize(w, Ctx.Default.Wallet);
        Console.WriteLine(wj);
        var w2 = JsonSerializer.Deserialize(wj, Ctx.Default.Wallet);
        Console.WriteLine(w2.Balance.Amount + w2.Balance.Cur + w2.ByKind.Count);
        try { JsonSerializer.Deserialize("{\"id\": \"notanumber\"}", Ctx.Default.Order); }
        catch (JsonException e) { Console.WriteLine("JsonException " + e.Path + " " + e.LineNumber + " " + e.BytePositionInLine); }
        try { JsonSerializer.Deserialize("{\"id\": 1,", Ctx.Default.Order); }
        catch (JsonException e) { Console.WriteLine("JsonException2 " + e.LineNumber); }

        using (var doc = JsonDocument.Parse("{\"a\":[1,2,{\"b\":null}],\"c\":\"d\",\"e\":1.25e2,\"f\":true}"))
        {
            var root = doc.RootElement;
            Console.WriteLine(root.GetProperty("a").GetArrayLength() + " " + root.GetProperty("a")[2].GetProperty("b").ValueKind + " " + root.GetProperty("c").GetString() + " " + root.GetProperty("e").GetDouble() + " " + root.GetProperty("f").GetBoolean());
            foreach (var p in root.EnumerateObject()) Console.Write(p.Name + ":" + p.Value.ValueKind + ",");
            Console.WriteLine();
            Console.WriteLine(root.GetRawText());
        }

        var node = JsonNode.Parse("{\"n\":1,\"arr\":[1,2,3],\"o\":{\"x\":\"y\"}}");
        node["n"] = node["n"].GetValue<int>() + 41;
        node["arr"].AsArray().Add(4);
        node["o"]["z"] = JsonValue.Create(true);
        Console.WriteLine(node.ToJsonString());

        var ms = new MemoryStream();
        using (var wr = new Utf8JsonWriter(ms, new JsonWriterOptions { Indented = true }))
        {
            wr.WriteStartObject();
            wr.WriteString("s", "vü☃");
            wr.WriteNumber("d", 3.14159);
            wr.WriteNumber("l", long.MinValue);
            wr.WriteBoolean("b", false);
            wr.WriteNull("n");
            wr.WriteStartArray("a"); wr.WriteNumberValue(1); wr.WriteStringValue("two"); wr.WriteEndArray();
            wr.WriteEndObject();
        }
        Console.WriteLine(Encoding.UTF8.GetString(ms.ToArray()).Replace("\r\n", "\n"));

        var rd = new Utf8JsonReader(Encoding.UTF8.GetBytes("[1,\"a\",{\"k\":false}]"));
        var toks = new StringBuilder();
        while (rd.Read()) toks.Append(rd.TokenType).Append(' ');
        Console.WriteLine(toks.ToString().Trim());
    }
}
