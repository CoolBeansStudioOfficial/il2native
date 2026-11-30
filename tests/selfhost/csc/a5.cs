using System;
static class P { static async System.Threading.Tasks.Task<int> T(int x) { await System.Threading.Tasks.Task.Yield(); return x*2; } static int Main() { Console.WriteLine(T(2).Result); return 0; } }
