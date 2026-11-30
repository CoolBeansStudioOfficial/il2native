using System; using System.Collections.Generic; using System.Linq;
class Circle { public double R; }
static class Program { static int Main() { var shapes = new List<Circle> { new Circle { R = 1.5 } }; var total = shapes.Sum(s => s.R); Console.WriteLine(total); return 0; } }
