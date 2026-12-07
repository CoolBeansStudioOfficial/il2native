// E4b: a preallocated RuntimeType's identity hash (the header's lazily written word, Rt.HashOf) is the object's: the same by every
// path to the type, stable, and the key a hashed collection finds it by. Only equalities are printed (.NET's values differ).
// typeof-no-call: Program.Main
using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;

class A { }
class B : A { }
enum Color { Red, Green }

static class Program
{
    [MethodImpl(MethodImplOptions.NoInlining)]
    static object Make(int k) => k switch { 0 => new A(), 1 => new B(), _ => Color.Green };

    static void Main()
    {
        int h1 = typeof(B).GetHashCode();
        int h2 = Make(1).GetType().GetHashCode();
        int h3 = RuntimeHelpers.GetHashCode(typeof(B));
        Console.WriteLine("hash: " + (h1 == h2) + " " + (h1 == h3) + " " + (h1 == typeof(B).GetHashCode()));
        // (the hash taken through GetType first, then typeof)
        int e1 = Make(2).GetType().GetHashCode();
        Console.WriteLine("enum hash: " + (e1 == typeof(Color).GetHashCode()));
        var byType = new Dictionary<Type, string> { [typeof(A)] = "a", [typeof(B)] = "b", [typeof(Color)] = "color", [typeof(int)] = "int" };
        for (int k = 0; k < 3; k++) Console.WriteLine("lookup " + k + ": " + byType[Make(k).GetType()]);
        Console.WriteLine("int: " + byType[5.GetType()]);
        var set = new HashSet<Type> { typeof(A), Make(0).GetType(), typeof(B), Make(1).GetType() };
        Console.WriteLine("set: " + set.Count);
        // (a lock on a type object: its header's word is the monitor's too)
        int ha = typeof(A).GetHashCode();
        lock (typeof(A)) { lock (Make(0).GetType()) Console.WriteLine("locked: " + System.Threading.Monitor.IsEntered(typeof(A))); }
        Console.WriteLine("a hash after lock: " + (typeof(A).GetHashCode() == ha));
        Console.WriteLine("hash after lock: " + (typeof(B).GetHashCode() == h1));
    }
}
