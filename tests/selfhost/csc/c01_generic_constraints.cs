using System; using System.Collections.Generic;
interface IShape { double Area { get; } }
interface IScalable<T> where T : IScalable<T> { T Scale(double k); }
record struct Circle(double R) : IShape, IScalable<Circle> { public double Area => Math.PI * R * R; public Circle Scale(double k) => new(R * k); }
record struct Sq(double S) : IShape, IScalable<Sq> { public double Area => S * S; public Sq Scale(double k) => new(S * k); }
static class G {
    public static double Total<T>(IEnumerable<T> xs) where T : struct, IShape { double t = 0; foreach (var x in xs) t += x.Area; return t; }
    public static T Twice<T>(T x) where T : IScalable<T> => x.Scale(2);
    public static T Make<T>() where T : class, new() => new T();
    public static void Fill<TKey, TVal>(Dictionary<TKey, TVal> d, TKey k, Func<TKey, TVal> f) where TKey : notnull { d[k] = f(k); }
    public static TOut Conv<TIn, TOut>(TIn v) where TIn : IConvertible where TOut : IConvertible => (TOut)Convert.ChangeType(v, typeof(TOut));
}
class Prog { static void Main() { var l = new List<Circle> { new(1), new(2) }; Console.WriteLine(G.Total(l)); Console.WriteLine(G.Twice(new Sq(3)).Area); var d = new Dictionary<string,int>(); G.Fill(d, "ab", s => s.Length); Console.WriteLine(G.Conv<int,double>(4)); Console.WriteLine(G.Make<List<int>>().Count + d["ab"]); } }
