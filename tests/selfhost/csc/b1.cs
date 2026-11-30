using System; using System.Collections.Generic;
static class P { static IEnumerable<int> G(int n) { for (int i = 0; i < n; i++) yield return i * i; }
  static int Main() { foreach (var x in G(4)) Console.WriteLine(x); return 0; } }
