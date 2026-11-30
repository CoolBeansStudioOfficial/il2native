using System;
using System.Collections.Generic;

abstract record Shape(string Name)
{
    public abstract double Area { get; }
    public override string ToString() => $"{Name}:{Area:F1}";
}

sealed record Circle(double Radius) : Shape("circle")
{
    public override double Area => Math.PI * Radius * Radius;
}

record Rect(double W, double H) : Shape("rect")
{
    public override double Area => W * H;
    public double Diagonal { get; init; } = Math.Sqrt(W * W + H * H);
}

sealed record Square(double Side) : Rect(Side, Side)
{
    public Square() : this(1) { }
}

readonly record struct Point(int X, int Y)
{
    public Point Move(int dx, int dy) => this with { X = X + dx, Y = Y + dy };
    public static Point operator +(Point a, Point b) => new(a.X + b.X, a.Y + b.Y);
}

record Person(string First, string Last)
{
    public string Full => $"{First} {Last}";
    protected virtual bool PrintMembers(System.Text.StringBuilder builder) { builder.Append(Full); return true; }
}

record Employee(string First, string Last, decimal Salary) : Person(First, Last);

static class Program
{
    static void Main()
    {
        Shape[] shapes = { new Circle(2), new Rect(3, 4), new Square(5), new Square() };
        foreach (var s in shapes) Console.WriteLine(s);
        var r = new Rect(1, 2);
        var r2 = r with { H = 10 };
        Console.WriteLine(r == r2);
        Console.WriteLine(r2.Diagonal > 10);
        Console.WriteLine(new Square(2) == new Square(2));
        Console.WriteLine(new Square(2).Equals(new Rect(2, 2)));
        var p = new Point(1, 2).Move(3, 4) + new Point(10, 10);
        var (px, py) = p;
        Console.WriteLine($"{px},{py}");
        var e = new Employee("Ada", "Lovelace", 100m);
        Console.WriteLine(e);
        Console.WriteLine(e with { Salary = 200m });
        var set = new HashSet<Person> { new("a", "b"), new("a", "b"), new Employee("a", "b", 1) };
        Console.WriteLine(set.Count);
    }
}
