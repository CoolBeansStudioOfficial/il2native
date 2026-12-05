// Generic dictionaries: many made instances of one template (more than the dictionary table's first size), each asked
// again after all were made, and two templates whose methods share nothing; a made instance's dictionary is its own.
using System;
using System.Collections.Generic;

public interface INamed { string Name(); string Pair(); bool Is(object o); }
public sealed class Named<T> : INamed where T : class
{
    public string Name() => typeof(T).Name;
    public string Pair() => typeof(KeyValuePair<T, string>).GetGenericArguments()[0].Name;
    public bool Is(object o) => o is T;
}
public sealed class Other<T> : INamed where T : class
{
    public string Name() => "other " + new T[1].GetType().Name;
    public string Pair() => typeof(List<T>).GetGenericArguments()[0].Name;
    public bool Is(object o) => o is List<T>;
}
public class C0 { } public class C1 { } public class C2 { } public class C3 { } public class C4 { } public class C5 { }
public class C6 { } public class C7 { } public class C8 { } public class C9 { } public class C10 { } public class C11 { }
public class C12 { } public class C13 { } public class C14 { } public class C15 { } public class C16 { } public class C17 { }
public class C18 { } public class C19 { } public class C20 { } public class C21 { } public class C22 { } public class C23 { }

static class Program
{
    static void Main()
    {
        var types = new Type[] { typeof(C0), typeof(C1), typeof(C2), typeof(C3), typeof(C4), typeof(C5), typeof(C6), typeof(C7), typeof(C8), typeof(C9), typeof(C10), typeof(C11),
            typeof(C12), typeof(C13), typeof(C14), typeof(C15), typeof(C16), typeof(C17), typeof(C18), typeof(C19), typeof(C20), typeof(C21), typeof(C22), typeof(C23) };
        var all = new List<INamed>();
        foreach (var t in types)
        {
            all.Add((INamed)Activator.CreateInstance(typeof(Named<>).MakeGenericType(Type.GetType(t.Name)!))!);
            all.Add((INamed)Activator.CreateInstance(typeof(Other<>).MakeGenericType(Type.GetType(t.Name)!))!);
        }
        foreach (var n in all) Console.Write(n.Name() + ":" + n.Pair() + " ");
        Console.WriteLine();
        object c7 = new C7(), arr = new List<C7>();
        int yes = 0;
        for (int r = 0; r < 4; r++) foreach (var n in all) { if (n.Is(c7)) yes++; if (n.Is(arr)) yes += 100; }
        Console.WriteLine(yes);
        for (int i = all.Count - 1; i >= 0; i -= 7) Console.Write(all[i].Name() + " ");
        Console.WriteLine();
    }
}
