using System; using System.Threading.Tasks;
static class Program { static async Task<int> Twice(int x) { await Task.Yield(); return x * 2; } static int Main() { Console.WriteLine($"{1.5:F3} {Twice(21).Result}"); return 0; } }
