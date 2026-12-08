// Borrowed returns (Memory/Signatures.cs): a method whose result is read from a parameter's path may return it borrowed,
// with no count, only when nothing it does before the return could let that object go. Take reads h.F, then clears the
// field, which drops the holder's count of it: the result is the method's own count, returned owned.
// IL2NATIVE_BORROW_RETURN_BREAK=1 (the rule broken: the read returned borrowed whatever the method writes or calls before
// it) frees the object at the store: the caller reads freed memory (poisoned in the checked build, reused in the shipped
// one).
using System;
using System.Runtime.CompilerServices;

sealed class Name { public string Text; public Name(string t) => Text = t; }
sealed class Holder { public Name? F; }

static class P
{
    [MethodImpl(MethodImplOptions.NoInlining)]
    static Name Take(Holder h)
    {
        var r = h.F!;
        h.F = null;
        return r;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static string Use(string s)
    {
        var h = new Holder { F = new Name(s) };
        var n = Take(h);
        var junk = new Name[8];
        for (int i = 0; i < junk.Length; i++) junk[i] = new Name("junk");
        return n.Text + " / " + junk[3].Text + " / " + (h.F == null);
    }

    static void Main()
    {
        for (int i = 0; i < 3; i++) Console.WriteLine(Use(i == 0 ? "zero" : i == 1 ? "one" : "two"));
    }
}
