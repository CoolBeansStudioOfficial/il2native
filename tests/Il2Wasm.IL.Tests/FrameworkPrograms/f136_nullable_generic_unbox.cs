// (T)obj where T is a Nullable<U> in generic code (what the expression interpreter's delegates do with the object a lambda returns):
// null gives a null nullable, a boxed U its value; also as a delegate's result and through a static generic helper.
using System;

public enum Code : long { High = 1L << 40 }

static class Program
{
    static T Cast<T>(object o) => (T)o;
    static T Run<T>(Func<object> f) => (T)f();
    static object Box<T>(T v) => v;

    static void Main()
    {
        Console.WriteLine(Cast<int?>(null) == null);
        Console.WriteLine(Cast<int?>(42));
        Console.WriteLine(Cast<long?>(1L << 40));
        Console.WriteLine(Cast<Code?>(Code.High));
        Console.WriteLine(Cast<Code?>(null).HasValue);
        Console.WriteLine(Run<int?>(() => null).HasValue);
        Console.WriteLine(Run<int?>(() => 7));
        Console.WriteLine(Box<int?>(5));
        Console.WriteLine(Box<int?>(null) == null);
        Func<object[], int?> f = a => (int?)a[0];
        Console.WriteLine(f(new object[] { 9 }));
        Console.WriteLine(f(new object[] { null }).HasValue);
    }
}
