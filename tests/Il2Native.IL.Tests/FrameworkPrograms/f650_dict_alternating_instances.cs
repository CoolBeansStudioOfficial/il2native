// Generic dictionaries (docs/design/SHIFT-4.md 2.1): one shared method run for several made instances in turn, so each call
// finds another instance's dictionary than the last (the layout's one-entry cache misses), and every lookup kind of an
// instance method (typeof, a type test, a cast that fails, an array, a made instance inside made code) answers for the
// exact instance each time.
using System;
using System.Collections.Generic;

public interface IProbe { string Look(object o, int n); }
public sealed class Probe<T> : IProbe where T : class
{
    public string Look(object o, int n)
    {
        string s = typeof(T).Name + " " + (o is T) + " " + new T[n].GetType().Name + " " + new List<T>(n).GetType().Name;
        try { s += " " + ((T)o).GetType().Name; }
        catch (InvalidCastException e) { s += " " + e.GetType().Name; }
        return s + " " + typeof(Dictionary<string, T>).Name + "/" + typeof(Dictionary<string, T>).GetGenericArguments()[1].Name;
    }
}
public sealed class Apple { }
public sealed class Pear { }
public sealed class Plum { }

static class Program
{
    static void Main()
    {
        GC.KeepAlive(new Type[] { typeof(Apple), typeof(Pear), typeof(Plum) });
        var probes = new List<IProbe>();
        foreach (var name in new[] { "Apple", "Pear", "Plum" })
            probes.Add((IProbe)Activator.CreateInstance(typeof(Probe<>).MakeGenericType(Type.GetType(name)!))!);
        object[] values = { new Apple(), new Pear(), new Plum() };
        for (int round = 0; round < 3; round++)
            for (int i = 0; i < probes.Count; i++)
                Console.WriteLine(round + " " + probes[i].Look(values[(i + round) % 3], round + 1));
        int hits = 0;
        for (int k = 0; k < 3000; k++) if (probes[k % 3].Look(values[k % 2], 1).Contains("True")) hits++;
        Console.WriteLine(hits);
    }
}
