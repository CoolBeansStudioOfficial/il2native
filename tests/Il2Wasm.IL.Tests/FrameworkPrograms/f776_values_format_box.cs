// Values (design-lead-6 DECISION 23:36, test 776): a format whose argument is a field that goes from null to a boxed int.
// The engine first sees the field null (the format's argument Top or null), then a boxed int: the format lowering's facts
// must follow without breaking the monotonicity check, and the output is .NET's.
using System;

sealed class Holder { public object? X; }

static class Program
{
    static void Main(string[] args)
    {
        var h = new Holder();
        Console.WriteLine(string.Format("v=[{0}]", h.X));
        h.X = 40 + args.Length + 2;
        Console.WriteLine(string.Format("v=[{0}]", h.X));
        Console.WriteLine(string.Format("{0}+{1}", h.X, 1));
    }
}
