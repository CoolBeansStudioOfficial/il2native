// Format lowering (Importer.LowerFormat, IL2NATIVE_NO_FORMAT_LOWERING=1 to turn off): string.Format with a constant format
// of plain holes and string arguments, and SR.Format of a resource string (TypeInitializationException's message), are
// string.Concat8 of the pieces. What must stay .NET's: braces escaped, null and empty arguments, a hole used twice,
// formats .NET refuses (left to the call: FormatException), an empty result being string.Empty, and a non-empty result a
// new string, never the literal or an argument itself.
using System;

static class Broken
{
    public static readonly int Value = Fail();
    static int Fail() => throw new InvalidOperationException("from the initializer");
}

static class Program
{
    static string Nobody() => null;
    static string Empty() => "";

    static void Show(string what, Func<string> f)
    {
        try { var s = f(); Console.WriteLine(what + ": [" + s + "]"); }
        catch (Exception e) { Console.WriteLine(what + ": " + e.GetType().FullName + ": " + e.Message); }
    }

    static void Main()
    {
        string a = "left", b = "right", n = Nobody(), e = Empty();
        Show("two", () => string.Format("{0} and {1}", a, b));
        Show("twice", () => string.Format("{0}{0}-{1}", a, b));
        Show("three", () => string.Format("<{2}|{1}|{0}>", a, b, "c"));
        Show("braces", () => string.Format("{{{0}}} {{x}}", a));
        Show("null", () => string.Format("[{0}]", n));
        Show("bad index", () => string.Format("{1}", a));
        Show("bad brace", () => string.Format("{0} }", a));
        Show("alignment", () => string.Format("{0,8}|", a));
        Show("spec", () => string.Format("{0:x}|", a));
        string whole = string.Format("{0}", a);
        Console.WriteLine("whole equals: " + (whole == a) + ", same object: " + ReferenceEquals(whole, a));
        string lit = string.Format("lit{0}", e);
        Console.WriteLine("lit equals: " + (lit == "lit") + ", same object: " + ReferenceEquals(lit, "lit"));
        string none = string.Format("{0}{1}", e, n);
        Console.WriteLine("empty is Empty: " + ReferenceEquals(none, string.Empty));
        try { Console.WriteLine(Broken.Value); }
        catch (TypeInitializationException t) { Console.WriteLine(t.Message + " | " + t.TypeName + " | " + t.InnerException!.Message); }
    }
}
