using System; using System.Collections.Generic; using System.Linq;
interface IShape { double Area(); }
class Circle : IShape { public double R; public double Area() => R; }
static class Program { static int Main() { var shapes = new List<IShape> { new Circle { R = 1.5 }, new Circle { R = 2 } }; var total = shapes.Sum(s => s.Area()); Console.WriteLine(total); return 0; } }
