// An object allocated inside shared generic method code has the exact type of the method's instantiation: the iterator Enumerable.Where makes over a made element type
// is an IEnumerable<Person>, with its own name and interfaces.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;

sealed record Person(string Name, int Age);

static class Program
{
    static void Main()
    {
        var people = new[] { new Person("Ann", 31), new Person("Bob", 25) };
        Type element = Type.GetType(new[] { "Person", "Other" }[0])!;
        MethodInfo where = typeof(Enumerable).GetMethods().First(m => m.Name == "Where" && m.GetParameters()[1].ParameterType.GetGenericArguments().Length == 2);
        MethodInfo made = where.MakeGenericMethod(element);
        Func<Person, bool> pred = p => p.Age > 26;
        object result = made.Invoke(null, new object[] { people, pred })!;
        object mine; try { mine = typeof(Mine).GetMethod("Pick")!.MakeGenericMethod(element).Invoke(null, new object[] { people, pred })!; } catch (Exception e) { Console.WriteLine((e.InnerException ?? e).Message); return; }
        Console.WriteLine("last " + Mine.Last);
        foreach (var it in mine.GetType().GetInterfaces()) Console.WriteLine("if " + it.Name + " " + (it == typeof(IEnumerable<Person>)) + " " + it.IsGenericType + " " + it.IsAssignableFrom(mine.GetType()));
        Console.WriteLine("main " + mine.GetType().Name + " " + mine.GetType().GetInterfaces().Length + " " + (mine is System.Collections.IEnumerable) + " " + (mine is IEnumerable<Person>));
        Console.WriteLine("mine " + mine.GetType().Name + " " + (mine is IEnumerable<Person>) + " " + string.Join(",", (IEnumerable<Person>)mine));
        var rt = result.GetType();
        try { Console.WriteLine("n=" + rt.Name); } catch (Exception e) { Console.WriteLine("name " + e.GetType().Name); }
        try { Console.WriteLine("g=" + rt.IsGenericType + " " + rt.GetGenericArguments().Length); } catch (Exception e) { Console.WriteLine("gen " + e.GetType().Name); }
        try { Console.WriteLine("f=" + rt.FullName); } catch (Exception e) { Console.WriteLine("full " + e.GetType().Name); }
        try { Console.WriteLine("b=" + rt.BaseType); } catch (Exception e) { Console.WriteLine("base " + e.GetType().Name); }
        Console.WriteLine((result is IEnumerable<Person>) + " " + rt.GetInterfaces().Length);
        Console.WriteLine(string.Join(",", (IEnumerable<Person>)result));
    }
}
sealed class Other { }
static class Mine
{
    public sealed class Iter<T> : IEnumerable<T>
    {
        readonly T[] _a; readonly Func<T, bool> _p;
        public Iter(T[] a, Func<T, bool> p) { _a = a; _p = p; }
        public IEnumerator<T> GetEnumerator() { foreach (var x in _a) if (_p(x)) yield return x; }
        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
    }
    public static string Last = "";
    public static IEnumerable<T> Pick<T>(T[] a, Func<T, bool> p) { Last = typeof(T).Name + " " + typeof(Iter<T>).Name; var r = new Iter<T>(a, p); try { Last += " / " + r.GetType().Name; } catch (Exception e) { Last += " / " + e.GetType().Name + e.Message; } return r; }
}
