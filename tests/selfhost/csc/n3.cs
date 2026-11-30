using System; using System.Linq;
static class Program { static int Main() { var a = new[] { 1.5, 2 }; var total = a.Sum(s => s * 2); Console.WriteLine(total); return 0; } }
