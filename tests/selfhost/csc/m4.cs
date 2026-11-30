using System; using System.Collections.Generic; using System.Linq;
static class Program { static int Fib(int n) => n < 2 ? n : Fib(n - 1) + Fib(n - 2);
  static int Main() { var d = new Dictionary<string, int>(); foreach (var w in "a b a c b a".Split(' ')) d[w] = d.GetValueOrDefault(w) + 1; Console.WriteLine(string.Join(",", d.Select(k => k.Key + "=" + k.Value))); return Fib(5); } }
