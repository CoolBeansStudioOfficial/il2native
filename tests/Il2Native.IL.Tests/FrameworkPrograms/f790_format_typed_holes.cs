// Typed holes in the format lowering (Importer.LowerFormat, IL2NATIVE_NO_TYPED_HOLES=1 to turn off): a hole whose argument
// is a boxed integer primitive or char, there or by the whole program's facts (a field that only ever holds a boxed int
// or null), is FormatHole.Of<T>, the value's ToString(). What must stay .NET's: every integer width and char, negative
// numbers with the current culture's negative sign (changed here), a null field, a hole used twice, holes with an item
// format or alignment (not lowered), enums and objects of several types (not lowered), and the library's own messages
// built this way (ArgumentOutOfRangeException's ThrowNegative and ThrowGreater, its Message with the actual value).
// typed holes: on
using System;
using System.Buffers;
using System.Globalization;

enum Color { Red, Green }

sealed class Holder
{
    public object V;
    public Holder(int v) { V = v; }
    public Holder() { }
}

static class Program
{
    static void Show(string what, Func<string> f)
    {
        try { var s = f(); Console.WriteLine(what + ": [" + s + "]"); }
        catch (Exception e) { Console.WriteLine(what + ": " + e.GetType().FullName + ": " + e.Message.Replace("\r\n", " | ").Replace("\n", " | ")); }
    }

    static object Mixed(int i) => i == 0 ? 7 : i == 1 ? "seven" : (object)7L;

    static void Values(string label)
    {
        sbyte sb = -8; byte by = 200; short sh = -300; ushort us = 60000; int i = -42; uint ui = 4000000000; long l = -9000000000L; ulong ul = 18000000000000000000UL; char ch = 'Z';
        Show(label + " widths", () => string.Format("{0} {1} {2} {3}", sb, by, sh, us));
        Show(label + " wide", () => string.Format("{0}/{1}/{2}", i, ui, l));
        Show(label + " ulong and char", () => string.Format("<{0}|{1}>", ul, ch));
        Show(label + " twice", () => string.Format("{0}{0}-{1}", i, "s"));
        Show(label + " min", () => string.Format("{0} {1}", int.MinValue, long.MinValue));
        var h = new Holder(-5); var z = new Holder();
        Show(label + " field", () => string.Format("[{0}]", h.V));
        Show(label + " null field", () => string.Format("[{0}]", z.V));
        Show(label + " item format", () => string.Format("{0:x} {1,6}", 255, -3));
        Show(label + " enum", () => string.Format("{0} {1}", Color.Green, (Color)5));
        Show(label + " mixed", () => string.Format("{0} {1} {2}", Mixed(0), Mixed(1), Mixed(2)));
        Show(label + " rent", () => ArrayPool<char>.Shared.Rent(-1).Length.ToString());
        Show(label + " negative", () => { ArgumentOutOfRangeException.ThrowIfNegative(-3L, "count"); return "no"; });
        Show(label + " greater", () => { ArgumentOutOfRangeException.ThrowIfGreaterThan(-5, -9, "size"); return "no"; });
        Show(label + " actual value", () => { try { ArgumentOutOfRangeException.ThrowIfNegative(-6); return "no"; } catch (ArgumentOutOfRangeException e) { return e.ActualValue + " " + e.ParamName; } });
    }

    static void Main()
    {
        Values("invariant");
        var c = (CultureInfo)CultureInfo.InvariantCulture.Clone();
        c.NumberFormat.NegativeSign = "~";
        CultureInfo.CurrentCulture = c;
        Values("tilde");
        CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
        Console.WriteLine(string.Format("done {0}", 1));
    }
}
