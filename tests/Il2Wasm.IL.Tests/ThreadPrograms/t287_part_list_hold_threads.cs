// live: 0
// The hold of a list of parts on its owner (MEMORY-IR 5.2) in a threaded build: each thread builds trees whose nodes keep
// their children in a List and their parent in a field (a part pair of the thread's own, taken in a threaded build only
// because no other thread reaches it), lets the root go while it holds a list, an enumerator, an element and an element's
// element, and reads the parents of what it kept. The threads run at once; each prints what it read, in order of thread.
using System;
using System.Collections.Generic;
using System.Threading;

sealed class Node
{
    public Node? Parent;
    public List<Node> Kids = new();
    public string Name;
    public Node(string name) { Name = name; }
}

static class Program
{
    static Node Make(Node? parent, int depth, int fan, ref int ids)
    {
        var n = new Node("n" + ids++) { Parent = parent };
        if (depth > 0) for (int i = 0; i < fan; i++) n.Kids.Add(Make(n, depth - 1, fan, ref ids));
        return n;
    }

    static string Path(Node n) => n.Parent == null ? n.Name : Path(n.Parent) + "/" + n.Name;

    static string Work(int who)
    {
        int ids = who * 1000;
        string r = "";
        for (int round = 0; round < 40; round++)
        {
            var root = Make(null, 3, 2, ref ids);
            var list = root.Kids;
            root = null;
            var t1 = list[round % 2];
            list = null;
            var l2 = t1.Kids;
            t1 = null;
            var leaf = l2[0];
            l2 = null;
            if (round % 8 == 0) r += Path(leaf) + ";";
            var r2 = Make(null, 2, 3, ref ids);
            int seen = 0;
            foreach (var k in r2.Kids)
            {
                r2 = null;
                seen += k.Parent!.Kids.Count + k.Name.Length;
            }
            if (round % 8 == 0) r += seen + ";";
        }
        return r;
    }

    static void Main()
    {
        var results = new string[4];
        var threads = new Thread[4];
        for (int i = 0; i < 4; i++)
        {
            int who = i + 1;
            threads[i] = new Thread(() => { results[who - 1] = Work(who); });
            threads[i].Start();
        }
        for (int i = 0; i < 4; i++) threads[i].Join();
        for (int i = 0; i < 4; i++) Console.WriteLine(i + " " + results[i]);
        Console.WriteLine("main " + Work(9));
    }
}
