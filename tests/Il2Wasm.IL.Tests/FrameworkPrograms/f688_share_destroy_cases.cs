// rt.destroy has one case per class of identical bodies (docs/design/SHIFT-4.md 2.4, piece D): the exact instances of one generic
// type over reference types release and free alike, so their type ids branch to one case. Objects of many such instances, chains,
// arrays and boxes are let go in every order; what each release reaches is released once (checked builds count every object).
using System;
using System.Collections.Generic;

public sealed class A { public int V; } public sealed class B { public int V; } public sealed class C { public int V; }
public sealed class Node<T> { public T Value; public Node<T> Next; public Node(T v, Node<T> n) { Value = v; Next = n; } }
public sealed class Pair<T, U> { public T First; public U Second; public object Tag; }
public class Shelf<T> { public T[] Items = new T[4]; public List<T> More = new(); public string Name = "shelf"; }
public sealed class Shelf2<T> : Shelf<T> { public Shelf<T> Inner; }
public struct Cell<T> { public T Value; public string Note; }

static class Program
{
    static int Chain<T>(Func<int, T> mk, int n)
    {
        Node<T> head = null;
        for (int i = 0; i < n; i++) head = new Node<T>(mk(i), head);
        int c = 0; for (var p = head; p != null; p = p.Next) c++;
        return c;
    }

    static int Shelves<T>(Func<int, T> mk)
    {
        var s = new Shelf2<T> { Inner = new Shelf<T>() };
        for (int i = 0; i < 4; i++) { s.Items[i] = mk(i); s.Inner.More.Add(mk(i + 10)); }
        var p = new Pair<T, Shelf<T>> { First = mk(99), Second = s, Tag = new Cell<T> { Value = mk(5), Note = "n" } };
        object boxed = new Cell<T> { Value = mk(7), Note = "b" };
        var cells = new Cell<T>[3]; cells[1] = (Cell<T>)boxed;
        int r = s.Items.Length + s.Inner.More.Count + (p.Tag is Cell<T> cc && cc.Note == "n" ? 1 : 0) + (cells[1].Note == "b" ? 1 : 0);
        p.Second = null; s = null;
        return r;
    }

    static void Main()
    {
        int t = 0;
        t += Chain(i => new A { V = i }, 1000) + Chain(i => new B { V = i }, 500) + Chain(i => new C { V = i }, 200) + Chain(i => "s" + i, 100);
        t += Shelves(i => new A { V = i }) + Shelves(i => new B { V = i }) + Shelves(i => new C { V = i }) + Shelves(i => "x" + i);
        var mixed = new List<object> { new Node<A>(new A(), null), new Pair<B, C> { First = new B(), Second = new C() }, new Shelf<string>(), new Pair<C, B>() };
        mixed.Reverse(); mixed.RemoveAt(1); t += mixed.Count;
        Console.WriteLine(t);
    }
}
