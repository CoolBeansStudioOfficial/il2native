// live: 0
// Array.SetValue into an array of structs that hold references (lead 230647: Il2NativeArrays.SetBoxed's struct store is a linked store, per
// MEMORY-IR 5.3): each node holds its array and the array's struct element holds the node, a cycle built only through SetValue. Structs of one
// reference, of references between numbers, a Nullable of such a struct, SetValue(null) clearing an element (the cycle broken in the middle of a
// round) and an element overwritten by SetValue; every node's finalizer runs once the arrays go, as in .NET.
using System;

public sealed class Node
{
    public static int Finalized;
    public object? Arr;
    public int Id;
    ~Node() { Finalized++; }
}

public struct A1 { public Node? N; }
public struct A2 { public int Pad; public Node? N; public long More; public Node? M; }

static class Program
{
    static int Round(int i)
    {
        Array a = new A1[1 + i % 3];
        for (int k = 0; k < a.Length; k++) a.SetValue(new A1 { N = new Node { Arr = a, Id = k } }, k);
        Array b = new A2[2];
        for (int k = 0; k < b.Length; k++) b.SetValue(new A2 { Pad = k, N = new Node { Arr = b, Id = 10 + k }, More = i, M = new Node { Arr = b, Id = 20 + k } }, k);
        Array c = new A1?[2];
        c.SetValue(new A1 { N = new Node { Arr = c, Id = 30 } }, 0);
        c.SetValue(null, 1);
        // (an element cleared by SetValue(null), and one overwritten: each old node let go)
        b.SetValue(null, 1);
        a.SetValue(new A1 { N = new Node { Arr = a, Id = 40 } }, 0);
        int sum = ((A2)b.GetValue(0)!).N!.Id + ((A1)a.GetValue(0)!).N!.Id + ((A1?)c.GetValue(0))!.Value.N!.Id + (c.GetValue(1) == null ? 1 : 0);
        return sum;
    }

    static void Main()
    {
        int sum = 0;
        for (int i = 0; i < 12; i++) sum += Round(i);
        GC.Collect();
        GC.WaitForPendingFinalizers();
        Console.WriteLine("sum " + sum + " finalized " + Node.Finalized);
    }
}
