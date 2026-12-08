// Guarded devirtualization's arm merge (Ir/GuardedDevirt.cs): a second virtual call in the same block on the same
// receiver joins the first call's chain of type tests (the class is known after the first test). A call on another
// receiver is not merged: its class is its own.
// IL2NATIVE_ARM_MERGE_BREAK=1 (the rule broken: any receiver is merged) calls the second shape's method by the first
// shape's class: the module no longer runs as .NET does.
using System;

abstract class Shape { public abstract int Area(); public abstract int Sides(); }
sealed class Square : Shape { public int S; public override int Area() => S * S; public override int Sides() => 4; }
sealed class Rect : Shape { public int W, H; public override int Area() => W * H; public override int Sides() => 40; }
sealed class Tri : Shape { public int B, H; public override int Area() => B * H / 2; public override int Sides() => 300; }

static class P
{
    static void Main(string[] args)
    {
        var shapes = new Shape[] { new Square { S = 3 }, new Rect { W = 2, H = 5 }, new Tri { B = 4, H = 3 }, new Square { S = 1 } };
        int n = shapes.Length;
        var each = new int[n];
        for (int i = 0; i < n; i++) each[i] = shapes[i].Area() * 1000 + shapes[n - 1 - i].Sides() + shapes[i].Sides() * 7;
        Console.WriteLine("each " + string.Join(",", each) + " " + args.Length);
    }
}
