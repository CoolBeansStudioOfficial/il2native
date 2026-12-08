// Cctor statics (Memory/Borrows.cs): a static that only its own type's static constructor stores needs no write check
// when it is borrowed. A static that other code writes does: here a call writes it while a borrowed load of it is in use.
// IL2NATIVE_CCTOR_STATICS_BREAK=1 (the rule broken: every static taken as written only by its constructor) keeps the
// borrow across the call, whose store frees the old object while the loaded value still points at it (the checked
// build traps on the freed object; the shipped build reads freed memory).
using System;
using System.Runtime.CompilerServices;

sealed class Name { public string Text; public Name(string t) => Text = t; }

static class Box
{
    public static Name S = new Name("initial");

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static void Replace(int i)
    {
        S = new Name("second" + i);
        var junk = new Name[8];
        for (int j = 0; j < junk.Length; j++) junk[j] = new Name("junk" + j + i);
        Console.WriteLine(junk[5].Text);
    }
}

static class P
{
    [MethodImpl(MethodImplOptions.NoInlining)]
    static string Use(int i)
    {
        var n = Box.S;
        Box.Replace(i);
        return n.Text + " / " + Box.S.Text;
    }

    static void Main(string[] args)
    {
        for (int i = 0; i < 3; i++) Console.WriteLine(Use(i + args.Length));
    }
}
