// Persistent phis (Memory/Plan.cs): a phi over borrows of persistent statics (statics that hold one object for the
// program's life, nothing writes them again) is a borrow too, whichever input it is. A phi with an input from a static
// that is written again is counted: the write would let that object go while the phi still holds it.
// IL2NATIVE_PERSISTENT_PHIS_BREAK=1 (the rule broken: any static's borrow counts) leaves the phi uncounted, so the
// static's overwrite frees the object the phi still uses (the checked build traps on the freed object).
using System;
using System.Runtime.CompilerServices;

sealed class Name { public string Text; public Name(string t) => Text = t; }

static class P
{
    static readonly Name s_fixed = new("fixed");
    static Name s_moving = new("moving0");

    [MethodImpl(MethodImplOptions.NoInlining)]
    static string Pick(bool c, int n)
    {
        var x = c ? s_fixed : s_moving;
        s_moving = new Name("moving" + n);
        var junk = new Name[4];
        for (int j = 0; j < junk.Length; j++) junk[j] = new Name("junk" + j + n);
        return x.Text + " " + junk[1].Text;
    }

    static void Main(string[] args)
    {
        for (int i = 1; i < 5; i++) Console.WriteLine(Pick(i % 2 == args.Length, i));
    }
}
