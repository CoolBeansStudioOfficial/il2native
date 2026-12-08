// A delegate over a method of a type with a static constructor: making the delegate does not run it, the first call through the
// delegate does (once), for a static method, a generic class's, and a struct's instance method.
using System;

public sealed class Payload { public int Value; }

public static class StaticOwner<T>
{
    public static int Runs;
    static StaticOwner() { Runs++; Console.WriteLine("StaticOwner cctor"); }
    public static int Read(Payload first, Payload second) => first.Value + second.Value;
}

public static class Plain
{
    static Plain() { Console.WriteLine("Plain cctor"); }
    public static int Twice(int x) => x * 2;
}

public struct ValueOwner
{
    public Payload Value;
    static ValueOwner() { Console.WriteLine("ValueOwner cctor"); }
    public ValueOwner(Payload value) { Value = value; }
    public int Read(Payload other) => Value.Value + other.Value;
}

static class Program
{
    static void Main()
    {
        var first = new Payload { Value = 13 };
        var second = new Payload { Value = 12 };
        Func<Payload, Payload, int> read = StaticOwner<int>.Read;
        Console.WriteLine("made " + StaticOwner<string>.Runs);
        Console.WriteLine(read(first, second) + " " + StaticOwner<int>.Runs);
        Console.WriteLine(read(first, second) + " " + StaticOwner<int>.Runs);
        Func<int, int> twice = Plain.Twice;
        Console.WriteLine("made twice");
        Console.WriteLine(twice(4));
        Func<Payload, int> instance;
        {
            var owner = new ValueOwner(first);
            Console.WriteLine("owner made");
            instance = owner.Read;
        }
        Console.WriteLine(instance(second));
    }
}
