// Generic methods called from shared canonical code over its type arguments (NativeAOT's generic method dictionaries: the hidden context): the callee looks up
// typeof(U), `o is U`, new U[n], new Holder<U>() and a second parameter, for the exact instance its caller made.
using System;

sealed class Holder<T> where T : class
{
    public string Kind() => typeof(T).Name;
}
static class Util
{
    public static string NameOf<U>() where U : class => typeof(U).Name;
    public static bool Is<U>(object o) where U : class => o is U;
    public static int Length<U>(int n) where U : class => new U[n].Length;
    public static string Pair<A, B>() where A : class where B : class => typeof(A).Name + "/" + typeof(B).Name;
    public static string Kind<U>() where U : class => new Holder<U>().Kind();
    public static string Chain<U>() where U : class => NameOf<U>() + Pair<U, U>();
}
sealed class Maker<T> where T : class
{
    public string Name() => Util.NameOf<T>();
    public bool Is(object o) => Util.Is<T>(o);
    public int Length(int n) => Util.Length<T>(n);
    public string Pair() => Util.Pair<T, string>() + " " + Util.Pair<string, T>();
    public string Kind() => Util.Kind<T>();
    public string Chain() => Util.Chain<T>();
}
sealed class Apple { }
sealed class Pear { }

static class Program
{
    static void Main()
    {
        GC.KeepAlive(new Type[] { typeof(Apple), typeof(Pear) }); GC.KeepAlive(new Apple[0]); GC.KeepAlive(new Pear[0]);
        object apple = new Apple(), pear = new Pear();
        foreach (var name in new[] { "Apple", "Pear" })
        {
            var maker = Activator.CreateInstance(typeof(Maker<>).MakeGenericType(Type.GetType(name)!))!;
            var t = maker.GetType();
            Console.WriteLine(t.GetMethod("Name")!.Invoke(maker, null) + " " + t.GetMethod("Pair")!.Invoke(maker, null) + " " + t.GetMethod("Kind")!.Invoke(maker, null) + " " + t.GetMethod("Chain")!.Invoke(maker, null));
            Console.WriteLine(t.GetMethod("Is")!.Invoke(maker, new[] { apple }) + " " + t.GetMethod("Is")!.Invoke(maker, new[] { pear }) + " " + t.GetMethod("Length")!.Invoke(maker, new object[] { 3 }));
        }
    }
}
