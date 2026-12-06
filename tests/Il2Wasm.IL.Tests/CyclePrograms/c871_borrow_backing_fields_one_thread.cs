// live: 1
// B12 (shift-5-b12 115625): c870's program, and one thread started (it touches none of the containers). Borrows' proof 2
// decides these reads now: before the token proof they flip ("Thread"), with it FindValue's hold again (the dictionary's
// tokens are Main's alone). The output is .NET's, the thread's line before the sum; every object is freed but the lambda's
// cached closure singleton, which a static holds (live: 1).
using System;
using System.Collections.Generic;
sealed class Node
{
    public int Id; public string Name;
    public Node(int id) { Id = id; Name = "n" + id; }
    public override bool Equals(object o) => o is Node n && n.Id == Id;
    public override int GetHashCode() => Id * 31;
}
static class P
{
    static void Main()
    {
        var d = new Dictionary<Node, Node>();
        var l = new List<Node>();
        var h = new HashSet<Node>();
        for (int i = 0; i < 200; i++) { var n = new Node(i); d[n] = n; l.Add(n); h.Add(n); }
        long s = 0;
        for (int r = 0; r < 50; r++)
        {
            foreach (var n in l) s += d.TryGetValue(n, out var m) ? m.Id : 0;
            for (int i = 0; i < l.Count; i++) s += l[i].Id;
            for (int i = 0; i < 200; i++) if (h.Contains(new Node(i))) s++;
        }
        var t = new System.Threading.Thread(() => Console.WriteLine("t")); t.Start(); t.Join();
        Console.WriteLine(s);
    }
}
