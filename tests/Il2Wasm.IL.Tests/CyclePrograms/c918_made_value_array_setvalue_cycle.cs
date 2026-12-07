// live: 0
// A cycle built only with Array.SetValue into a made value array (the universal array, shift 4 piece C step 2; lead 230647: SetValue's struct
// store is a linked store, here by the element's descriptor, DynTypes.UnivAssign): each node holds its array and the array's element holds the
// node, through structs of one reference and of two between numbers; SetValue(null) clears an element and SetValue overwrites one. Nothing else
// touches the arrays (no Array.Copy, Clear or Clone, whose linked moves would join the group). Every node's finalizer runs, as in .NET.
using System;

public sealed class Node { public static int Finalized; public object? Arr; public int Id; ~Node() { Finalized++; } }
public struct One { public Node? N; }
public struct Two { public int K; public Node? N; public long L; public Node? M; }

static class Program
{
    static int Round(Type one, Type two, int i)
    {
        var a = Array.CreateInstance(one, 1 + i % 3);
        for (int k = 0; k < a.Length; k++) a.SetValue(new One { N = new Node { Arr = a, Id = k } }, k);
        var b = Array.CreateInstance(two, 2);
        for (int k = 0; k < 2; k++) b.SetValue(new Two { K = k, N = new Node { Arr = b, Id = 10 + k }, L = i, M = new Node { Arr = b, Id = 20 + k } }, k);
        b.SetValue(null, 1);
        a.SetValue(new One { N = new Node { Arr = a, Id = 40 } }, 0);
        return ((Two)b.GetValue(0)!).N!.Id + ((One)a.GetValue(0)!).N!.Id + (((Two)b.GetValue(1)!).N == null ? 1 : 0);
    }

    static void Main(string[] args)
    {
        GC.KeepAlive(new Type[] { typeof(One), typeof(Two) });
        var one = Type.GetType("On" + "e".Substring(args.Length))!;
        var two = Type.GetType("Tw" + "o".Substring(args.Length))!;
        int sum = 0;
        for (int i = 0; i < 12; i++) sum += Round(one, two, i);
        GC.Collect();
        GC.WaitForPendingFinalizers();
        Console.WriteLine("sum " + sum + " finalized " + Node.Finalized);
    }
}
