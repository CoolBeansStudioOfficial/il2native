// An attribute query whose attribute throws: a constructor's exception goes as it is; a named property setter's is wrapped as a
// CustomAttributeFormatException over a TargetInvocationException over the original (HResults and message as desktop's).
using System;
using System.Reflection;

[AttributeUsage(AttributeTargets.All, AllowMultiple = true)]
public sealed class FailingAttribute : Attribute
{
    public static int Calls;
    public static readonly Exception Failure = new InvalidOperationException("attribute failure");
    public FailingAttribute(bool fail)
    {
        Calls++;
        if (fail) throw Failure;
    }
    public int Value { get => 0; set { Calls += value; throw Failure; } }
}
[Failing(true)] public class ConstructorTarget;
[Failing(false, Value = 10)] public class SetterTarget;
[Failing(false, Value = 10), Failing(false)] public class AmbiguousTarget;

static class Program
{
    static void Show(string what, Exception e)
    {
        Console.WriteLine(what + ": " + e.GetType().Name + " " + e.HResult.ToString("x") + " " + e.Message + " / "
            + (e.InnerException?.GetType().Name) + " " + e.InnerException?.HResult.ToString("x") + " / " + ReferenceEquals(e.InnerException?.InnerException, FailingAttribute.Failure)
            + " calls " + FailingAttribute.Calls);
    }

    static void Main()
    {
        Console.WriteLine(typeof(ConstructorTarget).IsDefined(typeof(FailingAttribute), true) + " " + FailingAttribute.Calls);
        try { typeof(ConstructorTarget).GetCustomAttribute<FailingAttribute>(); }
        catch (Exception e) { Console.WriteLine("ctor: " + ReferenceEquals(e, FailingAttribute.Failure) + " calls " + FailingAttribute.Calls); }
        FailingAttribute.Calls = 0;
        try { typeof(SetterTarget).GetCustomAttribute<FailingAttribute>(); }
        catch (Exception e) { Show("setter", e); }
        FailingAttribute.Calls = 0;
        try { typeof(AmbiguousTarget).GetCustomAttribute<FailingAttribute>(); }
        catch (Exception e) { Show("ambiguous", e); }
    }
}
