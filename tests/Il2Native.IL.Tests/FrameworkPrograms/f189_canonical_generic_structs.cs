// Shared generic structs (NativeAOT's shared canonical structs: the instantiation travels in the context the caller sets): Span<Holder<T>> over a made array, and
// List<Holder<T>> with Add, foreach (its struct enumerator) and ToArray inside shared code.
using System;
using System.Collections.Generic;

sealed class Holder<T> where T : class { public T? Value; }
sealed class Maker<T> where T : class
{
    public int Spans(int n)
    {
        var a = new Holder<T>[n];
        var s = new Span<Holder<T>>(a);
        for (int i = 0; i < s.Length; i++) s[i] = new Holder<T>();
        int c = 0;
        foreach (var h in a) if (h != null) c++;
        return s.Length * 100 + c;
    }
    public string Lists(int n)
    {
        var list = new List<Holder<T>>();
        for (int i = 0; i < n; i++) list.Add(new Holder<T>());
        int c = 0;
        foreach (var h in list) if (h != null) c++;
        var back = list.ToArray();
        return list.Count + " " + c + " " + back.Length + " " + back.GetType().Name + " " + (back.GetType() == typeof(Holder<T>[]));
    }
}
sealed class Apple { }
sealed class Pear { }

static class Program
{
    static void Main()
    {
        GC.KeepAlive(new Type[] { typeof(Apple), typeof(Pear) });
        foreach (var name in new[] { "Apple", "Pear" })
        {
            var maker = Activator.CreateInstance(typeof(Maker<>).MakeGenericType(Type.GetType(name)!))!;
            var mt = maker.GetType();
            Console.WriteLine(mt.GetMethod("Spans")!.Invoke(maker, new object[] { 4 }));
            Console.WriteLine(mt.GetMethod("Lists")!.Invoke(maker, new object[] { 5 }));
        }
    }
}
