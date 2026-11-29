// A method that returns a parameter it dereferenced on every path to the return returns a value that is not null (a null
// would have thrown first), so `m(x) ?? y` is m(x). What does not hold: a return before the dereference, a dereference
// on one branch only, a dereference inside a try that an exception may skip, a parameter reassigned, a field read of
// another object. The exceptions are .NET's.
using System;

sealed class Holder { public string Name = "holder"; public Holder Next; }

static class Program
{
    static string AfterLength(string s) { if (s.Length == 0) return s; return s; }
    static object AfterVirtual(object o) { o.GetHashCode(); return o; }
    static string OneBranch(string s, bool b) { if (b) { if (s.Length > 5) return s; } return s; }
    static string EarlyReturn(string s, bool b) { if (b) return s; return s.Substring(0); }
    static Holder ViaField(Holder h) { var n = h.Name; return h; }
    static string Reassigned(string s, string t) { var l = s.Length; s = t; return s; }
    static string InTry(string s) { try { var l = s.Length; } catch (NullReferenceException) { } return s; }
    static Holder Chain(Holder h) { return h.Next; }
    static string Twice(string s, string d) => AfterLength(s) ?? d;

    static string Show(Func<string> f)
    {
        try { return f() ?? "<null>"; }
        catch (NullReferenceException) { return "NRE"; }
    }

    static void Main()
    {
        Console.WriteLine(Show(() => AfterLength("abc")) + " " + Show(() => AfterLength(null)) + " " + Show(() => AfterLength("")));
        Console.WriteLine(AfterVirtual("x") + " " + Show(() => AfterVirtual(null)?.ToString()));
        Console.WriteLine(Show(() => OneBranch("short", false)) + " " + Show(() => OneBranch(null, false)) + " " + Show(() => OneBranch(null, true)) + " " + Show(() => OneBranch("a long string", true)));
        Console.WriteLine(Show(() => EarlyReturn(null, true)) + " " + Show(() => EarlyReturn(null, false)) + " " + Show(() => EarlyReturn("q", false)));
        Console.WriteLine(ViaField(new Holder()).Name + " " + (Show(() => ViaField(null)?.Name)));
        Console.WriteLine(Show(() => Reassigned("a", null)) + " " + Show(() => Reassigned(null, "b")) + " " + Show(() => Reassigned("a", "bc")));
        Console.WriteLine(Show(() => InTry("t")) + " " + Show(() => InTry(null)));
        Console.WriteLine((Chain(new Holder()) == null) + " " + (Chain(new Holder { Next = new Holder() }) != null));
        Console.WriteLine(Twice("kept", "default") + " " + Show(() => Twice(null, "default")));
    }
}
