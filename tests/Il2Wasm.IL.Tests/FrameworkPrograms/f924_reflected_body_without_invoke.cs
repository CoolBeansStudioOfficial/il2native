// The reflection invoker gate (IL2WASM_NO_REFLECT_INVOKER_GATE; STATUS 16): a reflected method's body is kept only once InternalInvoke is marked.
// A delegate made by CreateDelegate (static, and closed over an instance) with no MethodInfo.Invoke anywhere must still have its body (.NET's
// answer, not a trap). (MethodHandle.GetFunctionPointer is not implemented yet: NotSupportedException, docs/STATUS.md.) Also merged dispatch (D5): a virtual call over List<A>/List<B>'s
// GetEnumerator through IEnumerable, and a struct implementation beside them.
using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;

public sealed class A { public override string ToString() => "a"; }
public sealed class B { public override string ToString() => "b"; }
public struct SEnum : IEnumerable { public IEnumerator GetEnumerator() { yield return "s1"; yield return "s2"; } }

public sealed class Counter { public int Step, Total; public int Add(int x) => Total += x * Step; }

public static class Target
{
    public static int Twice(int x) => x * 2;
    public static string Greet(string s) => "hi " + s;
}

static class Program
{
    static string Name(string s) => new string(s.ToCharArray());

    static string Join(IEnumerable e) { var r = ""; foreach (var o in e) r += o; return r; }

    static void Main()
    {
        var t = typeof(Target);
        var twice = (Func<int, int>)Delegate.CreateDelegate(typeof(Func<int, int>), t.GetMethod(Name("Twice"))!);
        Console.WriteLine("static " + twice(21));
        var w = new Counter { Step = 3 };
        var add = (Func<int, int>)typeof(Counter).GetMethod(Name("Add"))!.CreateDelegate(typeof(Func<int, int>), w);
        Console.WriteLine("closed " + add(4) + " " + add(4));
        var greet = (Func<string, string>)t.GetMethod(Name("Greet"))!.CreateDelegate(typeof(Func<string, string>));
        Console.WriteLine("delegate " + greet("there"));

        IEnumerable[] all = { new List<A> { new A(), new A() }, new List<B> { new B() }, new SEnum() };
        foreach (var e in all) Console.Write(Join(e) + " ");
        Console.WriteLine();
    }
}
