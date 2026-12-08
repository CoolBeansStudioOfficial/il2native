// Constant propagation (Reach/Sccp.cs): a box of a value type is an object of exactly that type, never null; a box of
// a Nullable<T> is null when it has no value, so it is no fact at all.
// IL2NATIVE_EXACT_BOX_BREAK=1 (the rule broken: a Nullable's box is taken as an object of exactly the Nullable's type)
// decides the null tests of an empty Nullable's box as not null: the module no longer runs as .NET does.
using System;
using System.Runtime.CompilerServices;

static class P
{
    [MethodImpl(MethodImplOptions.NoInlining)]
    static int? Maybe(int n) => n > 0 ? n : null;

    static void Main(string[] args)
    {
        int? none = Maybe(args.Length);
        object o = none;
        Console.WriteLine("none " + (o == null) + " " + (o is int) + " " + (o?.ToString() ?? "null"));
        int? some = Maybe(5 + args.Length);
        object p = some;
        Console.WriteLine("some " + (p == null) + " " + (p is int) + " " + p);
        object q = 7 + args.Length;
        Console.WriteLine("plain " + (q == null) + " " + (q is int) + " " + (q is long));
    }
}
