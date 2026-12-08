// Persistent loads (Memory/Plan.cs): a static that holds one object for the program's life (set once, never written
// again) is read with no count. A static that is written again is not persistent: here the body replaces it while the
// value read from it is still in use, so the read holds a count.
// IL2NATIVE_PERSISTENT_LOADS_BREAK=1 (the rule broken: every static's load taken as persistent) reads it with none:
// the store frees the old object while the read value still points at it (the checked build traps on the freed
// object; the shipped build reads freed memory).
using System;
using System.Runtime.CompilerServices;

sealed class Name { public string Text; public Name(string t) => Text = t; }

static class P
{
    static Name? s_f;

    [MethodImpl(MethodImplOptions.NoInlining)]
    static void Replace(string s)
    {
        s_f = new Name(s);
        var junk = new Name[8];
        for (int j = 0; j < junk.Length; j++) junk[j] = new Name("junk");
        Console.WriteLine(junk[4].Text);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static string Use(string s)
    {
        var n = s_f!;
        Replace(s);
        return n.Text + " / " + s_f!.Text;
    }

    static void Main(string[] args)
    {
        s_f = new Name("start" + args.Length);
        for (int i = 0; i < 3; i++) Console.WriteLine(Use("next" + i));
    }
}
