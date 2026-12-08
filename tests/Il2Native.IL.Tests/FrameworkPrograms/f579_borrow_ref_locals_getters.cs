// Values that had no path and were counted ("Generic"): a reference read through a
// `ref` local (`ref var slot = ref h.Tag; var t = slot;`, `ref var e = ref arr[i]; var t = e.Tag;`) and a getter's result
// (`h.Item`, a getter returning a field, `h.Inner.Item`, `list[i]`) are borrows of the field or element they read, with
// that path. Each is used after a store that frees what it read (it must have kept its count) and after a store that does
// not (it may borrow). IL2NATIVE_NO_REF_LOCAL_BORROWS=1 / IL2NATIVE_NO_RESULT_PATHS=1: counted, as before.
// IL2NATIVE_REF_LOCAL_BORROWS_BREAK=1 / IL2NATIVE_RESULT_PATHS_BREAK=1 (such a borrow names no key, so the store that
// frees what it read does not end it) read freed memory.
using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;

sealed class Box { public long V; public Box(long v) { V = v; } }
sealed class Holder
{
    public Box Tag; public Holder Inner;
    public Holder(long v) { Tag = new Box(v); }
    public Box Item { [MethodImpl(MethodImplOptions.NoInlining)] get => Tag; }
    public Box DeepItem { [MethodImpl(MethodImplOptions.NoInlining)] get => Inner.Tag; }
}

static class Program
{
    static Box[] s_keep = new Box[48];
    static void Churn(int k) { for (int i = 0; i < s_keep.Length; i++) s_keep[i] = new Box(k * 1000 + i); }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static long RefField(Holder h, Holder other)
    {
        ref Box slot = ref h.Tag;
        var t = slot;
        other.Tag = new Box(-1);
        Churn(1);
        long s = t.V;
        var u = slot;
        h.Tag = new Box(-2);
        Churn(2);
        return s * 100 + u.V;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static long RefElem(Holder[] arr, int i, int j)
    {
        ref Holder e = ref arr[i];
        var t = e.Tag;
        arr[j] = new Holder(-3);
        Churn(3);
        return t.V;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static long RefElemTag(Box[] arr, int i, int j)
    {
        ref Box e = ref arr[i];
        var t = e;
        arr[j] = new Box(-4);
        Churn(4);
        return t.V;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static long Getter(Holder h, Holder other)
    {
        var t = h.Item;
        other.Tag = new Box(-5);
        Churn(5);
        long s = t.V;
        var u = h.Item;
        h.Tag = new Box(-6);
        Churn(6);
        return s * 100 + u.V;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static long DeepGetter(Holder h, Holder inner)
    {
        var t = h.DeepItem;
        inner.Tag = new Box(-7);
        Churn(7);
        return t.V;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static long ListGetter(List<Box> l, int i, int j)
    {
        var t = l[i];
        l[j] = new Box(-8);
        Churn(8);
        return t.V;
    }

    static int Main()
    {
        var a = new Holder(1); var b = new Holder(2);
        Console.WriteLine("ref field " + RefField(a, b) + " " + a.Tag.V + " " + b.Tag.V);
        var arr = new[] { new Holder(10), new Holder(11) };
        Console.WriteLine("ref elem " + RefElem(arr, 0, 1) + " " + RefElem(arr, 0, 0) + " " + arr[0].Tag.V);
        var boxes = new[] { new Box(20), new Box(21) };
        Console.WriteLine("ref elem tag " + RefElemTag(boxes, 0, 1) + " " + RefElemTag(boxes, 1, 1) + " " + boxes[1].V);
        var c = new Holder(3); var d = new Holder(4);
        Console.WriteLine("getter " + Getter(c, d) + " " + Getter(c, c));
        var e = new Holder(5) { Inner = new Holder(6) };
        Console.WriteLine("deep " + DeepGetter(e, new Holder(7)) + " " + DeepGetter(e, e.Inner) + " " + e.Inner.Tag.V);
        var l = new List<Box> { new Box(30), new Box(31) };
        Console.WriteLine("list " + ListGetter(l, 0, 1) + " " + ListGetter(l, 0, 0) + " " + l[0].V);
        Console.WriteLine("keep " + s_keep[47].V);
        return 0;
    }
}
