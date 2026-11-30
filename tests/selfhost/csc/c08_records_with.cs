using System; using System.Collections.Generic;
record Person(string First, string Last) { public string Full => First + " " + Last; public int Age { get; init; } }
record Student(string First, string Last, int Grade) : Person(First, Last) { public List<int> Marks { get; init; } = new(); }
sealed record Pt(int X, int Y) { public Pt Mirror() => this with { X = Y, Y = X }; public bool Check() => X == Y; }
readonly record struct Coord(double Lat, double Lon);
class R { static void Main() {
    var p = new Person("a", "b") { Age = 3 }; var q = p with { Last = "z" }; var s = new Student("c", "d", 9) { Marks = { 1, 2 } }; var s2 = s with { Grade = 10 };
    Console.WriteLine(p + " " + q + " " + (p == q) + s2 + s.Equals(s2) + new Pt(1, 2).Mirror() + (new Coord(1, 2) with { Lon = 5 }));
    var (f, l) = p; Console.WriteLine(f + l + p.GetHashCode().GetType().Name);
    Person x = s; if (x is Student { Grade: > 5 } st) Console.WriteLine(st.Full);
} }
