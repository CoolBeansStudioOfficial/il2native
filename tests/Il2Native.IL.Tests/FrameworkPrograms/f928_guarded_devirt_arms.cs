// Guarded devirtualization (Ir/GuardedDevirt.cs): a virtual or interface call in a loop whose receiver can be one of a few
// classes becomes exact type tests, each class's implementation called directly, and the dispatch as the last case. Each
// arm must call its own class's implementation, and a class derived from a tested one (an exact test fails for it) takes
// the dispatch. IL2NATIVE_GUARDED_DEVIRT_BREAK=1 (the rule broken: every arm calls the first class's implementation)
// gives the squares' area to every shape.
using System;

abstract class Shape { public abstract int Area(); }
class Square : Shape { public int S; public override int Area() => S * S; }
sealed class Rect : Shape { public int W, H; public override int Area() => W * H; }
sealed class Tri : Shape { public int B, H; public override int Area() => B * H / 2; }
sealed class BigSquare : Square { public override int Area() => S * S * 4; }

interface INamed { int Code(); }
sealed class A : INamed { public int Code() => 1; }
sealed class B : INamed { public int Code() => 20; }
sealed class C : INamed { public int Code() => 300; }

static class P
{
    static void Main(string[] args)
    {
        var shapes = new Shape[] { new Square { S = 3 }, new Rect { W = 2, H = 5 }, new Tri { B = 4, H = 3 }, new Square { S = 1 }, new BigSquare { S = 2 } };
        int total = 0;
        var each = new int[shapes.Length];
        for (int i = 0; i < shapes.Length; i++) { int a = shapes[i].Area(); each[i] = a; total += a; }
        Console.WriteLine("areas " + string.Join(",", each) + " total " + total);
        INamed[] named = [new A(), new B(), new C(), new B(), new A()];
        int codes = 0;
        foreach (var n in named) codes += n.Code();
        Console.WriteLine("codes " + codes);
    }
}
