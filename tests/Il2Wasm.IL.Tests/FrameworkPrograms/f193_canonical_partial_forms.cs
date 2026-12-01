// Partly canonical forms (NativeAOT's specific canonical forms: Dictionary<__Canon,int>, KeyValuePair<__Canon,int>, ValueTuple<__Canon,int>) and a generic method of a shared struct
// (two contexts chained in one record), inside shared code.
using System;
using System.Collections.Generic;

struct Pairing<U> where U : class
{
    public string Name<V>() where V : class => typeof(U).Name + "+" + typeof(V).Name;
}
sealed class Holder<T> where T : class { public T? Value; }
sealed class Maker<T> where T : class
{
    public string Pairs()
    {
        var kv = new KeyValuePair<Holder<T>, int>(new Holder<T>(), 5);
        var vt = (new Holder<T>(), 7);
        return (kv.Key != null) + " " + kv.Value + " " + (vt.Item1 != null) + " " + vt.Item2 + " " + kv.GetType().GetGenericArguments()[0].Name;
    }
    public string Dict(int n)
    {
        var d = new Dictionary<Holder<T>, int>();
        var keys = new List<Holder<T>>();
        for (int i = 0; i < n; i++) { var h = new Holder<T>(); keys.Add(h); d.Add(h, i * 10); }
        int sum = 0, seen = 0;
        foreach (var p in d) { sum += p.Value; if (p.Key != null) seen++; }
        d.TryGetValue(keys[n - 1], out int last);
        return d.Count + " " + sum + " " + seen + " " + last + " " + d.ContainsKey(new Holder<T>());
    }
    public string Generic() => new Pairing<Holder<T>>().Name<T>();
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
            Console.WriteLine(mt.GetMethod("Pairs")!.Invoke(maker, null));
            Console.WriteLine(mt.GetMethod("Dict")!.Invoke(maker, new object[] { 4 }));
            Console.WriteLine(mt.GetMethod("Generic")!.Invoke(maker, null));
        }
    }
}
