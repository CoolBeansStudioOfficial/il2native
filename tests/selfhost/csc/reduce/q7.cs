using System;
class Node { public Node? Next; public string? Note; }
static class Program
{
    static void Main()
    {
        object o = new Node();
        Node n = new Node();
        if (n is { Next: { Note: not null } nxt }) Console.WriteLine(nxt);
    }
}
