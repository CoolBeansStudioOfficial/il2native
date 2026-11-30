using System;
class Node { public Node? Next; public string? Note; }
static class Program
{
    static void Main()
    {
        object o = new Node();
        if (o is Node nxt) Console.WriteLine(nxt.Note!.Length);
    }
}
