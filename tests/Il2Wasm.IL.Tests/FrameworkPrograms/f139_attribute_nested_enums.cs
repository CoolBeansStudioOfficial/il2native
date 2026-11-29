// Attributes whose arguments are enums nested in a generic class (Outer<int>.Code, Outer<long>.Code), arrays of them, boxed ones,
// named arguments, a null array, and a generic attribute class over such an enum.
using System;
using System.Reflection;

public class Outer<T>
{
    public enum Code : ushort { Answer = 42 }
}
public sealed class MarkerAttribute(Outer<int>.Code value, Outer<long>.Code[] values, object boxed) : Attribute
{
    public Outer<int>.Code Value { get; } = value;
    public Outer<long>.Code[] Values { get; } = values;
    public object Boxed { get; } = boxed;
    public object? Named { get; set; }
    public Outer<int>.Code[] Empty { get; set; } = new Outer<int>.Code[1];
    public Outer<int>.Code[]? Null { get; set; } = new Outer<int>.Code[1];
}
public sealed class GenericMarkerAttribute<T>(T value) : Attribute
{
    public T Value { get; } = value;
}
[Marker(Outer<int>.Code.Answer, new[] { Outer<long>.Code.Answer }, Outer<long>.Code.Answer,
    Named = Outer<int>.Code.Answer, Empty = new Outer<int>.Code[0], Null = null)]
[GenericMarker<Outer<int>.Code>(Outer<int>.Code.Answer)]
public class Target;

static class Program
{
    static void Main()
    {
        var marker = typeof(Target).GetCustomAttribute<MarkerAttribute>();
        Console.WriteLine(marker != null);
        if (marker != null)
        {
            Console.WriteLine(marker.Value);
            Console.WriteLine(marker.Values.Length + " " + marker.Values[0]);
            Console.WriteLine(marker.Boxed.GetType() == typeof(Outer<long>.Code));
            Console.WriteLine(marker.Named?.GetType() == typeof(Outer<int>.Code));
            Console.WriteLine(marker.Empty.Length + " " + (marker.Null is null));
        }
        var generic = typeof(Target).GetCustomAttribute<GenericMarkerAttribute<Outer<int>.Code>>();
        Console.WriteLine(generic != null);
        if (generic != null) Console.WriteLine(generic.Value);
        Console.WriteLine(typeof(Target).GetCustomAttributes(false).Length);
    }
}
