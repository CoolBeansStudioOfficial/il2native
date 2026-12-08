// f598: virtual and interface calls whose slot's owner holds a canonical form (shift 2, the canonical cone; case List<__Canon>).
// In Work<__Canon> (20 instantiations made by MakeGenericType), `b.Hit()` calls Base<__Canon>::Hit and `s.Put(..)` calls
// ISink<__Canon>::Put, on objects of exact compile-time types (Sub<R3>, Sink<R3>). Their cone was empty, and no exact type casts
// to a canonical form, so the solve found no implementation on them: the calls had no effects and the second read of
// Program.Log was folded into the first (main printed r*100+7, .NET r*100+r+7). The solve now takes the slot as the exact
// type's own base or interface with the same canonical form has it (Base<R3>::Hit), as the shared vtable call does.
using System;
using System.Collections.Generic;
public interface IWork { int Run(object b, object s); }
public class Base<T> { public virtual int Hit() { Program.Log += 1000; return 0; } }
public sealed class Sub<T> : Base<T> { public int K; public override int Hit() { Program.Log += K; return K; } }
public interface ISink<T> { int Put(List<T> v); }
public sealed class Sink<T> : ISink<T> { readonly int k; public Sink(int k) { this.k = k; } public int Put(List<T> v) { Program.Log += k + v.Count; return k; } }
public sealed class Work<T> : IWork
{
    public int Run(object o, object p)
    {
        var b = (Base<T>)o;
        int a = Program.Log;
        int r = b.Hit();
        int x = r * 100 + (Program.Log - a) + (o is Base<T> ? 7 : 0);
        var s = (ISink<T>)p;
        a = Program.Log;
        r = s.Put(new List<T>());
        return x * 10000 + r * 100 + (Program.Log - a);
    }
}
public sealed class R0 { }
public sealed class R1 { }
public sealed class R2 { }
public sealed class R3 { }
public sealed class R4 { }
public sealed class R5 { }
public sealed class R6 { }
public sealed class R7 { }
public sealed class R8 { }
public sealed class R9 { }
public sealed class R10 { }
public sealed class R11 { }
public sealed class R12 { }
public sealed class R13 { }
public sealed class R14 { }
public sealed class R15 { }
public sealed class R16 { }
public sealed class R17 { }
public sealed class R18 { }
public sealed class R19 { }
public static class Program
{
    public static int Log;
    static void Main()
    {
        var types = new Type[] { typeof(R0), typeof(R1), typeof(R2), typeof(R3), typeof(R4), typeof(R5), typeof(R6), typeof(R7), typeof(R8), typeof(R9), typeof(R10), typeof(R11), typeof(R12), typeof(R13), typeof(R14), typeof(R15), typeof(R16), typeof(R17), typeof(R18), typeof(R19) };
        var bases = new object[] { new Sub<R0> { K = 1 }, new Sub<R1> { K = 2 }, new Sub<R2> { K = 3 }, new Sub<R3> { K = 4 }, new Sub<R4> { K = 5 }, new Sub<R5> { K = 6 }, new Sub<R6> { K = 7 }, new Sub<R7> { K = 8 }, new Sub<R8> { K = 9 }, new Sub<R9> { K = 10 }, new Sub<R10> { K = 11 }, new Sub<R11> { K = 12 }, new Sub<R12> { K = 13 }, new Sub<R13> { K = 14 }, new Sub<R14> { K = 15 }, new Sub<R15> { K = 16 }, new Sub<R16> { K = 17 }, new Sub<R17> { K = 18 }, new Sub<R18> { K = 19 }, new Sub<R19> { K = 20 } };
        var sinks = new object[] { new Sink<R0>(2), new Sink<R1>(3), new Sink<R2>(4), new Sink<R3>(5), new Sink<R4>(6), new Sink<R5>(7), new Sink<R6>(8), new Sink<R7>(9), new Sink<R8>(10), new Sink<R9>(11), new Sink<R10>(12), new Sink<R11>(13), new Sink<R12>(14), new Sink<R13>(15), new Sink<R14>(16), new Sink<R15>(17), new Sink<R16>(18), new Sink<R17>(19), new Sink<R18>(20), new Sink<R19>(21) };
        long sum = 0;
        for (int i = 0; i < types.Length; i++)
        {
            var w = (IWork)Activator.CreateInstance(typeof(Work<>).MakeGenericType(Type.GetType(types[i].Name)!))!;
            int x = w.Run(bases[i], sinks[i]);
            Console.Write(x + " ");
            sum += x;
        }
        Console.WriteLine();
        Console.WriteLine(sum + " " + Log);
    }
}
