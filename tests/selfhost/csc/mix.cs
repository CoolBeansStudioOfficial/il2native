using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

interface IShape { double Area(); }
record Circle(double R) : IShape { public double Area() => Math.PI * R * R; }
record Rect(double W, double H) : IShape { public double Area() => W * H; }

static class Program
{
    static int Fib(int n) => n < 2 ? n : Fib(n - 1) + Fib(n - 2);

    static async System.Threading.Tasks.Task<int> Twice(int x) { await System.Threading.Tasks.Task.Yield(); return x * 2; }

    static int Main()
    {
        var shapes = new List<IShape> { new Circle(1.5), new Rect(2, 3), new Circle(0.5) };
        var total = shapes.Sum(s => s.Area());
        var names = shapes.Select(s => s switch { Circle c => $"circle {c.R}", Rect r => $"rect {r.W}x{r.H}", _ => "?" }).OrderBy(n => n).ToArray();
        var sb = new StringBuilder();
        foreach (var n in names) sb.Append(n).Append(';');
        Console.WriteLine(sb.ToString());
        Console.WriteLine($"{total:F3} {Fib(15)} {Twice(21).Result}");
        var d = new Dictionary<string, int>();
        foreach (var w in "a b a c b a".Split(' ')) d[w] = d.GetValueOrDefault(w) + 1;
        Console.WriteLine(string.Join(",", d.OrderBy(k => k.Key).Select(k => k.Key + "=" + k.Value)));
        return 0;
    }
}
