// Var borrows (Memory/Borrows.cs): a read of a frame variable (one a try keeps in the frame, whose address is never
// taken) is borrowed only while nothing in the body writes the variable. Here the variable is written while the value
// read from it waits as an argument of the same call, so the read must hold a count.
// IL2NATIVE_VAR_BORROWS_BREAK=1 (the rule broken: proof 1 ignores writes of the variable) keeps the borrow: the write
// releases the old object, which is freed while the read value still points at it (the checked build traps on the
// freed object; the shipped build reads freed memory).
using System;
using System.Runtime.CompilerServices;

sealed class Name { public string Text; public Name(string t) => Text = t; }

static class P
{
    [MethodImpl(MethodImplOptions.NoInlining)]
    static Name Make(string s) => new Name(s);

    [MethodImpl(MethodImplOptions.NoInlining)]
    static string Combine(Name a, Name b, int i)
    {
        var junk = new Name[8];
        for (int j = 0; j < junk.Length; j++) junk[j] = Make("junk" + j + i);
        return a.Text + " / " + b.Text + " / " + junk[3].Text;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static string Use(int i)
    {
        Name v = Make("first" + i);
        string r = "";
        try
        {
            r = Combine(v, v = Make("second" + i), i);
            if (i == 7) throw new InvalidOperationException();
        }
        catch (InvalidOperationException) { r = v.Text; }
        return r;
    }

    static void Main(string[] args)
    {
        for (int i = 0; i < 3; i++) Console.WriteLine(Use(i + args.Length));
    }
}
