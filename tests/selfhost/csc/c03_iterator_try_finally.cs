using System; using System.Collections.Generic; using System.Linq;
static class It {
    public static IEnumerable<int> Gen(int n) { try { for (int i = 0; i < n; i++) { try { yield return i; } finally { Console.WriteLine("inner" + i); } } } finally { Console.WriteLine("outer"); } }
    public static IEnumerable<T> Where2<T>(IEnumerable<T> s, Func<T, bool> p) { foreach (var x in s) if (p(x)) yield return x; }
    public static IEnumerator<string> Words() { yield return "a"; yield return "b"; yield break; }
    public static async IAsyncEnumerable<int> Async(int n) { for (int i = 0; i < n; i++) { await System.Threading.Tasks.Task.Yield(); yield return i; } }
    static void Main() { foreach (var x in Gen(3)) { if (x == 1) break; } Console.WriteLine(string.Join(",", Where2(Gen(4), x => x % 2 == 0))); var e = Words(); while (e.MoveNext()) Console.Write(e.Current); }
}
