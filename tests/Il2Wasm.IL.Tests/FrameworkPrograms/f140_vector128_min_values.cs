// Vector128 operations on the minimum values of the signed types: Abs and Negate wrap (they do not throw), as on desktop.
using System;
using System.Runtime.Intrinsics;

static class Program
{
    static void Try(string name, Func<string> f)
    {
        try { Console.WriteLine(name + " " + f()); }
        catch (Exception e) { Console.WriteLine(name + " threw " + e.GetType().Name); }
    }

    static void Main()
    {
        Try("abs sbyte", () => Vector128.Abs(Vector128.Create(sbyte.MinValue)).ToString());
        Try("abs short", () => Vector128.Abs(Vector128.Create(short.MinValue)).ToString());
        Try("abs int", () => Vector128.Abs(Vector128.Create(int.MinValue)).ToString());
        Try("abs long", () => Vector128.Abs(Vector128.Create(long.MinValue)).ToString());
        Try("abs float", () => Vector128.Abs(Vector128.Create(-1.5f)).ToString());
        Try("abs double", () => Vector128.Abs(Vector128.Create(-1.5)).ToString());
        Try("neg sbyte", () => Vector128.Negate(Vector128.Create(sbyte.MinValue)).ToString());
        Try("neg short", () => Vector128.Negate(Vector128.Create(short.MinValue)).ToString());
        Try("neg int", () => Vector128.Negate(Vector128.Create(int.MinValue)).ToString());
        Try("neg long", () => Vector128.Negate(Vector128.Create(long.MinValue)).ToString());
        Try("neg uint", () => Vector128.Negate(Vector128.Create(5u)).ToString());
        Try("op- int", () => (-Vector128.Create(int.MinValue)).ToString());
        Try("op- long", () => (-Vector128.Create(long.MinValue)).ToString());
        Try("sub", () => (Vector128.Create(int.MinValue) - Vector128.Create(1)).ToString());
        Try("mul", () => (Vector128.Create(int.MinValue) * Vector128.Create(-1)).ToString());
        Try("sum", () => Vector128.Sum(Vector128.Create(int.MaxValue)).ToString());
        Try("dot", () => Vector128.Dot(Vector128.Create(int.MaxValue), Vector128.Create(2)).ToString());
        // (CopySign of a minimum value with the other sign: the accelerated path wraps, as desktop's; the types' own CopySign throws)
        Try("copysign sbyte", () => Vector128.CopySign(Vector128.Create(sbyte.MinValue), Vector128.Create((sbyte)5)).ToString());
        Try("copysign short", () => Vector128.CopySign(Vector128.Create(short.MinValue), Vector128.Create((short)5)).ToString());
        Try("copysign int", () => Vector128.CopySign(Vector128.Create(int.MinValue), Vector128.Create(5)).ToString());
        Try("copysign long", () => Vector128.CopySign(Vector128.Create(long.MinValue), Vector128.Create(5L)).ToString());
        Try("copysign int neg", () => Vector128.CopySign(Vector128.Create(7), Vector128.Create(-5)).ToString());
        Try("copysign int same", () => Vector128.CopySign(Vector128.Create(-7), Vector128.Create(-5)).ToString());
        Try("copysign float", () => Vector128.CopySign(Vector128.Create(2f), Vector128.Create(-1f)).ToString());
        // (a sum starts from its first element: negative zeros add to negative zero; the order is (a0+a1)+(a2+a3))
        Try("sum negzero", () => float.IsNegative(Vector128.Sum(Vector128.Create(-0f))) + " " + double.IsNegative(Vector128.Sum(Vector128.Create(-0.0))));
        Try("sum order", () => Vector128.Sum(Vector128.Create(1e8f, 1f, -1e8f, 1f)).ToString() + " " + Vector128.Sum(Vector128.Create(1e16, 1.0)));
        Try("abs vec64", () => Vector64.Abs(Vector64.Create(int.MinValue)).ToString());
        Try("abs vec256", () => Vector256.Abs(Vector256.Create(int.MinValue)).ToString());
    }
}
