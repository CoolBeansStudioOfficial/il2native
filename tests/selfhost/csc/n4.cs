using System; using System.Collections.Generic; using System.Linq;
static class Program { static int Main() { var shapes = new List<double> { 1.5, 2 }; var total = shapes.Sum(s => s); Console.WriteLine(total); return 0; } }
