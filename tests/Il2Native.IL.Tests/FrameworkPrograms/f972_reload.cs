// Reload (Memory/Plan.cs ReloadPath): a method that returns an address into an object it read through a field of a
// parameter holds nothing for it when nothing it does can write that field: its callers read the field again and keep
// what they read. Here the method replaces the field itself before it returns, so it must hold the old array.
// IL2NATIVE_RELOAD_BREAK=1 (the rule broken: callers reload even when the callee writes the chain) keeps the new array
// instead: the old one is freed while the returned address still points into it (the checked build traps on the freed
// memory; the shipped build reads it).
using System;
using System.Runtime.CompilerServices;

sealed class Holder { public string[] Arr; public Holder(string s) => Arr = new[] { s }; }

static class P
{
    [MethodImpl(MethodImplOptions.NoInlining)]
    static ref string Swap(Holder h, string s)
    {
        ref string r = ref h.Arr[0];
        h.Arr = new[] { s };
        return ref r;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static string Use(Holder h, string s)
    {
        ref string x = ref Swap(h, s);
        var junk = new string[8][];
        for (int j = 0; j < junk.Length; j++) junk[j] = new[] { "junk" };
        return x + " / " + h.Arr[0] + " / " + junk[1][0];
    }

    static void Main(string[] args)
    {
        var h = new Holder("start" + args.Length);
        for (int i = 0; i < 3; i++) Console.WriteLine(Use(h, "next" + i));
    }
}
