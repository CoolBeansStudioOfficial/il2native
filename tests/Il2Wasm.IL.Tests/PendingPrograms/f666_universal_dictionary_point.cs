// PENDING (not run by the suite): Dictionary<string, Point> made at run time over a struct holding a reference (docs/design/SHIFT-4.md
// piece B's tests). It needs a two-parameter template Dictionary<__Canon,__UniversalCanon>, universal values of generic structs over
// __UniversalCanon (Entry<TKey,TValue>, KeyValuePair) and made arrays of them. Today: PlatformNotSupportedException at MakeGenericType.
// The universal Dictionary code stores, finds, overwrites and removes values whose string field is counted; enumeration copies each pair out.
using System;
using System.Collections;
using System.Collections.Generic;
public struct Point { public int X; public string Tag; public Point(int x, string t) { X = x; Tag = t; } public override string ToString() => $"{Tag}@{X}"; }
static class Program
{
    static string Name(string s) => new string(s.ToCharArray());
    static void Main()
    {
        GC.KeepAlive(new Type[] { typeof(Point) });
        var t = typeof(Dictionary<,>).MakeGenericType(typeof(string), Type.GetType(Name("Point"))!);
        var d = (IDictionary)Activator.CreateInstance(t)!;
        for (int i = 0; i < 20; i++) d[Name("k" + i)] = new Point(i, Name("p" + i));
        d[Name("k3")] = new Point(33, Name("again"));
        d.Remove(Name("k5"));
        Console.WriteLine($"{d.Count} {d[Name("k3")]} {d.Contains("k5")} {d[Name("k19")]}");
        int sum = 0;
        foreach (DictionaryEntry e in d) sum += ((Point)e.Value!).X;
        Console.WriteLine(sum);
        Console.WriteLine(t.Name + " " + d.GetType().GetGenericArguments()[1].Name);
        try { d[Name("k1")] = "wrong"; } catch (ArgumentException ex) { Console.WriteLine(ex.GetType().Name); }
    }
}
