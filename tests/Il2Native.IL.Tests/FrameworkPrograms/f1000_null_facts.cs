// Null facts (Lower/NullFacts.cs): a field access of a reference already accessed or tested on every path that reaches it needs
// no null check. Here the first access is on one path only, so the access after the join keeps its check: a null name with
// look false throws NullReferenceException there (the caller's catch turns it into -1).
// IL2NATIVE_NULL_FACTS_BREAK=1 (the rule broken: the facts of the predecessors united, not intersected) takes the check out:
// the null name's field is read at a small address, and no exception is thrown.
using System;
using System.Runtime.CompilerServices;

sealed class Name { public int Size; public Name(string t) => Size = t.Length; }

static class P
{
    [MethodImpl(MethodImplOptions.NoInlining)]
    static int Size(Name? n, bool look)
    {
        int s = 0;
        if (look) s += n!.Size * 10;
        else s += 3;
        return s + n!.Size;
    }

    static int Try(Name? n, bool look)
    {
        try { return Size(n, look); }
        catch (NullReferenceException) { return -1; }
    }

    static void Main(string[] args)
    {
        Console.WriteLine(Try(new Name("four"), true));
        Console.WriteLine(Try(new Name("four"), false));
        Console.WriteLine(Try(args.Length > 100 ? new Name("x") : null, false));
        Console.WriteLine(Try(args.Length > 100 ? new Name("x") : null, args.Length > 100));
    }
}
