using System; using System.Collections.Generic; using System.Linq;
class L { static int Fib(int n) { return F(n); static int F(int k) => k < 2 ? k : F(k - 1) + F(k - 2); }
  static IEnumerable<int> Evens(int[] a) { return Go(); IEnumerable<int> Go() { foreach (var x in a) if (x % 2 == 0) yield return x; } }
  static int Cap(int x) { int total = 0; void Add(int y) { total += x * y; } for (int i = 1; i <= 3; i++) Add(i); Func<int> f = static () => 42; var g = (int a, int b = 2) => a * b; return total + f() + g(3); }
  static void Main() { Console.WriteLine(Fib(10) + string.Join("", Evens(new[] { 1, 2, 3, 4 })) + Cap(2)); var a = Enumerable.Range(0, 10).ToArray(); Console.WriteLine(string.Join("", a[2..5]) + a[^2] + string.Join("", a[..2]) + string.Join("", a[7..]) + "hello"[1..^1] + new Range(1, 3).GetOffsetAndLength(10).Length + (^1).Value + new Index(2, true).Value);
    var list = new List<int>(a); Console.WriteLine(list[^1] + list.GetRange(1, 2).Count); Span<int> sp = a; Console.WriteLine(sp[3..6].Length + sp[^3..][0]); } }
