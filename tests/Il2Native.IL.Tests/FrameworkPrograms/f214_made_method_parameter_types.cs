// A generic method made at run time over reference types the program cannot name has the parameter and return types over those arguments, also those the program makes no instance of
// (Func<Person,string>, IList<Person>, a nested IEnumerable<IList<string>>): their names, generic arguments and assignability are the instantiated types', as EnumerableRewriter's ArgsMatch
// compares them.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;

sealed class Person { }
sealed class Place { }

static class Probe
{
    public static IEnumerable<IList<U>> Shape<T, U>(Func<T, U> f, IList<T> items, T[] array, IEnumerable<IList<U>> nested) => nested;
}

static class Program
{
    static string N(Type t) => t.Name + (t.IsGenericType ? "<" + string.Join("|", t.GetGenericArguments().Select(N)) + ">" : "") + (t.IsGenericParameter ? "!" : "");

    static void Main()
    {
        foreach (var names in new[] { new[] { "Person", "Place" } })
        {
            Type t = Type.GetType(names[0])!, u = Type.GetType(names[1])!;
            var made = typeof(Probe).GetMethod("Shape")!.MakeGenericMethod(t, u);
            Console.WriteLine(string.Join(", ", made.GetParameters().Select(p => N(p.ParameterType))) + " -> " + N(made.ReturnType));
            var ps = made.GetParameters();
            Console.WriteLine(ps[0].ParameterType.IsAssignableFrom(typeof(Func<Person, Place>)) + " " + ps[1].ParameterType.IsAssignableFrom(typeof(List<Person>)) + " " + ps[2].ParameterType.IsAssignableFrom(typeof(Person[]))
                + " " + ps[3].ParameterType.IsAssignableFrom(typeof(List<IList<Place>>)) + " " + made.ReturnType.IsAssignableFrom(typeof(List<IList<Place>>)));
            Console.WriteLine((t.MakeArrayType() == typeof(Person[])) + " " + (ps[2].ParameterType == typeof(Person[])) + " " + ps[2].ParameterType.IsArray + " " + N(ps[2].ParameterType.GetElementType()!));
        }
    }
}
