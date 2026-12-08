// A store `_view = new View(this)` in a method of the container: the new object is fresh, and the container (`this`) is
// passed detached by every caller, but the view holds the container, so the store closes a cycle. The Owned store's Root
// case (Memory/OwnedStores.cs) must not prove it: the root has to be detached at the store, not only at the method's
// entry. Dictionary.Keys / Values and their KeyCollection are the library shape (f407, f433); here the program's own
// types, with a lazily made view, a view made twice and a view of a view. Every object is freed at the end.
// live: 0
using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;

sealed class View
{
    public readonly Box Owner;
    public View(Box owner) { Owner = owner; }
    public int Count => Owner.Items.Count;
}

sealed class Box
{
    public readonly List<int> Items = new();
    View? _view;
    View? _second;
    public View Lazy => _view ??= new View(this);
    [MethodImpl(MethodImplOptions.NoInlining)] public void Twice() { _second = new View(this); _second = new View(this); }
    public int Sum() { int s = 0; foreach (var i in Items) s += i; return s; }
}

sealed class Outer
{
    public Box Inner = new();
    Holder? _h;
    public Holder Hold() => _h ??= new Holder(this);
}

sealed class Holder { public readonly Outer O; public Holder(Outer o) { O = o; } }

static class P
{
    [MethodImpl(MethodImplOptions.NoInlining)]
    static int Run(int n)
    {
        var b = new Box();
        for (int i = 0; i < n; i++) b.Items.Add(i);
        int c = b.Lazy.Count + b.Lazy.Count;
        b.Twice();
        var o = new Outer();
        o.Inner.Items.Add(n);
        int h = o.Hold().O.Inner.Sum() + o.Inner.Lazy.Owner.Sum();
        return c + b.Sum() + h;
    }

    static void Main()
    {
        int t = 0;
        for (int i = 1; i <= 5; i++) t += Run(i);
        Console.WriteLine("total " + t);
    }
}
