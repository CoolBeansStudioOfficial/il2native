using System;
struct S { public int A; public string B; }
static class P { static int Main() { var s = new S { A = 1, B = "x" }; var t = s with { A = 2 }; Console.WriteLine(s.Equals(t) + " " + t.A); S? n = s; Console.WriteLine(n.HasValue); return 0; } }
