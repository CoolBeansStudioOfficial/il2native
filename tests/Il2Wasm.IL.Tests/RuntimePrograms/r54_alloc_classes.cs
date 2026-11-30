// Allocation by size class (the shipped build: a `new` of a known size goes to the class function of that size, Lower/AllocClasses.cs):
// a block taken again after it was freed is clear, its header and fields are the new object's, the objects of every size
// are distinct and keep what was written, in a loop that frees and takes again and one that keeps what it takes.
using System;
using System.Collections.Generic;

class A1 { public int X; }
class A2 { public long X; public int Y; }
class A3 { public long X, Y, Z; public byte B; }
class A4 { public long P, Q, R, S, T; public double D; public string? Name; }
class A5 { public int I0, I1, I2, I3, I4, I5, I6, I7, I8, I9, I10, I11, I12, I13, I14, I15, I16, I17, I18, I19; }
class A6 : A3 { public long More; public object? Link; }

static class Program
{
    static int Dirty<T>(T o) where T : class => o == null ? -1 : 0;

    static long Sum1(int n)
    {
        long s = 0;
        for (int i = 0; i < n; i++)
        {
            var a = new A1();
            s += a.X; a.X = i + 1; s += a.X;
        }
        return s;
    }

    static long Sum2(int n)
    {
        long s = 0;
        for (int i = 0; i < n; i++)
        {
            var a = new A2();
            s += a.X + a.Y; a.X = -i; a.Y = i; s += a.X + a.Y + 3;
        }
        return s;
    }

    static long Sum3(int n)
    {
        long s = 0;
        for (int i = 0; i < n; i++)
        {
            var a = new A3();
            s += a.X + a.Y + a.Z + a.B; a.X = a.Y = a.Z = i + 7; a.B = 255; s += a.X + a.Y + a.Z + a.B;
        }
        return s;
    }

    static long Sum4(int n)
    {
        long s = 0;
        for (int i = 0; i < n; i++)
        {
            var a = new A4();
            s += a.P + a.Q + a.R + a.S + a.T + (long)a.D + (a.Name == null ? 1 : 100);
            a.P = a.Q = a.R = a.S = a.T = i; a.D = 1.5; a.Name = "n" + (i & 3);
        }
        return s;
    }

    static long Sum5(int n)
    {
        long s = 0;
        for (int i = 0; i < n; i++)
        {
            var a = new A5();
            s += a.I0 + a.I7 + a.I13 + a.I19;
            a.I0 = a.I7 = a.I13 = a.I19 = -1;
        }
        return s;
    }

    static long Sum6(int n)
    {
        long s = 0;
        for (int i = 0; i < n; i++)
        {
            var a = new A6();
            s += a.X + a.Y + a.Z + a.More + (a.Link == null ? 1 : 100);
            a.X = 5; a.More = 9; a.Link = a;
        }
        return s;
    }

    static void Main()
    {
        Console.WriteLine(Sum1(5000));
        Console.WriteLine(Sum2(5000));
        Console.WriteLine(Sum3(5000));
        Console.WriteLine(Sum4(5000));
        Console.WriteLine(Sum5(5000));
        Console.WriteLine(Sum6(5000));
        // kept: distinct objects that keep their fields, then freed and taken again clear
        var keep = new List<object>();
        for (int round = 0; round < 3; round++)
        {
            keep.Clear();
            for (int i = 0; i < 300; i++)
            {
                var a = new A2 { X = i, Y = -i }; var b = new A3 { X = i * 2, B = (byte)i }; var c = new A1 { X = i };
                keep.Add(a); keep.Add(b); keep.Add(c);
            }
            long t = 0;
            for (int i = 0; i < keep.Count; i += 3)
            {
                var a = (A2)keep[i]; var b = (A3)keep[i + 1]; var c = (A1)keep[i + 2];
                t += a.X + a.Y + b.X + b.B + c.X + (ReferenceEquals(keep[i], keep[i + 1]) ? 1000000 : 0);
            }
            Console.WriteLine(t);
        }
        Console.WriteLine(Dirty(new A5()) + Dirty(new A1()));
    }
}
