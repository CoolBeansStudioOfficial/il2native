using System; using System.Collections.Generic;
class Circle { public double R; }
static class Program { static int Main() { var shapes = new List<Circle> { new Circle { R = 1.5 }, new Circle { R = 2 } }; Console.WriteLine(shapes.Count); return 0; } }
