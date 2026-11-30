// Guarded devirtualization and the arm merge (Ir/GuardedDevirt.cs): a virtual call over a few classes is a chain of exact
// tests with the dispatch as the last case, and a second call on the same receiver in the same block goes into each arm
// of the first call's chain. A class constructed late (by reflection, after the solve) takes the last case; a null
// receiver throws NullReferenceException there; a first call that changes the array element the second call reads from
// must make the second call see the new element (no merge); values computed between the calls and used after them;
// two, three and four classes; a call of a number, of nothing; an interface; the calls in a loop and in a try.
// IL2WASM_NO_GUARDED_DEVIRT=1, IL2WASM_NO_ARM_MERGE=1.
using System;
using System.Reflection;

abstract class Shape { public abstract double Area(); public virtual int Sides => 0; public virtual void Touch(int[] counts) { counts[0]++; } }
sealed class Circle(double r) : Shape { public override double Area() => 3.141592653589793 * r * r; }
sealed class Rect(double w, double h) : Shape { public override double Area() => w * h; public override int Sides => 4; public override void Touch(int[] counts) { counts[1] += 2; } }
sealed class Tri(double b, double h) : Shape { public override double Area() => 0.5 * b * h; public override int Sides => 3; }
sealed class Late : Shape { public override double Area() => 1000; public override int Sides => 7; public override void Touch(int[] counts) { counts[3] += 5; } }

interface IPoly { int Corners(); int Doubled(); }
sealed class Square : IPoly { public int Corners() => 4; public int Doubled() => 8; }
sealed class Hex : IPoly { public int Corners() => 6; public int Doubled() => 12; }

// the first call replaces the element the second reads
sealed class Swapper : Shape
{
    public Shape[] Arr = null!; public Shape Other = null!; public int At;
    public override double Area() { Arr[At] = Other; return 1; }
    public override int Sides => 99;
}
sealed class Plain : Shape { public override double Area() => 2; public override int Sides => 5; }

static class Program
{
    static Shape[] Make(int n)
    {
        var a = new Shape[n];
        for (int i = 0; i < n; i++) a[i] = (i % 3) switch { 0 => new Circle(1 + i % 5), 1 => new Rect(1 + i % 5, 1 + i % 7), _ => new Tri(2 + i % 4, 3) };
        return a;
    }

    static void Main()
    {
        var shapes = Make(60);
        // two calls on one element of an array, a value computed between them used after
        double area = 0; long sides = 0; int extra = 0;
        for (int round = 0; round < 3; round++)
            for (int i = 0; i < shapes.Length; i++)
            {
                double a = shapes[i].Area();
                int bump = i * 2 + 1;
                area += a; sides += shapes[i].Sides; extra += bump;
            }
        Console.WriteLine((long)area + " " + sides + " " + extra);

        // one local, the call of nothing
        var counts = new int[4];
        foreach (var s in shapes) { s.Touch(counts); sides += s.Sides; }
        Console.WriteLine(counts[0] + " " + counts[1] + " " + counts[2] + " " + counts[3] + " " + sides);

        // a class constructed late: reflection, so the solve does not see it
        var lateType = typeof(Program).Assembly.GetType("Late")!;
        var late = (Shape)Activator.CreateInstance(lateType)!;
        var mixed = new Shape[] { shapes[0], late, shapes[1], late, shapes[2] };
        double la = 0; long ls = 0;
        for (int i = 0; i < mixed.Length; i++) { la += mixed[i].Area(); ls += mixed[i].Sides; }
        Console.WriteLine((long)la + " " + ls);
        foreach (var s in mixed) s.Touch(counts);
        Console.WriteLine(counts[0] + " " + counts[1] + " " + counts[2] + " " + counts[3]);

        // null: the first call throws, the second is not reached
        var withNull = new Shape?[] { shapes[0], null, shapes[1] };
        double na = 0; long ns = 0;
        try { for (int i = 0; i < withNull.Length; i++) { na += withNull[i]!.Area(); ns += withNull[i]!.Sides; } }
        catch (NullReferenceException) { Console.WriteLine("null at " + (long)na + " " + ns); }

        // the first call replaces the element: the second call reads the new one
        var arr = new Shape[] { new Plain(), new Plain() };
        var sw = new Swapper { Arr = arr, Other = new Rect(2, 3), At = 0 };
        arr[0] = sw;
        double sa = 0; long ss = 0;
        for (int i = 0; i < 2; i++) { sa += arr[i].Area(); ss += arr[i].Sides; }
        Console.WriteLine(sa + " " + ss + " " + arr[0].GetType().Name);

        // an interface, two classes
        var polys = new IPoly[] { new Square(), new Hex(), new Square(), new Hex(), new Hex() };
        int pc = 0, pd = 0;
        for (int i = 0; i < polys.Length; i++) { pc += polys[i].Corners(); pd += polys[i].Doubled(); }
        Console.WriteLine(pc + " " + pd);

        // in a try, with a call between that reads a field
        double ta = 0; long ts = 0;
        try { for (int i = 0; i < shapes.Length; i++) { var s = shapes[i]; ta += s.Area(); if (i == 40) throw new InvalidOperationException("stop"); ts += s.Sides; } }
        catch (InvalidOperationException e) { Console.WriteLine(e.Message + " " + (long)ta + " " + ts); }

        // four classes
        var four = new Shape[] { new Circle(2), new Rect(2, 3), new Tri(2, 3), new Plain(), new Circle(1), new Plain() };
        double fa = 0; long fs = 0;
        for (int i = 0; i < four.Length; i++) { fa += four[i].Area(); fs += four[i].Sides; }
        Console.WriteLine((long)fa + " " + fs);
    }
}
