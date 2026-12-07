// live: 0
// Cycles through multi-dimensional arrays of a struct made at run time (STATUS 13, work/shift-4-md-values): each node holds its Pt[,] and
// the array's struct element holds the node, a cycle built only by SetValue; others moved by Array.Copy into a second array, cut by
// Array.Clear, and copied by Clone. Every node's finalizer runs once the arrays go, as in .NET. Then a freed md value array's space is
// reused by one of another element type and rank.
using System;

public sealed class Node
{
    public static int Finalized;
    public object? Arr;
    public int Id;
    ~Node() { Finalized++; }
}

public struct Pt { public int X; public Node? N; }
public struct Wide { public long A; public Node? N; public double B; }

static class Program
{
    static string Name(string s) => new string(s.ToCharArray());

    static int Round(int i, Type pt, Type wide)
    {
        int sum = 0;
        var a = Array.CreateInstance(pt, 2, 2);
        for (int k = 0; k < 4; k++) a.SetValue(new Pt { X = k, N = new Node { Arr = a, Id = k } }, k / 2, k % 2);
        sum += ((Pt)a.GetValue(1, 1)!).N!.Id;

        var b = Array.CreateInstance(pt, 4, 1);
        Array.Copy(a, b, 4);
        // (b's elements now hold a's nodes; each node holds a)
        sum += ((Pt)b.GetValue(2, 0)!).N!.Id;

        var c = (Array)a.Clone();
        ((Pt)c.GetValue(0, 1)!).N!.Arr = c;
        sum += ((Pt)c.GetValue(0, 0)!).N!.Id;

        var w = Array.CreateInstance(wide, 1, 2, 2);
        for (int k = 0; k < 4; k++) w.SetValue(new Wide { A = i, N = new Node { Arr = w, Id = 50 + k }, B = k }, 0, k / 2, k % 2);
        if (i % 2 == 0) Array.Clear(w, 1, 2);
        sum += ((Wide)w.GetValue(0, 1, 1)!).N!.Id;
        return sum;
    }

    static void Reuse(Type wide)
    {
        // a freed md value array's space taken by one of another element and rank
        for (int i = 0; i < 20; i++)
        {
            var x = Array.CreateInstance(typeof(double), 3, 3);
            x.SetValue(1.5 * i, 2, 2);
            var y = Array.CreateInstance(wide, 2, 1, 1);
            y.SetValue(new Wide { A = i, B = (double)x.GetValue(2, 2)! }, 1, 0, 0);
            if (((Wide)y.GetValue(1, 0, 0)!).B != 1.5 * i || ((Wide)y.GetValue(0, 0, 0)!).N != null) Console.WriteLine("reuse wrong " + i);
        }
    }

    static void Main()
    {
        var pt = Type.GetType(Name("Pt"))!;
        var wide = Type.GetType(Name("Wide"))!;
        int sum = 0;
        for (int i = 0; i < 10; i++) sum += Round(i, pt, wide);
        Reuse(wide);
        GC.Collect();
        GC.WaitForPendingFinalizers();
        Console.WriteLine("sum " + sum + " finalized " + Node.Finalized);
    }
}
