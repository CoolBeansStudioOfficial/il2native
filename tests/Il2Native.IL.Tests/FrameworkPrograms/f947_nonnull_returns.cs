// Non-null return inference (Reach/NonNullReturns.cs): a method that returns its reference parameter after it
// dereferenced it on every path to the return returns a value that is not null, so `x ?? y` of its result keeps x.
// A dereference on only some paths proves nothing.
// IL2NATIVE_NONNULL_RETURNS_BREAK=1 (the rule broken: a dereference on any path counts) drops the `?? "fallback"` of a
// call that returns null: the module no longer runs as .NET does.
using System;
using System.Runtime.CompilerServices;

static class P
{
    [MethodImpl(MethodImplOptions.NoInlining)]
    static string? Checked(string? s, bool look)
    {
        if (look && s!.Length > 3) Console.WriteLine("long " + s);
        return s;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static string Always(string s)
    {
        if (s.Length == 0) Console.WriteLine("empty");
        return s;
    }

    static void Main(string[] args)
    {
        string? none = args.Length > 0 ? args[0] : null;
        Console.WriteLine("checked " + (Checked(none, false) ?? "fallback") + " " + (Checked("words", true) ?? "fallback"));
        Console.WriteLine("always " + (Always("") ?? "never") + "|" + (Always("abc") ?? "never"));
    }
}
