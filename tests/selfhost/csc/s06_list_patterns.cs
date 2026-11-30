using System;
using System.Collections.Generic;

record Token(string Kind, string Text);

static class Program
{
    static string Describe(int[] a) => a switch
    {
        [] => "empty",
        [var only] => $"one {only}",
        [1, 2, ..] => "starts 1 2",
        [.., 9] => "ends 9",
        [var first, .., var last] when first == last => $"same ends {first}",
        [_, _, .. var rest] => $"rest {rest.Length}",
        _ => "short",
    };

    static string Classify(object o) => o switch
    {
        null => "null",
        int n and > 0 and < 10 => "digit",
        int n when n < 0 => "negative",
        int => "int",
        string { Length: 0 } => "empty string",
        string { Length: > 0 } cap when char.IsUpper(cap[0]) => "capitalised",
        string s => "string " + s.Length,
        Token { Kind: "num", Text: var t } => "num " + t,
        Token(var kind, _) => "token " + kind,
        IList<int> { Count: > 2 } list => "long list " + list[0],
        (int a, int b) => $"pair {a + b}",
        _ => "other",
    };

    static int Parse(ReadOnlySpan<char> s) => s switch
    {
        ['-', .. var digits] => -Parse(digits),
        ['0', 'x', .. var hex] => Convert.ToInt32(hex.ToString(), 16),
        [var d] when d is >= '0' and <= '9' => d - '0',
        [var d, .. var rest] when d is >= '0' and <= '9' => (d - '0') * (int)Math.Pow(10, rest.Length) + Parse(rest),
        _ => throw new FormatException(),
    };

    static void Main()
    {
        foreach (var a in new[] { new int[0], new[] { 5 }, new[] { 1, 2, 3 }, new[] { 4, 9 }, new[] { 7, 0, 7 }, new[] { 1, 3, 5, 8 } })
            Console.WriteLine(Describe(a));
        object[] items = { null!, 5, -3, 40, "", "Hello", "abc", new Token("num", "42"), new Token("id", "x"), new List<int> { 1, 2, 3 }, (2, 3), 2.5 };
        foreach (var o in items) Console.WriteLine(Classify(o));
        Console.WriteLine(Parse("-123") + Parse("0xff") + Parse("7"));
        if (items is [null, int first, .. var tail]) Console.WriteLine(first + tail.Length);
    }
}
