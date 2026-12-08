// Init stores (Memory/InitStores.cs): a store into a field of an object this code just made needs no release of the old
// value only while nothing has written that field yet. The second store here displaces the first value, which must be
// released (and, nothing else holding it, freed).
// IL2NATIVE_INIT_STORES_BREAK=1 (the rule broken: every store into the fresh object taken as its first) skips that
// release: the first value leaks, and the exit check finds objects that no static reaches.
using System;
using System.Runtime.CompilerServices;

sealed class Name { public string Text; public Name(string t) => Text = t; }
sealed class Holder { public Name? F; }

static class P
{
    [MethodImpl(MethodImplOptions.NoInlining)]
    static Name Make(string s) => new Name(s);

    [MethodImpl(MethodImplOptions.NoInlining)]
    static Holder Build(string a, string b)
    {
        var h = new Holder();
        h.F = Make(a);
        Console.WriteLine("first " + h.F.Text);
        h.F = Make(b);
        return h;
    }

    static void Main(string[] args)
    {
        for (int i = 0; i < 3; i++) Console.WriteLine(Build("first" + i, "second" + (i + args.Length)).F!.Text);
    }
}
