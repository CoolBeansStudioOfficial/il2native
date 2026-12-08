// Root extend (Memory/Borrows.cs, Plan.KeepInto): a field read out of a value of the body (a call's result) is borrowed
// even where the value itself dies before the field's last use: the plan keeps the value alive to that use.
// IL2NATIVE_ROOT_EXTEND_BREAK=1 (the rule broken: a use of the borrow does not keep its root alive) lets the holder go
// right after the load, which frees the field's object too while the borrow still points at it (the checked build
// traps on the freed object; the shipped build reads freed memory).
using System;
using System.Runtime.CompilerServices;

sealed class Name { public string Text; public Name(string t) => Text = t; }
sealed class Holder { public Name F; public Holder(Name f) => F = f; }

static class P
{
    [MethodImpl(MethodImplOptions.NoInlining)]
    static Holder Make(string s) => new Holder(new Name(s));

    [MethodImpl(MethodImplOptions.NoInlining)]
    static string Use(string s)
    {
        var n = Make(s).F;
        var junk = new Name[8];
        for (int j = 0; j < junk.Length; j++) junk[j] = new Name("junk");
        return n.Text + " / " + junk[2].Text;
    }

    static void Main(string[] args)
    {
        for (int i = 0; i < 3; i++) Console.WriteLine(Use("held" + (i + args.Length)));
    }
}
