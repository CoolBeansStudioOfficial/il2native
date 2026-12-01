// Attribute queries read each attribute class's [AttributeUsage]: Inherited decides what a derived type sees, AllowMultiple what a type can carry; an interface's
// attributes are not those of the interfaces that extend it or the classes that implement it. The attribute class is not named by any query.
using System;
using System.Reflection;

[AttributeUsage(AttributeTargets.All, Inherited = false, AllowMultiple = true)]
public class BaseMarkerAttribute(int value) : Attribute
{
    public int Value { get; } = value;
}
public sealed class DerivedMarkerAttribute(int value) : BaseMarkerAttribute(value);

[DerivedMarker(1), DerivedMarker(2)] public class Base;
public class Child : Base;
[DerivedMarker(3)] public class Override : Base;
[BaseMarker(5)] public class NonInheritedBase;
public class NonInheritedChild : NonInheritedBase;
[DerivedMarker(7)] public interface ITagged;
public interface IExtended : ITagged;
public class Implementation : IExtended;

static class Program
{
    static string Values<T>(T[] a) where T : BaseMarkerAttribute { var s = ""; foreach (var x in a) s += x.Value + ","; return s; }

    static void Main()
    {
        Console.WriteLine(Values((DerivedMarkerAttribute[])typeof(Base).GetCustomAttributes<DerivedMarkerAttribute>()));
        Console.WriteLine(Values((BaseMarkerAttribute[])typeof(Child).GetCustomAttributes<BaseMarkerAttribute>(true)));
        Console.WriteLine(Values((DerivedMarkerAttribute[])typeof(Override).GetCustomAttributes<DerivedMarkerAttribute>()));
        Console.WriteLine(typeof(Child).IsDefined(typeof(DerivedMarkerAttribute), true) + " " + typeof(Child).IsDefined(typeof(DerivedMarkerAttribute), false));
        Console.WriteLine(typeof(NonInheritedChild).IsDefined(typeof(BaseMarkerAttribute), true) + " " + (typeof(NonInheritedChild).GetCustomAttribute<BaseMarkerAttribute>() is not null));
        Console.WriteLine(typeof(ITagged).GetCustomAttribute<DerivedMarkerAttribute>()?.Value + " " + typeof(IExtended).IsDefined(typeof(DerivedMarkerAttribute), true) + " " + typeof(Implementation).IsDefined(typeof(DerivedMarkerAttribute), true));
    }
}
