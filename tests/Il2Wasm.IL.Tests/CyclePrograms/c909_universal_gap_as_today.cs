// live: 0
// A program that reaches what universal code does not lower yet behaves as without it (lead 210408, 215326): never a wrong result and never a
// stopped compiler, but today's PlatformNotSupportedException. List<T> made over value types named only by strings calls a generic method of
// ThrowHelper from universal code (not lowered yet), and a call through IGet<T> over a value type needs a dispatch adapter (the next phase D
// piece): both throw today's PlatformNotSupportedException, where .NET's own output differs. List<int> is the program's own instance and gives
// .NET's answer. A made Box<Pair>'s method that makes and fills a T[] was refused by the gate until D2 step 2 (universal vectors of value types,
// Lower/UniversalArrays.cs); it is lowered now and gives .NET's answer.
// expect: Pt PlatformNotSupportedException\n
// expect: Pair PlatformNotSupportedException\n
// expect: System.Int32 1 4\n
// expect: adapter PlatformNotSupportedException\n
// expect: box 7 2\n
using System;
using System.Collections;
using System.Collections.Generic;

public struct Pt { public int X; public string? Tag; }
public struct Pair { public long A; public int B; }
public interface IGet<T> { T Get(); void Put(T v); }
public sealed class Holder<T> : IGet<T> { public T Value = default!; public T Get() => Value; public void Put(T v) { Value = v; } }
public interface IArr { int Arr(); int N { get; } }
public sealed class Box<T> : IArr { public T Value = default!; public int N => 7; public int Arr() { var a = new T[2]; a[1] = Value; return a.Length; } }

static class Program
{
    static string Name(string s) => new string(s.ToCharArray());

    static void Main()
    {
        GC.KeepAlive(new Type[] { typeof(Pt), typeof(Pair), typeof(int) });
        foreach (var n in new[] { "Pt", "Pair", "System.Int32" })
        {
            try
            {
                var t = Type.GetType(Name(n))!;
                var l = (IList)Activator.CreateInstance(typeof(List<>).MakeGenericType(t))!;
                object v = n switch { "Pt" => new Pt { X = 1, Tag = "a" }, "Pair" => new Pair { A = 2, B = 3 }, _ => 4 };
                l.Add(v);
                Console.WriteLine(n + " " + l.Count + " " + l[0]);
            }
            catch (Exception e) { Console.WriteLine(n + " " + e.GetType().Name); }
        }
        try
        {
            var g = (IGet<Pt>)Activator.CreateInstance(typeof(Holder<>).MakeGenericType(Type.GetType(Name("Pt"))!))!;
            g.Put(new Pt { X = 5, Tag = "b" });
            Console.WriteLine("adapter " + g.Get().X);
        }
        catch (Exception e) { Console.WriteLine("adapter " + e.GetType().Name); }
        IArr? box = null;
        try
        {
            box = (IArr)Activator.CreateInstance(typeof(Box<>).MakeGenericType(Type.GetType(Name("Pair"))!))!;
            Console.Write("box " + box.N + " ");
            Console.WriteLine(box.Arr());
        }
        catch (Exception e) { Console.WriteLine((box == null ? "made " : "") + e.GetType().Name); }
    }
}
