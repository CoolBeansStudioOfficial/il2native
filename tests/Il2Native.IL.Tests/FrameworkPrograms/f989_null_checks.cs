// Null checks (Opt/NullChecks.cs): a null check of a value already known not to be null is taken out. A value is known on
// the edge of a branch that tested it where the test says it is not null. Past the join below the name may be null, so
// the check of n.Size stays and throws NullReferenceException, which the catch turns into -1.
// IL2NATIVE_NULL_CHECKS_BREAK=1 (the rule broken: a tested value known on both edges of its branch) takes the check out:
// the null name's field is read at a small address, and no exception is thrown.
using System;
using System.Runtime.CompilerServices;

sealed class Name { public int Size; public Name(string t) => Size = t.Length; }

static class P
{
    [MethodImpl(MethodImplOptions.NoInlining)]
    static int Length(Name? n)
    {
        if (n != null) Console.Write("some ");
        else Console.Write("none ");
        try { return n!.Size; }
        catch (NullReferenceException) { return -1; }
    }

    static void Main(string[] args)
    {
        Console.WriteLine(Length(new Name("four")));
        Console.WriteLine(Length(args.Length > 100 ? new Name("x") : null));
        Console.WriteLine(Length(new Name("seven..")));
    }
}
