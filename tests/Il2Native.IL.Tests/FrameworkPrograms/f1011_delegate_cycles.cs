// The delegate model's hubs (Memory/Groups.cs): a delegate's _target leads to the targets its type's creation sites
// pass; its invocation list to delegates of its own type; an array of a delegate type to delegates of exactly that type.
// Here an object holds a delegate of its own method (a cycle through _target), an object holds a multicast delegate
// whose second entry is bound to it (a cycle through _list), and an object holds an array of its delegates (a cycle
// through the array's elements), and an object whose readonly delegate field, set in its constructor, is bound to it
// (Groups.cs DelegateFieldTargets). Each is collected; one holder type per rule, since cycle capability is per type.
// IL2NATIVE_DELEGATE_TARGET_BREAK=1, IL2NATIVE_EXACT_LISTS_BREAK=1, IL2NATIVE_DELEGATE_FIELD_TARGETS_BREAK=1 (that hub
// leads nowhere) prove the holder acyclic: its cycle is never collected, and the exit check finds objects no static
// reaches. (The list's cycle is closed through _target as well: the type's creation sites bind ByList.)
using System;
using System.Runtime.CompilerServices;

delegate string Speak1();
delegate string Speak2();
delegate string Speak3();
delegate string Speak4();

sealed class ByTarget { public string Name; public Speak1? S; public ByTarget(string n) => Name = n; public string Say() => "target " + Name; }
sealed class ByList { public string Name; public Speak2? S; public ByList(string n) => Name = n; public string Say() => "list " + Name; public string Other() => "other " + Name; }
sealed class ByField { public readonly string Name; public readonly Speak4 S; public ByField(string n) { Name = n; S = Say; } public string Say() => "field " + Name; }
sealed class ByArray { public string Name; public Speak3[]? S; public ByArray(string n) => Name = n; public string Say() => "array " + Name; }

static class Program
{
    static string Free() => "free";

    [MethodImpl(MethodImplOptions.NoInlining)]
    static string Target(string n) { var a = new ByTarget(n); a.S = a.Say; return a.S(); }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static string List(string n)
    {
        var a = new ByList(n);
        Speak2 s = Free;
        s += a.Other;
        a.S = s;
        string r = "";
        foreach (Speak2 d in a.S.GetInvocationList()) r += d() + ";";
        return r;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static string Array(string n) { var a = new ByArray(n); a.S = new Speak3[] { a.Say, Free3 }; return a.S[0]() + " " + a.S[1](); }
    static string Free3() => "free3";

    [MethodImpl(MethodImplOptions.NoInlining)]
    static string Field(string n) => new ByField(n).S();

    static void Main(string[] args)
    {
        for (int i = 0; i < 3; i++)
        {
            string n = "n" + (i + args.Length);
            Console.WriteLine(Target(n));
            Console.WriteLine(List(n));
            Console.WriteLine(Array(n));
            Console.WriteLine(Field(n));
        }
        GC.Collect();
        Console.WriteLine("done");
    }
}
