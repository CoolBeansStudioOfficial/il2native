// STATIC borrows (Memory/Borrows.cs): a load of a static's value is borrowed (no count of its own) only while nothing in the
// body can write that slot. Here the body overwrites the slot while the loaded value is still used, so the load
// must hold a count (the borrow flips to owned).
// IL2NATIVE_STATIC_BORROWS_BREAK=1 (the rule broken: proof 1 ignores stores to a static key) keeps the borrow:
// the store releases the old object, which is freed while the loaded value still points at it (the checked build
// traps on the freed object; the shipped build reads freed memory).
using System;
using System.Runtime.CompilerServices;

sealed class Name { public string Text; public Name(string t) => Text = t; }
sealed class Holder { public Name? F; }

static class P
{
    static Name? s_f;

    [MethodImpl(MethodImplOptions.NoInlining)]
    static string Use(Holder h, Name?[] arr, int i)
    {
        var n = s_f!;
        s_f = new Name("second" + i);
        var junk = new Name[8];
        for (int j = 0; j < junk.Length; j++) junk[j] = new Name("junk" + j + i);
        return n.Text + " / " + s_f!.Text + " / " + junk[3].Text;
    }

    static void Main(string[] args)
    {
        var h = new Holder();
        var arr = new Name?[1];
        for (int i = 0; i < 3; i++)
        {
            s_f = new Name("first" + i + args.Length);
            Console.WriteLine(Use(h, arr, i));
        }
    }
}
