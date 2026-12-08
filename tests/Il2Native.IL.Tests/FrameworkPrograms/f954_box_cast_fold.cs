// Box folds (Ir/BoxFolds.cs): isinst or castclass of a box of T to another type folds to whether a T converts to it
// (an interface it implements, object, ValueType): known at import, so the test goes.
// IL2NATIVE_BOX_CAST_FOLD_BREAK=1 (the rule broken: the cast is known to succeed without asking) makes a boxed int pass
// as a string and as IDisposable: the module no longer runs as .NET does.
using System;

static class P
{
    static void Main(string[] args)
    {
        int n = 5 + args.Length;
        Console.WriteLine("int " + ((object)n is IComparable) + " " + ((object)n is string) + " " + ((object)n is IDisposable) + " " + ((object)n is ValueType));
        DateTime d = new(2020, 1, 2);
        Console.WriteLine("date " + ((object)d is IFormattable) + " " + ((object)d is IConvertible) + " " + ((object)d is Delegate));
        try { var s = (string)(object)n; Console.WriteLine("cast " + s.Length); }
        catch (InvalidCastException) { Console.WriteLine("cast threw"); }
    }
}
