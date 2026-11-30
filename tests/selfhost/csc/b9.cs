using System; using System.Threading.Tasks;
static class P { static async Task<string> A() { await Task.Delay(1); return "a"; } static int Main() { var t = Task.WhenAll(A(), A()); Console.WriteLine(string.Concat(t.Result)); return 0; } }
