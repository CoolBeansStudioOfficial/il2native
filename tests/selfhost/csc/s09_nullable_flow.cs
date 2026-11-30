#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;

class Node
{
    public required string Name { get; init; }
    public Node? Next { get; set; }
    public string? Note { get; set; }
}

static class Program
{
    static bool TryGet(Dictionary<string, string> d, string key, [NotNullWhen(true)] out string? value) => d.TryGetValue(key, out value);

    static string Require([NotNull] string? s) => s ?? throw new ArgumentNullException(nameof(s));

    [return: NotNullIfNotNull(nameof(fallback))]
    static string? Pick(string? first, string? fallback) => first ?? fallback;

    static int Length(Node? n)
    {
        int len = 0;
        while (n is not null)
        {
            len++;
            n = n.Next;
        }
        return len;
    }

    static string Tail(Node head)
    {
        var cur = head;
        while (cur.Next != null) cur = cur.Next;
        return cur.Name + (cur.Note?.Length ?? -1);
    }

    static void Main()
    {
        var d = new Dictionary<string, string> { ["a"] = "x" };
        if (TryGet(d, "a", out var v)) Console.WriteLine(v.Length);
        if (!TryGet(d, "b", out var w)) Console.WriteLine(w is null);
        var list = new Node { Name = "one", Next = new Node { Name = "two", Note = "hi" } };
        Console.WriteLine(Length(list));
        Console.WriteLine(Tail(list));
        string? maybe = Environment.GetEnvironmentVariable("NOPE_NOT_SET");
        maybe ??= "default";
        Console.WriteLine(Require(maybe));
        Console.WriteLine(Pick(null, "fallback").Length);
        int? count = list.Note?.Length;
        Console.WriteLine(count.HasValue ? count.Value : -1);
        Node? n2 = null;
        Console.WriteLine(n2?.Next?.Name ?? "none");
        string[]? arr = null;
        Console.WriteLine(arr?.Length ?? 0);
        object? o = list;
        if (o is Node { Next: { Note: not null } nxt }) Console.WriteLine(nxt.Note!.Length);
        int[] nums = [1, 2, 3];
        var firstOrNull = nums.Length > 0 ? (int?)nums[0] : null;
        Console.WriteLine(firstOrNull!.Value);
    }
}
