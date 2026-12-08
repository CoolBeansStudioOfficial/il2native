// Arm counts (Memory/Plan.cs): a phi that is owned gets a count on each edge, except for an input that is null or a
// literal, which needs none. A borrowed input (a field's load) is retained on its edge: the phi's value is stored and
// outlives the borrow.
// IL2NATIVE_ARM_COUNTS_BREAK=1 (the rule broken: a borrowed input is taken as trivial too) stores an object with a
// count nobody took, so when the copy goes the object is freed while the original field still holds it (the checked
// build traps on the freed object; the shipped build reads freed memory).
using System;
using System.Runtime.CompilerServices;

sealed class Name { public string Text; public Name(string t) => Text = t; }
sealed class Holder { public Name? F; }

static class P
{
    [MethodImpl(MethodImplOptions.NoInlining)]
    static void Copy(Holder from, Holder to, bool c) => to.F = c ? from.F : null;

    static void Main(string[] args)
    {
        var h = new Holder { F = new Name("first" + args.Length) };
        for (int i = 0; i < 3; i++)
        {
            var o = new Holder();
            Copy(h, o, i != 1);
            Console.WriteLine(i + " " + (o.F == null ? "null" : o.F.Text));
            o.F = null;
            var junk = new Name[4];
            for (int j = 0; j < junk.Length; j++) junk[j] = new Name("junk" + j + i);
            Console.WriteLine("still " + h.F!.Text + " " + junk[2].Text);
        }
    }
}
