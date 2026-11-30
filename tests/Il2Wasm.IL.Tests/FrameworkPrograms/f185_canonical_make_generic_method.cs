// MakeGenericMethod over reference types the program never names (the method's definition is found by reflection, its argument by name): the shared canonical
// body runs for each, told its instantiation by the call.
using System;

static class Util
{
    public static string NameOf<U>() where U : class => typeof(U).Name;
    public static bool Is<U>(object o) where U : class => o is U;
    public static string Pair<A, B>(A a, B b) where A : class where B : class => typeof(A).Name + "/" + typeof(B).Name + ":" + a + b;
}
sealed class Apple { public override string ToString() => "apple"; }
sealed class Pear { public override string ToString() => "pear"; }

static class Program
{
    static void Main()
    {
        GC.KeepAlive(new Type[] { typeof(Apple), typeof(Pear) });
        object apple = new Apple(), pear = new Pear();
        foreach (var name in new[] { "Apple", "Pear" })
        {
            var arg = Type.GetType(name)!;
            var nameOf = typeof(Util).GetMethod("NameOf")!.MakeGenericMethod(arg);
            var isU = typeof(Util).GetMethod("Is")!.MakeGenericMethod(arg);
            var pair = typeof(Util).GetMethod("Pair")!.MakeGenericMethod(arg, typeof(string));
            Console.WriteLine(nameOf.Invoke(null, null) + " " + isU.Invoke(null, new[] { apple }) + " " + isU.Invoke(null, new[] { pear }));
            Console.WriteLine(pair.Invoke(null, new object[] { name == "Apple" ? apple : pear, "x" }));
            try { pair.Invoke(null, new object[] { name == "Apple" ? pear : apple, "x" }); Console.WriteLine("accepted"); }
            catch (ArgumentException e) { Console.WriteLine(e.GetType().Name + ": " + e.Message); }
            Console.WriteLine(nameOf.GetGenericArguments()[0].Name + " " + nameOf.IsGenericMethod + " " + nameOf.ContainsGenericParameters + " " + nameOf.Equals(typeof(Util).GetMethod("NameOf")!.MakeGenericMethod(arg)) + " " + (nameOf.GetGenericMethodDefinition() == typeof(Util).GetMethod("NameOf")));
        }
    }
}
