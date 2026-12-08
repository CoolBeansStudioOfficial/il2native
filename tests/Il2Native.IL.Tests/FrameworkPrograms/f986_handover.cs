// Hand-over (Memory/Signatures.cs, the call rule): an argument at its last use, which the callee stores, is handed over:
// the caller's count becomes the callee's, which an owned variant of the callee takes in place of retaining it.
// IL2NATIVE_HANDOVER_BREAK=1 (the rule broken: the count handed over, but the call made to the Entry, which lends) never
// releases the count handed over: the names Keep replaced leak, and the exit check finds objects that no static reaches.
using System;
using System.Runtime.CompilerServices;

sealed class Name { public string Text; public Name(string t) => Text = t; }
sealed class Holder
{
    public Name? F;
    [MethodImpl(MethodImplOptions.NoInlining)]
    public void Keep(Name n) => F = n;
}

static class P
{
    static readonly Holder H = new Holder();

    static void Main()
    {
        for (int i = 0; i < 4; i++)
        {
            H.Keep(new Name("name " + (char)('a' + i)));
            Console.WriteLine(H.F!.Text);
        }
    }
}
