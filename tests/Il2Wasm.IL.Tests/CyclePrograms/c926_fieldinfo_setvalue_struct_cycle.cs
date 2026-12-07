// live: 0
// FieldInfo.SetValue of a struct field that holds a reference (lead 230647: every runtime path that writes a struct with references into a slot
// that may be a group's member links each reference): a holder's struct field set by reflection to a value whose node holds the holder, a cycle
// built only through FieldInfo.SetValue; then a class field and a struct field of a boxed struct set the same way. Every finalizer runs, as in .NET.
using System;
using System.Reflection;

public sealed class Node
{
    public static int Finalized;
    public object? Back;
    public int Id;
    ~Node() { Finalized++; }
}

public struct Pair { public int A; public Node? N; }
public sealed class Holder { public Pair P; public Node? Direct; }
public struct Outer { public Pair Inner; public object? Self; }

static class Program
{
    static int Round(int i, FieldInfo p, FieldInfo direct, FieldInfo inner)
    {
        var h = new Holder();
        p.SetValue(h, new Pair { A = i, N = new Node { Back = h, Id = i } });
        direct.SetValue(h, new Node { Back = h, Id = 100 + i });
        // (a boxed struct whose field is set by reflection: the box holds the node, the node the box)
        object box = new Outer();
        inner.SetValue(box, new Pair { A = 1, N = new Node { Back = box, Id = 200 + i } });
        return h.P.N!.Id + h.Direct!.Id + ((Outer)box).Inner.N!.Id;
    }

    static void Main()
    {
        var p = typeof(Holder).GetField("P")!;
        var direct = typeof(Holder).GetField("Direct")!;
        var inner = typeof(Outer).GetField("Inner")!;
        int sum = 0;
        for (int i = 0; i < 10; i++) sum += Round(i, p, direct, inner);
        GC.Collect();
        GC.WaitForPendingFinalizers();
        Console.WriteLine("sum " + sum + " finalized " + Node.Finalized);
    }
}
