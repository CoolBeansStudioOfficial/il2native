// A value rise downstream of a lost replacement (docs/design/SHIFT-6.md 2.2, DECISION shift-6-core 01:22): under the
// dataflow engine a format hole's argument is at first a boxed int (the only store seen when Message is first imported),
// so the format lowering (Importer.LowerFormat, a typed hole) takes string.Format to Concat8, whose value "" reaches the
// Concat after it. Once a Point is stored (reached many calls deep, so it is seen after Concat8's return), no hole covers
// the argument: the lowering is given up and string.Format comes back with its return still Top. The replacement is
// lost, and the downstream Concat's argument rises for one processing; the check accepts it and counts it (759), never
// as a lost dependency. What must stay .NET's is the output: the messages with an int and with an object, and
// ArgumentOutOfRangeException's own Message built the same way.
using System;

sealed class Point
{
    public int X, Y;
    public override string ToString() => "(" + X + ", " + Y + ")";
}

sealed class Report
{
    object _actual;
    readonly bool _has;
    readonly string _base;
    // (the hole's argument is a boxed int at first: the only store the engine has seen when Message is first imported)
    public Report(string b, bool has) { _base = b; _has = has; _actual = 7; }
    public void Set(object v) { _actual = v; }

    public string Message
    {
        get
        {
            string s = _base;
            if (_has)
            {
                string valueMessage = string.Format("Actual value was {0}{1}{2}.", _actual, null, null);
                if (s == null) return valueMessage;
                return s + Environment.NewLine + valueMessage;
            }
            return s;
        }
    }
}

// (the store of an object no hole covers is reached a few calls deep, so the engine sees it after Message's first import)
static class Deep
{
    public static void A(Report r) => B(r);
    static void B(Report r) => C(r);
    static void C(Report r) => D(r);
    static void D(Report r) => E(r);
    static void E(Report r) => F(r);
    static void F(Report r) => G(r);
    static void G(Report r) => H(r);
    static void H(Report r) => I(r);
    static void I(Report r) => J(r);
    static void J(Report r) => K(r);
    static void K(Report r) => L(r);
    static void L(Report r) => M(r);
    static void M(Report r) => N(r);
    static void N(Report r) => O(r);
    static void O(Report r) => P(r);
    static void P(Report r) => r.Set(new Point { X = 1, Y = 2 });
}

static class Program
{
    static string Flat(string s) => s.Replace("\r\n", " | ").Replace("\n", " | ");

    static int Main(string[] args)
    {
        var r = new Report("base", true);
        Console.WriteLine(Flat(r.Message));
        Deep.A(r);
        Console.WriteLine(Flat(r.Message));
        var n = new Report(null, args.Length < 5);
        Console.WriteLine(Flat(n.Message));
        Console.WriteLine(Flat(new Report("off", false).Message));
        Console.WriteLine(Flat(new ArgumentOutOfRangeException("count", args.Length - 1, "Must be positive.").Message));
        Console.WriteLine(Flat(new ArgumentOutOfRangeException("count", new Point(), "Not a point.").Message));
        return 0;
    }
}
