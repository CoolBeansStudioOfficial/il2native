// Type.GetType of array names (shift 4 piece C, design-lead-4's ruling 2026-12-06 023149): a vector `[]`, a rank-1 array that is not a vector `[*]`,
// ranks 2 and 5, jagged both ways, by-refs, a nested class's arrays, CoreLib's types, assembly-qualified names (this assembly's, built at run time,
// and System.Private.CoreLib's) and malformed names, which give null; each type's FullName, IsArray, IsSZArray, rank and element, and an instance made
// from it for a class the program names only by these strings. Type.GetType is a rank-taking creator: a constant name gives its own ranks, a
// computed one every rank (the last part).
using System;

public sealed class Plum { public int N; public override string ToString() => "plum" + N; }
public sealed class Outer { public sealed class Inner { } }

static class Program
{
    static void Try(string what, Func<object?> f)
    {
        try { Console.WriteLine(what + ": " + (f() ?? "null")); }
        catch (Exception e)
        {
            int cut = e.Message.IndexOf(" from assembly", StringComparison.Ordinal);
            Console.WriteLine(what + ": " + e.GetType().Name + ": " + (cut < 0 ? e.Message : e.Message.Substring(0, cut)));
        }
    }

    static void Show(string name, Type? t)
    {
        if (t == null) { Console.WriteLine(name + " -> null"); return; }
        var s = name + " -> " + t.FullName + " array " + t.IsArray + " sz " + t.IsSZArray + " byref " + t.IsByRef;
        if (t.IsArray) s += " rank " + t.GetArrayRank();
        if (t.HasElementType) s += " of " + t.GetElementType()!.FullName;
        Console.WriteLine(s);
    }

    static void Made(Type t)
    {
        int rank = t.GetArrayRank();
        var lengths = new int[rank];
        for (int d = 0; d < rank; d++) lengths[d] = 2;
        var a = Array.CreateInstanceFromArrayType(t, lengths);
        var idx = new int[rank];
        idx[rank - 1] = 1;
        var e = t.GetElementType()!;
        object? v = e == typeof(Plum) ? new Plum { N = rank } : e == typeof(string) ? "s" + rank : null;
        if (v != null) a.SetValue(v, idx);
        Console.WriteLine(a.GetType() + " length " + a.Length + " [" + string.Join(",", idx) + "] " + (a.GetValue(idx) ?? "null") + " is object[] " + (a is object[]));
    }

    static void Main(string[] args)
    {
        GC.KeepAlive(new Type[] { typeof(Outer.Inner) });
        string[] names =
        {
            "Plum", "Plum[]", "Plum[*]", "Plum[,]", "Plum[,,,,]", "Plum[][,,]", "Plum[,][]", "Plum&", "Plum[,]&",
            "Outer+Inner[]", "Outer+Inner[,]",
            "System.String[]", "System.String[*]", "System.Object[,,]",
            "System.String[,], System.Private.CoreLib",
            "Plum[", "Plum[1]", "Plum[*,*]", "NoSuch[]", "Plum[]]",
        };
        foreach (var n in names) Show(n, Type.GetType(n));
        // (instances of the resolved array types)
        foreach (var n in new[] { "Plum[*]", "Plum[,]", "Plum[,,,,]", "System.String[,]", "System.Object[,,]" }) Made(Type.GetType(n)!);
        var jag = Array.CreateInstance(Type.GetType("Plum[,]")!, 2);
        jag.SetValue(Array.CreateInstance(typeof(Plum), 1, 2), 1);
        Console.WriteLine(jag.GetType() + " " + jag.GetValue(1)!.GetType() + " " + (jag.GetValue(0) ?? "null"));
        Try("Plum&[]", () => Type.GetType("Plum&[]"));
        Try("Plum&&", () => Type.GetType("Plum&&"));
        Try("Plum&*", () => Type.GetType("Plum&*"));
        Try("System.String&[,]", () => Type.GetType("System.String&[,]"));
        Try("MakeArrayType of a by-ref", () => typeof(Plum).MakeByRefType().MakeArrayType());
        Try("MakeByRefType of a by-ref", () => typeof(Plum).MakeByRefType().MakeByRefType());
        Try("throwOnError NoSuch[]", () => Type.GetType("NoSuch[]", true));
        Try("throwOnError Plum[1]", () => Type.GetType("Plum[1]", true));
        // (this assembly's name, built at run time: a computed name, every rank)
        string asm = typeof(Program).Assembly.GetName().Name!;
        var aq = Type.GetType("Plum[,,], " + asm);
        Show("Plum[,,], <this assembly>", aq);
        Made(aq!);
        int rank = 3 + args.Length * 2 + ("xy" + args.Length).Length;
        var computed = Type.GetType("Plum[" + new string(',', rank - 1) + "]");
        Show("computed rank " + rank, computed);
        Made(computed!);
    }
}
