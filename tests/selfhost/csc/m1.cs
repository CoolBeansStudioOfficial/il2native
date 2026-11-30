using System;
interface IShape { double Area(); }
record Circle(double R) : IShape { public double Area() => Math.PI * R * R; }
record Rect(double W, double H) : IShape { public double Area() => W * H; }
static class Program { static int Main() { Console.WriteLine(new Circle(1).Area() + new Rect(1,2).Area()); return 0; } }
