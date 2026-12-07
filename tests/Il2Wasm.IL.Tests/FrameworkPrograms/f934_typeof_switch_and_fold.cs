// E4b: typeof compared as a value and used as data: a switch over a type by ==, a static field and an array of type objects
// (stored and read back: counted values whose count is -1), and IL2WASM_NO_RT_PREALLOC's call form against the data form.
// typeof-no-call: Program.Classify, Program.Main
using System;
using System.Runtime.CompilerServices;

class Cat { }
class Dog { }
struct Pair { public int A, B; }

static class Program
{
    static readonly Type s_cat = typeof(Cat);
    static Type[] s_known = [typeof(Cat), typeof(Dog), typeof(Pair), typeof(int), typeof(string), typeof(int*), typeof(Pair[])];

    [MethodImpl(MethodImplOptions.NoInlining)]
    static object Make(int k) => k switch { 0 => new Cat(), 1 => new Dog(), 2 => new Pair(), 3 => 7, 4 => "s", _ => new Pair[2] };

    [MethodImpl(MethodImplOptions.NoInlining)]
    static string Classify(object o)
    {
        var t = o.GetType();
        if (t == typeof(Cat)) return "cat";
        if (t == typeof(Dog)) return "dog";
        if (t == typeof(Pair)) return "pair";
        if (t == typeof(int)) return "int";
        if (t == typeof(Pair[])) return "pairs";
        return "other " + t.Name;
    }

    static void Main()
    {
        for (int k = 0; k < 6; k++) Console.WriteLine(k + ": " + Classify(Make(k)) + " " + Array.IndexOf(s_known, Make(k).GetType()));
        Console.WriteLine("static: " + ReferenceEquals(s_cat, typeof(Cat)) + " " + ReferenceEquals(s_cat, Make(0).GetType()));
        var copy = (Type[])s_known.Clone();
        s_known = null!;
        GC.Collect();
        Console.WriteLine("copy: " + ReferenceEquals(copy[1], typeof(Dog)) + " " + copy[5] + " " + copy[6].Name + " " + copy.Length);
        Type? local = typeof(Dog);
        for (int i = 0; i < 1000; i++) local = (i & 1) == 0 ? typeof(Cat) : typeof(Dog);
        Console.WriteLine("loop: " + local!.Name + " " + ReferenceEquals(local, Make(1).GetType()));
    }
}
