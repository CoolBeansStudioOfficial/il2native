#nullable enable
using System; using System.Collections.Generic; using System.Diagnostics.CodeAnalysis;
class Node { public string? Name; public Node? Next; public List<string>? Tags; }
static class N {
    public static bool TryGet(Dictionary<string, string> d, string k, [NotNullWhen(true)] out string? v) => d.TryGetValue(k, out v);
    [return: NotNullIfNotNull(nameof(s))] public static string? Trim2(string? s) => s?.Trim();
    public static int Len(Node? n) => n?.Name?.Length ?? n?.Next?.Name?.Length ?? -1;
    public static T Req<T>(T? v) where T : class => v ?? throw new ArgumentNullException(nameof(v));
    public static void Use(Node n) { if (n.Name is { } s && s.Length > 1) Console.WriteLine(s.Length); var x = n.Tags!; x.Add(n.Name ?? "none"); n.Next ??= new Node(); n.Next.Name ??= "z"; int? ni = n.Name?.Length; Console.WriteLine(ni.GetValueOrDefault() + (ni ?? 4)); }
    static void Main() { var d = new Dictionary<string, string> { ["a"] = "b" }; if (TryGet(d, "a", out var v)) Console.WriteLine(v.Length); Console.WriteLine(Trim2(" q ") + Len(null) + Req("k")); Use(new Node { Name = "ab", Tags = new() }); }
}
