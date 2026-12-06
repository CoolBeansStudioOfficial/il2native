// live: 0
// A cycle through a box made from universal storage: a made Holder<Pair> boxes its struct (the box's layout from the
// descriptor), the box is kept in an object field of a node the struct refers to, and the holder keeps the node. Unboxing the
// box back into the holder copies the references in it once more; the whole group is freed at once.
using System;

public struct Pair { public object? Ref; public int N; }
public sealed class Holder<T>
{
    public T Value = default!;
    public object? Boxed;
    public void Box() { Boxed = Value; }
    public void Unbox() { Value = (T)Boxed!; }
}
public sealed class Node { public object? Keep; public int Id; }

static class Program
{
    static string Name(string s) => new string(s.ToCharArray());
    static void Main()
    {
        GC.KeepAlive(new Type[] { typeof(Pair) });
        var closed = typeof(Holder<>).MakeGenericType(Type.GetType(Name("Pair"))!);
        for (int i = 0; i < 2; i++)
        {
            var node = new Node { Id = i };
            var holder = Activator.CreateInstance(closed)!;
            closed.GetField("Value")!.SetValue(holder, new Pair { Ref = node, N = 7 + i });
            closed.GetMethod("Box")!.Invoke(holder, null);
            node.Keep = closed.GetField("Boxed")!.GetValue(holder);
            closed.GetMethod("Unbox")!.Invoke(holder, null);
            var p = (Pair)node.Keep!;
            Console.WriteLine(((Node)p.Ref!).Id + " " + p.N + " " + ReferenceEquals(((Pair)closed.GetField("Value")!.GetValue(holder)!).Ref, node));
            node.Keep = holder;
        }
    }
}
