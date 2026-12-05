// MethodInfo.Invoke with more than four arguments: MethodBaseInvoker.InvokeWithManyArgs copies them into a stackalloc
// registered with GCFrameRegistration (areByRefs: false), and the references stored there are let go when it leaves,
// by a return or an exception (f199's Town[] leaked through Queryable.Join's five arguments).
using System;
using System.Reflection;

sealed record Town(string Name, string Country);

static class Program
{
    public static int Five(Town[] a, object b, object c, object d, object e) => a.Length + (int)b + (int)e;
    public static int Throws(Town[] a, object b, object c, object d, object e) => throw new InvalidOperationException(a[0].Name);

    static void Main()
    {
        var towns = new[] { new Town("Oslo", "NO"), new Town("Rome", "IT") };
        Console.WriteLine(typeof(Program).GetMethod("Five")!.Invoke(null, new object[] { towns, 1, "x", "y", 4 }));
        try { typeof(Program).GetMethod("Throws")!.Invoke(null, new object[] { towns, 1, 2, 3, 4 }); }
        catch (TargetInvocationException e) { Console.WriteLine(e.InnerException!.Message); }
        for (int i = 0; i < 3; i++) Console.WriteLine(typeof(Program).GetMethod("Five")!.Invoke(null, new object[] { towns, i, new Town("a", "b"), towns, 5 }));
    }
}
