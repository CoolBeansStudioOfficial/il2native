// Values (design-lead-6 DECISIONs 00:20 and 00:22, test 778): a type test against a canonical form in shared code filters
// as object. Is<T> and IsList<T> are compiled once for every reference type (T is __Canon there), and each is called only
// with one exact type, so a filter that narrowed by __Canon would wrongly prove (or wrongly refute) the test. The output is .NET's.
using System;
using System.Collections.Generic;

sealed class Dog { }

static class Program
{
    static bool Is<T>(object o) => o is T;
    static bool IsList<T>(object o) => o is List<T>;
    static T? As<T>(object o) where T : class => o as T;

    static void Main()
    {
        Console.WriteLine(Is<Dog>(new Dog()));
        Console.WriteLine(Is<string>(new Dog()));
        Console.WriteLine(IsList<string>(new List<string>()));
        Console.WriteLine(IsList<object>(new List<string>()));
        Console.WriteLine(As<Dog>(new Dog()) != null);
        Console.WriteLine(As<string>(new Dog()) == null);
    }
}
