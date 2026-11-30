using System;
class Node { public Node? Next; public string? Note; }
static class Program
{
    static void Main()
    {
        object o = new Node();
        Node nxt = new Node();
        Console.WriteLine(nxt.Note!.Length);
    }
}
