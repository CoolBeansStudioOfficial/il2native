using System; using System.Collections.Generic; using System.Linq; using System.Text;
static class Ext {
    public static string Join<T>(this IEnumerable<T> xs, string sep) => string.Join(sep, xs);
    public static IEnumerable<(int i, T v)> Indexed<T>(this IEnumerable<T> xs) { int i = 0; foreach (var x in xs) yield return (i++, x); }
    public static T[] Fill<T>(this T[] a, Func<int, T> f) { for (int i = 0; i < a.Length; i++) a[i] = f(i); return a; }
    public static TR Pipe<T, TR>(this T x, Func<T, TR> f) => f(x);
    public static bool In<T>(this T x, params T[] xs) where T : IEquatable<T> => xs.Any(y => y.Equals(x));
    public static StringBuilder AppendIf(this StringBuilder sb, bool c, string s) => c ? sb.Append(s) : sb;
    public static int Sq(this int x) => x * x;
    public static Dictionary<K, List<V>> GroupToDict<K, V>(this IEnumerable<V> xs, Func<V, K> kf) where K : notnull { var d = new Dictionary<K, List<V>>(); foreach (var x in xs) { if (!d.TryGetValue(kf(x), out var l)) d[kf(x)] = l = new(); l.Add(x); } return d; }
}
class E { static void Main() { Console.WriteLine(new int[4].Fill(i => i * i).Join("-") + 5.Sq().Pipe(x => x + 1) + 3.In(1, 2, 3) + "z".In("a") + string.Join("", "abc".Indexed().Select(t => t.i + "" + t.v)) + new StringBuilder().AppendIf(true, "x").AppendIf(false, "y") + Enumerable.Range(1, 6).GroupToDict(x => x % 3).Count); } }
