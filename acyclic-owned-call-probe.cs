using System;
sealed class Entry(int n) { public readonly int Number = n; }
static class P
{
    static void Main(string[] args)
    {
        var e = new Entry(args.Length + 42);
        Console.WriteLine(e.Number);
    }
}