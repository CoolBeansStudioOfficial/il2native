using System; using System.Linq;
record Circle(double R); record Rect(double W, double H);
static class Program { static int Main() { object[] a = { new Circle(1), new Rect(1, 2) }; var names = a.Select(s => s switch { Circle c => $"circle {c.R}", Rect r => $"rect {r.W}x{r.H}", _ => "?" }).OrderBy(n => n).ToArray(); Console.WriteLine(string.Join(";", names)); return 0; } }
