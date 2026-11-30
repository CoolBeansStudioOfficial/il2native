using System;
class Node { public Node? Next; public string? Note; }
static class Program
{
    static void Main()
    {
        object o = new Node();
        if (o is Node { Next: var nxt }) Console.WriteLine(nxt);
        int x = 5;
        Console.WriteLine(x);
    }
}
