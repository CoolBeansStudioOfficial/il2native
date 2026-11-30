// Arrays of made instances are first-class: `new Holder<T>[n]` inside shared code, Array.CreateInstance and MakeArrayType over a made type, and arrays of
// reference types the program makes no arrays of; their exact type, covariance check, clone and interfaces are right.
using System;
using System.Collections.Generic;

sealed class Holder<T> where T : class { public T? Value; }
sealed class Maker<T> where T : class
{
    public Array Make(int n) => new Holder<T>[n];
    public Array Plain(int n) => new T[n];
    public bool Is(object o) => o is Holder<T>[];
    public bool IsList(object o) => o is IList<Holder<T>>;
}
sealed class Apple { }
sealed class Pear { }

static class Program
{
    static void Main()
    {
        GC.KeepAlive(new Type[] { typeof(Apple), typeof(Pear) });
        foreach (var name in new[] { "Apple", "Pear" })
        {
            var arg = Type.GetType(name)!;
            var made = typeof(Holder<>).MakeGenericType(arg);
            var maker = Activator.CreateInstance(typeof(Maker<>).MakeGenericType(arg))!;
            var mt = maker.GetType();
            var arr = (Array)mt.GetMethod("Make")!.Invoke(maker, new object[] { 3 })!;
            Console.WriteLine(arr.GetType().Name + " " + arr.Length + " " + arr.GetType().GetElementType()!.Name + " " + (arr.GetType() == made.MakeArrayType()) + " " + arr.GetType().IsArray);
            var viaCreate = Array.CreateInstance(made, 2);
            Console.WriteLine(viaCreate.GetType().Name + " " + (viaCreate.GetType() == arr.GetType()) + " " + mt.GetMethod("Is")!.Invoke(maker, new object[] { arr }) + " " + mt.GetMethod("IsList")!.Invoke(maker, new object[] { arr }));
            var plain = (Array)mt.GetMethod("Plain")!.Invoke(maker, new object[] { 2 })!;
            Console.WriteLine(plain.GetType().Name + " " + plain.Length + " " + (plain.GetType() == arg.MakeArrayType()));
            var holder = Activator.CreateInstance(made)!;
            arr.SetValue(holder, 1);
            Console.WriteLine((arr.GetValue(1) == holder) + " " + (arr.GetValue(0) == null));
            var other = Activator.CreateInstance(typeof(Holder<>).MakeGenericType(Type.GetType(name == "Apple" ? "Pear" : "Apple")!))!;
            try { arr.SetValue(other, 0); Console.WriteLine("accepted"); } catch (InvalidCastException e) { Console.WriteLine(e.GetType().Name); } catch (ArrayTypeMismatchException e) { Console.WriteLine(e.GetType().Name); }
            var copy = (Array)arr.Clone();
            Console.WriteLine(copy.GetType().Name + " " + copy.Length + " " + (copy.GetValue(1) == holder) + " " + (copy.GetType() == arr.GetType()));
        }
    }
}
