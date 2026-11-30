using System;
class Node { public Node? Next; public string? Note; }
static class Program
{
    static void Main()
    {
        object o = new Node();
        if (o is Node { Note: not null }) Console.WriteLine(1);
        int x = 5;
        Console.WriteLine(x);
    }
}
