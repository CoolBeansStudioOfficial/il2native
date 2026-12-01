// live: 0
// A cycle through an instance made at run time (shared canonical code): Node.Tag (an object) holds a Holder<Node> that no code names, and the holder's
// T field holds the node back. The plan made for __Canon must hold for every argument: the cycle is found and freed.
using System;

sealed class Holder<T> where T : class
{
    public T? Value;
    public void Set(T? v) { Value = v; }
}
sealed class Node
{
    public object? Tag;
    public int Id;
}

static class Program
{
    static void Main()
    {
        GC.KeepAlive(new Type[] { typeof(Node) });
        for (int i = 0; i < 3; i++)
        {
            var node = new Node { Id = i };
            var closed = typeof(Holder<>).MakeGenericType(Type.GetType("Node")!);
            var holder = Activator.CreateInstance(closed)!;
            closed.GetMethod("Set")!.Invoke(holder, new object[] { node });
            node.Tag = holder;
            Console.WriteLine(closed.Name + " " + ((Node)closed.GetField("Value")!.GetValue(holder)!).Id + " " + ReferenceEquals(((Node)closed.GetField("Value")!.GetValue(holder)!).Tag, holder));
        }
    }
}
