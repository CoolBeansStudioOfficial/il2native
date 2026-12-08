// UnsafeAccessor over a closed generic type: the member is found by its instantiated signature only where desktop finds it
// (a field of the type parameter's type, a method without it); a method that takes or returns the parameter is MissingMethodException.
using System;
using System.Runtime.CompilerServices;

public sealed class GenericOwner<T> where T : class
{
    private T value;
    private int number = 42;
    public GenericOwner(T value) => this.value = value;
    public T Value => value;
    private int Read() => number;
    private T Echo(T item) => item;
}

static class Program
{
    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "Read")]
    static extern int ClosedRead(GenericOwner<string> owner);
    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "Echo")]
    static extern string ClosedEcho(GenericOwner<string> owner, string value);
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "number")]
    static extern ref int FixedField(GenericOwner<string> owner);
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "value")]
    static extern ref string GenericField(GenericOwner<string> owner);

    static void Try(string name, Func<object?> f)
    {
        try { Console.WriteLine(name + " " + f()); }
        catch (Exception e) { Console.WriteLine(name + " " + e.GetType().Name); }
    }

    static void Main()
    {
        var o = new GenericOwner<string>("value");
        Try("read", () => ClosedRead(o));
        Try("echo", () => ClosedEcho(o, "value"));
        Try("fixed field", () => FixedField(o));
        Try("generic field", () => GenericField(o));
    }
}
