// live: 0
// B12 (shift-5-b12 115625): a container's backing fields read across calls. Dictionary<Node,Node>.TryGetValue with a
// Node that overrides Equals and GetHashCode (FindValue's _buckets/_entries read across the comparer's calls), List<Node>
// foreach and indexer (the enumerator's _list/_items, get_Item's _items), HashSet<Node>.Add and Contains (FindItemIndex,
// AddIfNotPresent across Resize). No thread: Borrows' proof 1 holds these reads (but AddIfNotPresent's across Resize,
// which writes the fields). The output is .NET's; every object is freed.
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
        Console.WriteLine(s);
    }
}
