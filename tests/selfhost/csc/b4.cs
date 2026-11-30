using System;
static class P { static (int, string) T() => (1, "a"); static int Main() { var (a, b) = T(); int Local(int z) => z + a; Console.WriteLine(b + Local(2)); Func<int,int> f = x => x + a; Console.WriteLine(f(3)); return 0; } }
