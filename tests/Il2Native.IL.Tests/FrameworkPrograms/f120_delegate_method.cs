// Delegate.Method for the kinds of delegate (what NativeAOT's ReflectionAugments.GetDelegateMethod answers from the function
// pointer): a method group (static, instance, of a generic type, a generic method's instance), a lambda that captures nothing,
// one that captures a local, a local function, a multicast delegate (the last one's), and a delegate made by Delegate.CreateDelegate.
using System;
using System.Collections.Generic;
using System.Reflection;

class Counter
{
    public int N;
    public int Add(int x) => N += x;
    public static string Twice(string s) => s + s;
    public virtual string Name() => "counter";
}
class Special : Counter { public override string Name() => "special"; }

static class Program
{
    static int Square(int x) => x * x;
    static T Same<T>(T x) => x;

    static void Show(string what, Delegate d)
    {
        var m = d.Method;
        Console.WriteLine($"{what}: {m.DeclaringType!.Name}.{m.Name} static={m.IsStatic} params={m.GetParameters().Length} ret={m.ReturnType.Name} generic={m.IsGenericMethod} {(d.Target == null ? "no target" : "target")}");
    }

    static void Main()
    {
        var c = new Counter();
        Func<int, int> sq = Square;
        Func<int, int> add = c.Add;
        Func<string, string> twice = Counter.Twice;
        Show("static", sq);
        Show("instance", add);
        Show("static of class", twice);
        Func<int, int> lam = x => x + 1;
        int k = 5;
        Func<int, int> cap = x => x + k;
        Show("lambda", lam);
        Show("capturing", cap);
        int Local(int x) => x * 3;
        Func<int, int> loc = Local;
        Show("local function", loc);
        Func<int, int> gen = Same<int>;
        Show("generic instance", gen);
        Func<List<int>, int> cnt = l => l.Count;
        Show("lambda over generic", cnt);
        Action<int> push = new List<int>().Add;
        Show("generic type's method", push);
        Func<string> virt = new Special().Name;
        Show("virtual", virt);
        Func<int, int> both = sq + add;
        Show("multicast", both);
        Console.WriteLine(sq.Method == typeof(Program).GetMethod("Square", BindingFlags.NonPublic | BindingFlags.Static));
        Console.WriteLine(sq.Method == ((Func<int, int>)Square).Method);
        Console.WriteLine(add.Method.Invoke(c, new object[] { 4 }));
        Console.WriteLine(gen.Method.MetadataToken == gen.Method.GetGenericMethodDefinition().MetadataToken);
        var made = (Func<int, int>)Delegate.CreateDelegate(typeof(Func<int, int>), c, typeof(Counter).GetMethod("Add")!);
        Console.WriteLine(made.Method.Name + " " + made(1));
    }
}
