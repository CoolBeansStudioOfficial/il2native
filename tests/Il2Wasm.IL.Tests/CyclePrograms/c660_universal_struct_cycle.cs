// live: 0
// A cycle through universal shared code (docs/design/SHIFT-4.md 2.2): Holder<Pair> is made at run time over a struct, so its T
// field is universal storage laid out from the struct's descriptor. The struct's reference field holds the node that holds the
// holder back. The plan made for __UniversalCanon must count the reference inside the struct: the cycle is found and freed.
using System;

public struct Pair { public object? Ref; public int N; public string? Tag; }
public interface IGet<T> { T Get(); void Put(T v); }
public sealed class Holder<T> : IGet<T>
{
    public T Value = default!;
    public T Get() => Value;
    public void Put(T v) { Value = v; }
}
public sealed class Node { public object? Tag; public int Id; }

static class Program
{
    static string Name(string s) => new string(s.ToCharArray());
    static void Main()
    {
        GC.KeepAlive(new Type[] { typeof(Pair) });
        var closed = typeof(Holder<>).MakeGenericType(Type.GetType(Name("Pair"))!);
        for (int i = 0; i < 3; i++)
        {
            var node = new Node { Id = i };
            var holder = (IGet<Pair>)Activator.CreateInstance(closed)!;
            holder.Put(new Pair { Ref = node, N = i * 10, Tag = Name("t" + i) });
            node.Tag = holder;
            var back = holder.Get();
            Console.WriteLine(closed.Name + " " + ((Node)back.Ref!).Id + " " + back.N + " " + back.Tag + " " + ReferenceEquals(((Node)back.Ref!).Tag, holder));
        }
    }
}
