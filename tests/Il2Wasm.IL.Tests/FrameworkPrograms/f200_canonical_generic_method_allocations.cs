// An object allocated inside shared generic method code has the exact type of the method's instantiation: the iterator a made Enumerable.Where (and a method of the
// program's own) returns over a made element type is an IEnumerable<Person> (a cast, a type test and an interface call all see it), with its own name, base and interfaces. Also a made
// type whose base class is a shared generic type has its hidden type-id word after all its fields.
// The iterator's name is LINQ's size-optimized one, .NET's browser target's (E6, Substitutions.cs: IsSizeOptimized=true);
// linux-x64's oracle runs the speed-optimized path (ArrayWhereIterator), so the expected text is given.
// expect: SizeOptIListWhereIterator`1 True Person True True 1 True\n
// expect: Ann\n
// expect: Iter`1 True Person True True 1 True\n
// expect: Ann\n
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;

sealed record Person(string Name, int Age);

static class Mine
{
    public sealed class Iter<T> : IEnumerable<T>
    {
        readonly T[] _a; readonly Func<T, bool> _p;
        public Iter(T[] a, Func<T, bool> p) { _a = a; _p = p; }
        public IEnumerator<T> GetEnumerator() { foreach (var x in _a) if (_p(x)) yield return x; }
        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
    }
    public static IEnumerable<T> Pick<T>(T[] a, Func<T, bool> p) => new Iter<T>(a, p);
}

static class Program
{
    static void Describe(object o)
    {
        var t = o.GetType();
        Console.WriteLine(t.Name + " " + t.IsGenericType + " " + t.GetGenericArguments()[0].Name + " " + (o is IEnumerable<Person>) + " " + (o is System.Collections.IEnumerable)
            + " " + t.GetInterfaces().Count(i => i.IsGenericType && i == typeof(IEnumerable<Person>)) + " " + typeof(IEnumerable<Person>).IsAssignableFrom(t));
        Console.WriteLine(string.Join(",", ((IEnumerable<Person>)o).Select(p => p.Name)));
    }

    static void Main()
    {
        var people = new[] { new Person("Ann", 31), new Person("Bob", 25) };
        Func<Person, bool> pred = p => p.Age > 26;
        foreach (var name in new[] { "Person" })
        {
            Type element = Type.GetType(name)!;
            MethodInfo where = typeof(Enumerable).GetMethods().First(m => m.Name == "Where" && m.GetParameters()[1].ParameterType.GetGenericArguments().Length == 2);
            Describe(where.MakeGenericMethod(element).Invoke(null, new object[] { people, pred })!);
            Describe(typeof(Mine).GetMethod("Pick")!.MakeGenericMethod(element).Invoke(null, new object[] { people, pred })!);
        }
    }
}
