using System; using System.Collections.Generic; using System.Linq;
record Emp(string Name, string Dept, decimal Pay, int Age);
class L {
    static void Main() {
        var es = new List<Emp> { new("a","x",10m,30), new("b","y",20m,40), new("c","x",30m,50), new("d","z",5m,22) };
        var q = from e in es where e.Age > 25 group e by e.Dept into g let tot = g.Sum(x => x.Pay) orderby tot descending select new { g.Key, tot, n = g.Count() };
        foreach (var r in q) Console.WriteLine(r);
        var j = es.Join(es, a => a.Dept, b => b.Dept, (a, b) => (a.Name, b.Name)).Where(p => p.Item1 != p.Item2).ToList();
        Console.WriteLine(j.Count);
        var agg = es.Aggregate(0m, (s, e) => s + e.Pay); var mx = es.MaxBy(e => e.Age)!; var lk = es.ToLookup(e => e.Dept);
        Console.WriteLine(agg + mx.Name + lk["x"].Count());
        var zipped = es.Zip(es.Skip(1), (a, b) => a.Age - b.Age).ToArray(); var ch = es.Chunk(3).Select(c => c.Length).ToArray();
        Console.WriteLine(zipped.Length + ch[0]); Console.WriteLine(es.SelectMany(e => e.Name).Distinct().OrderBy(c => c).Count());
    }
}
