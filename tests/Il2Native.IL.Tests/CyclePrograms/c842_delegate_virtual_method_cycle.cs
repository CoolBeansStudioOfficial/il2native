// live: 0
// B8 (SHIFT-5.md 2.9, C4): delegates over virtual methods (newobj D(x, ldvirtftn m)), which the delegate model now indexes by
// m's implementations. A Shape holds a Func<int, bool> over its own override of Contains, and an Action over its virtual
// Grow (each a cycle through the delegate's target); subclasses override both. Each round's shapes are freed with their
// group, and each delegate runs the override of its target's type, as .NET's.
using System;
using System.Collections.Generic;

class Tracked
{
    public static int Live;
    public Tracked() { Live++; }
    ~Tracked() { Live--; }
}

abstract class Shape : Tracked
{
    public int Size;
    public Func<int, bool>? Test;
    public Action? Bump;
    public Shape? Peer;
    public abstract bool Contains(int x);
    public virtual void Grow() { Size += 1; }
    public void Wire() { Test = Contains; Bump = Grow; }
}

class Line : Shape { public override bool Contains(int x) => x >= 0 && x < Size; }
class Square : Shape
{
    public override bool Contains(int x) => x >= 0 && x < Size * Size;
    public override void Grow() { Size += 2; }
}
sealed class Dot : Square { public override bool Contains(int x) => x == Size; }

static class Program
{
    static int Round(int r)
    {
        var shapes = new List<Shape> { new Line { Size = 3 + r }, new Square { Size = 2 }, new Dot { Size = r }, new Line { Size = 1 } };
        foreach (var s in shapes) s.Wire();
        for (int i = 0; i < shapes.Count; i++) shapes[i].Peer = shapes[(i + 1) % shapes.Count];
        int sum = 0;
        foreach (var s in shapes)
        {
            s.Bump!();
            for (int x = 0; x < 12; x++) if (s.Test!(x)) sum += x + 1;
        }
        return sum;
    }

    static void Main()
    {
        long total = 0;
        for (int r = 0; r < 12; r++)
        {
            total = total * 3 + Round(r);
            if (r % 4 == 3)
            {
                for (int i = 0; i < 3; i++) { GC.Collect(); GC.WaitForPendingFinalizers(); }
                Console.WriteLine(r + ": " + Tracked.Live + " live, " + total);
            }
        }
    }
}
