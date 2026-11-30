using System;
class Node { public Node? Next; public string? Note; }
static class Program
{
    static void Main()
    {
        object o = new Node();
        if (o is Node n) Console.WriteLine(n);
        int x = 5;
        Console.WriteLine(x);
    }
}
