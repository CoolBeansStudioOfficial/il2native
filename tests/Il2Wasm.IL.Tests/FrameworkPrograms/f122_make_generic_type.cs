// Type.MakeGenericType over what the dataflow can see (ILLink's Type_MakeGenericType: the definition and the arguments named
// in the code, or reaching it through locals and parameters): the instances are made, can be created and read. As NativeAOT, an
// instance the compiler could not see is not made at run time (here PlatformNotSupportedException).
using System;
using System.Collections.Generic;
using System.Linq;

class Box<T> { public T Value; public override string ToString() => "Box<" + typeof(T).Name + ">(" + Value + ")"; }
struct Pair<A, B> { public A First; public B Second; }

static class Program
{
    static Type Wrap(Type definition, Type argument) => definition.MakeGenericType(argument);

    static void Main()
    {
        var open = typeof(Box<>);
        var t1 = open.MakeGenericType(typeof(int));
        Console.WriteLine($"{t1.Name} {t1} {t1.IsGenericType} {t1.IsGenericTypeDefinition} {t1.GetGenericArguments()[0].Name} {t1.GetGenericTypeDefinition() == open}");
        var o = Activator.CreateInstance(t1)!;
        t1.GetField("Value")!.SetValue(o, 42);
        Console.WriteLine(o);
        Type[] ts = { typeof(string), typeof(double) };
        var t2 = typeof(Dictionary<,>).MakeGenericType(ts);
        Console.WriteLine(t2);
        var d = (System.Collections.IDictionary)Activator.CreateInstance(t2)!;
        d["pi"] = 3.5;
        Console.WriteLine(d.Count + " " + d["pi"]);
        var t3 = typeof(Nullable<>).MakeGenericType(typeof(long));
        Console.WriteLine(t3 + " " + Nullable.GetUnderlyingType(t3));
        var t4 = Wrap(typeof(Box<>), typeof(char));
        Console.WriteLine(t4);
        var t5 = typeof(List<>).MakeGenericType(typeof(Box<string>));
        Console.WriteLine(t5 + " " + (Activator.CreateInstance(t5) as System.Collections.IList)!.Count);
        // (an instance the program does not name anywhere else: its members are there to be read too)
        var pair = Activator.CreateInstance(typeof(Pair<,>).MakeGenericType(typeof(int), typeof(string)))!;
        pair.GetType().GetField("Second")!.SetValue(pair, "two");
        Console.WriteLine(pair.GetType().GetField("Second")!.GetValue(pair));
    }
}
