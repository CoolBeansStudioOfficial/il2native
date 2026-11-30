using System;
class L { static int Run(int n) { int i = 0, s = 0; top: if (i >= n) goto done; s += i++; if (s % 7 == 0) goto top; s++; goto top; done: return s; }
  static string Sw(int x) { switch (x) { case 1: case 2: return "low"; case 3: goto case 1; case 4: { var y = x * 2; return "y" + y; } default: if (x > 10) goto case 4; break; } return "def"; }
  static void Main() { Console.WriteLine(Run(20) + Sw(3) + Sw(4) + Sw(11) + Sw(0));
    int c = 0; for (int i = 0, j = 10; i < j; i += 2, j--) { if (i == 4) continue; c += i * j; } do { c--; } while (c > 100); while (true) { if (++c > 120) break; } Console.WriteLine(c);
    outer: for (int a = 0; a < 3; a++) for (int b = 0; b < 3; b++) { if (b == 2) continue; if (a == 2) goto fin; Console.Write(a * 10 + b); } fin: Console.WriteLine();
    foreach (var ch in "abc") { switch (ch) { case 'a': Console.Write("A"); continue; case 'b': break; default: Console.Write("?"); break; } Console.Write(ch); } lock (typeof(L)) { Console.WriteLine("locked"); } } }
