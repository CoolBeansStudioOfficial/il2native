using System; using System.Collections.Generic; using System.Linq; using System.Text;
static class Alg {
    public static void QSort<T>(Span<T> a, Comparison<T> c) { if (a.Length < 2) return; var p = a[a.Length / 2]; int i = 0, j = a.Length - 1; while (i <= j) { while (c(a[i], p) < 0) i++; while (c(a[j], p) > 0) j--; if (i <= j) { (a[i], a[j]) = (a[j], a[i]); i++; j--; } } QSort(a[..(j + 1)], c); QSort(a[i..], c); }
    public static Dictionary<T, int> Freq<T>(IEnumerable<T> xs) where T : notnull => xs.GroupBy(x => x).ToDictionary(g => g.Key, g => g.Count());
    public static IEnumerable<IEnumerable<T>> Perms<T>(IList<T> xs) { if (xs.Count <= 1) { yield return xs; yield break; } for (int i = 0; i < xs.Count; i++) { var rest = xs.Where((_, k) => k != i).ToList(); foreach (var p in Perms(rest)) yield return p.Prepend(xs[i]); } }
    public static string Memo<TArg, TRes>(Func<TArg, TRes> f, TArg a) where TArg : notnull { var cache = new Dictionary<TArg, TRes>(); if (!cache.TryGetValue(a, out var r)) cache[a] = r = f(a); return r!.ToString()!; }
    static void Main() { var arr = new[] { 5, 2, 8, 1, 9, 3 }; QSort(arr, (x, y) => x.CompareTo(y)); Console.WriteLine(string.Join(",", arr) + Freq("hello").Count + Perms(new[] { 1, 2, 3 }).Count() + Memo(x => x * 2, 21) + string.Join("", Perms("ab".ToCharArray()).Select(p => new string(p.ToArray())))); } }
