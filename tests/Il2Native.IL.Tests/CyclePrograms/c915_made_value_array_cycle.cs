// live: 0
// A made value array in a cycle without universal code (shift 4 piece C step 2): Array.CreateInstance of the program's struct makes a vector over
// the universal array; its elements hold nodes that hold the array (array -> element -> node -> array). SetValue replaces and clears elements,
// Array.Copy within the array and into a second one, Array.Clear and Clone run over cycle members; the arrays are dropped and every node is
// finalized once (the heap check at exit).
using System;

public sealed class Node { public static int Finalized; public object? Arr; public int Id; ~Node() { Finalized++; } public override string ToString() => "n" + Id; }
public struct Cell { public int K; public Node? N; public Node? M; public override string ToString() => K + ":" + (N?.ToString() ?? "-") + "," + (M?.ToString() ?? "-"); }

static class Program
{
    static string Row(Array a) { var s = ""; for (int i = 0; i < a.Length; i++) s += a.GetValue(i) + " "; return s.TrimEnd(); }

    static void Round(Type t, int r)
    {
        var a = Array.CreateInstance(t, 5);
        var b = Array.CreateInstance(t, 5);
        for (int i = 0; i < 5; i++) a.SetValue(new Cell { K = i, N = new Node { Arr = a, Id = 10 * r + i }, M = i % 2 == 0 ? new Node { Arr = b, Id = 100 + i } : null }, i);
        a.SetValue(null, 4);
        Array.Copy(a, 0, a, 1, 3);
        Array.Copy(a, b, 5);
        Array.Clear(a, 0, 1);
        var c = (Array)b.Clone();
        ((Cell)c.GetValue(2)!).N!.Arr = c;
        Console.WriteLine("a " + Row(a));
        Console.WriteLine("b " + Row(b));
        Console.WriteLine("c " + Row(c) + " " + (c.GetType() == a.GetType()));
    }

    static void Main()
    {
        GC.KeepAlive(typeof(Cell));
        var t = Type.GetType("Ce" + "ll")!;
        for (int r = 0; r < 3; r++) Round(t, r);
        GC.Collect();
        GC.WaitForPendingFinalizers();
        Console.WriteLine("finalized " + Node.Finalized);
    }
}
