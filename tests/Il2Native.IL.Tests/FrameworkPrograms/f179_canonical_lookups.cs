// The lookups of shared canonical code for an instance method: typeof(T), `o is T`, (T)o and new T[n] of a type argument the compiler never names,
// and new Holder<T>() (a made instance inside made-instance code), each answered for the exact instance.
// IL2NATIVE_DICT_BREAK=1 (every lookup reads the dictionary's first slot) answers with the wrong types.
using System;

sealed class Holder<T> where T : class
{
    public T? Value;
    public string Kind() => typeof(T).Name;
}
sealed class Maker<T> where T : class
{
    public string Name() => typeof(T).Name + " " + typeof(Holder<T>).Name;
    public bool Is(object o) => o is T;
    public object As(object o) => (T)o;
    public int ArrayLength(int n) => new T[n].Length;
    public string ArrayType(int n) => new T[n].GetType().Name;
    public string HolderKind() => new Holder<T>().Kind();
    public T? Take(object o) { var h = new Holder<T>(); h.Value = o as T; return h.Value; }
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
            Console.WriteLine(t.GetMethod("Name")!.Invoke(maker, null));
            Console.WriteLine(t.GetMethod("Is")!.Invoke(maker, new[] { apple }) + " " + t.GetMethod("Is")!.Invoke(maker, new[] { pear }));
            try { Console.WriteLine(t.GetMethod("As")!.Invoke(maker, new[] { name == "Apple" ? pear : apple })); }
            catch (System.Reflection.TargetInvocationException e) { Console.WriteLine(e.InnerException!.GetType().Name + ": " + e.InnerException.Message); }
            Console.WriteLine(t.GetMethod("As")!.Invoke(maker, new[] { name == "Apple" ? apple : pear })!.GetType().Name);
            Console.WriteLine(t.GetMethod("ArrayLength")!.Invoke(maker, new object[] { 3 }) + " " + t.GetMethod("ArrayType")!.Invoke(maker, new object[] { 2 }));
            Console.WriteLine(t.GetMethod("HolderKind")!.Invoke(maker, null));
            Console.WriteLine(t.GetMethod("Take")!.Invoke(maker, new[] { apple }) == null ? "null" : "taken");
        }
    }
}
