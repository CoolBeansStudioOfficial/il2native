using System; using System.Collections.Generic; using System.Collections.Immutable; using System.Linq;
class CI : IEqualityComparer<string> { public bool Equals(string? a, string? b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase); public int GetHashCode(string s) => s.ToLowerInvariant().GetHashCode(); }
class Pt : IEquatable<Pt> { public int X, Y; public bool Equals(Pt? o) => o != null && X == o.X && Y == o.Y; public override bool Equals(object? o) => Equals(o as Pt); public override int GetHashCode() => (X, Y).GetHashCode(); }
class C { static void Main() {
    var d = new Dictionary<string, int>(new CI()) { ["A"] = 1 }; d["a"] += 5; var hs = new HashSet<Pt> { new() { X = 1, Y = 2 }, new() { X = 1, Y = 2 } }; var sd = new SortedDictionary<int, string> { [3] = "c", [1] = "a" }; var ll = new LinkedList<int>(new[] { 1, 2, 3 }); ll.AddFirst(0); ll.Remove(2);
    var q = new Queue<int>(); q.Enqueue(1); q.Enqueue(2); var st = new Stack<int>(q); var pq = new PriorityQueue<string, int>(); pq.Enqueue("lo", 5); pq.Enqueue("hi", 1);
    var im = ImmutableList.Create(1, 2, 3).Add(4).RemoveAt(0); var ia = ImmutableArray.CreateRange(new[] { 3, 1, 2 }).Sort(); var idict = ImmutableDictionary<string, int>.Empty.Add("k", 1).SetItem("k", 2);
    Console.WriteLine(d.Count + d["A"] + hs.Count + string.Join("", sd.Keys) + string.Join(",", ll) + st.Pop() + pq.Dequeue() + im.Count + ia[0] + idict["k"]);
    var arr = new[] { 5, 3, 9 }; Array.Sort(arr, Comparer<int>.Create((a, b) => b.CompareTo(a))); Console.WriteLine(string.Join("", arr) + Array.BinarySearch(new[] { 1, 3, 5 }, 3) + new List<int>(arr).FindLastIndex(x => x > 3));
} }
