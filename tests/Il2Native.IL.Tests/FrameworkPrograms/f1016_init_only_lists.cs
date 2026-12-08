// List fields that act as init-only (Memory/Borrows.cs ComputeInitOnly, IsListField): a List field stored only by its own
// type's constructors, once each on `this`, never changes once the object is made, so a read of it needs no count. A list
// field stored anywhere else is not. Here a holder's list field is replaced by a method while a list read before is still
// in use; an object of the same size is made in between.
// IL2NATIVE_NO_INIT_ONLY_LISTS=1: the same output.
// IL2NATIVE_INIT_ONLY_LISTS_BREAK=1 (every List field taken as init-only) lets the old list go at the replacement: the
// read sees a freed list.
using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;

sealed class Holder { public List<string> Items = new() { "a", "b" }; public List<string> Fixed = new() { "x" }; }

static class Program
{
    [MethodImpl(MethodImplOptions.NoInlining)]
    static void Reset(Holder h, int n) { var l = new List<string>(); for (int i = 0; i < n; i++) l.Add("r" + i); h.Items = l; }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static List<string> Junk(int n) { var l = new List<string>(); for (int i = 0; i < n; i++) l.Add("j"); return l; }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static string Use(Holder h, int n)
    {
        var old = h.Items;
        Reset(h, n);
        var j = Junk(n + 1);
        string r = old.Count + " " + old[0];
        return r + " -> " + h.Items.Count + " " + j.Count + " " + h.Fixed[0];
    }

    static int Main(string[] args)
    {
        var h = new Holder();
        for (int i = 1; i < 4; i++) Console.WriteLine(Use(h, i + args.Length));
        return 0;
    }
}
