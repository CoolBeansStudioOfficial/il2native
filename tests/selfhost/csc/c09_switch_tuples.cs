using System;
enum Color { Red, Green, Blue }
static class Sw {
    static string Classify((int x, int y) p) => p switch { (0, 0) => "origin", (var a, 0) when a > 0 => "pos x", (0, _) => "y axis", (< 0, < 0) => "q3", ( > 0, > 0) => "q1", _ => "other" };
    static int Mix(Color c, bool b, string? s) => (c, b, s) switch { (Color.Red, true, _) => 1, (Color.Green, _, null) => 2, (_, false, { Length: 0 }) => 3, (Color.Blue, _, "x" or "y") => 4, _ => 5 };
    static string Shape(object o) => o switch { int i when i > 10 => "big", int => "int", string { Length: > 3 } s => s, string => "short", (int a, int b) => "tup" + a, null => "null", int[] { Length: 2 } arr => "two", _ => o.GetType().Name };
    static void Main() { Console.WriteLine(Classify((0, 0)) + Classify((2, 0)) + Classify((-1, -3)) + Classify((4, 4)) + Classify((0, 9)) + Classify((-1, 1))); Console.WriteLine(Mix(Color.Red, true, null) + Mix(Color.Green, false, null) + Mix(Color.Blue, true, "x") + Mix(Color.Blue, false, "")); Console.WriteLine(Shape(11) + Shape("abcd") + Shape(new[] { 1, 2 }) + Shape(2.5)); }
}
