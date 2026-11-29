// MethodBase.Invoke, ConstructorInfo.Invoke, FieldInfo and PropertyInfo access (SPEC 6.6) with boxing and unboxing as .NET does,
// the exceptions .NET throws (a wrong argument count or type, a null or wrong target, an exception of the callee wrapped in
// TargetInvocationException), ref and out arguments written back, virtual dispatch, nullable and enum arguments, and results.
using System;
using System.Collections.Generic;
using System.Reflection;

enum Level : short { Low = 1, High = 2 }
struct Money { public decimal Amount; public string Currency; public Money(decimal a, string c) { Amount = a; Currency = c; } public override string ToString() => Amount + Currency; }

interface IShape { string Name(); }
abstract class Base : IShape
{
    public abstract string Kind();
    public virtual string Describe() => "base " + Kind();
    public string Name() => "named " + Kind();
}
class Derived : Base
{
    public override string Kind() => "derived";
    public override string Describe() => "derived " + Kind();
}

class Service
{
    public string Greet(string who, int times = 2) => string.Concat(Enumerable_Repeat(who, times));
    static string Enumerable_Repeat(string s, int n) { var r = ""; for (int i = 0; i < n; i++) r += s; return r; }
    public int Add(int a, int b) => a + b;
    public long Widen(long v) => v * 2;
    public double Half(double d) => d / 2;
    public Level Next(Level l) => l == Level.Low ? Level.High : Level.Low;
    public int? Maybe(int? v) => v.HasValue ? v + 1 : null;
    public Money Pay(Money m, decimal extra) => new Money(m.Amount + extra, m.Currency);
    public void Nothing() { }
    public object Null() => null;
    public bool TryHalve(int v, out int half) { half = v / 2; return v % 2 == 0; }
    public void Bump(ref int counter) { counter += 10; }
    public void Swap(ref string a, ref string b) { var t = a; a = b; b = t; }
    public void Fill(out string s, out Level l) { s = "filled"; l = Level.High; }
    public int Sum(params int[] xs) { int t = 0; foreach (var x in xs) t += x; return t; }
    public static int Twice(int x) => 2 * x;
    public int Fail(string why) => throw new ArgumentOutOfRangeException(why);
    public string Env() => "env";
    public T Echo<T>(T value) => value;
    public IEnumerable<int> Count(int n) { for (int i = 0; i < n; i++) yield return i; }
}

static class Program
{
    static string Show(object o) => o == null ? "null" : o.GetType().Name + ":" + o;

    static void Main()
    {
        var s = new Service();
        var t = typeof(Service);
        Console.WriteLine(Show(t.GetMethod("Add")!.Invoke(s, new object[] { 3, 4 })));
        Console.WriteLine(Show(t.GetMethod("Widen")!.Invoke(s, new object[] { 5L })));
        Console.WriteLine(Show(t.GetMethod("Half")!.Invoke(s, new object[] { 5.0 })));
        Console.WriteLine(Show(t.GetMethod("Next")!.Invoke(s, new object[] { Level.Low })));
        Console.WriteLine(Show(t.GetMethod("Maybe")!.Invoke(s, new object[] { 4 })));
        Console.WriteLine(Show(t.GetMethod("Maybe")!.Invoke(s, new object[] { null })));
        Console.WriteLine(Show(t.GetMethod("Pay")!.Invoke(s, new object[] { new Money(5m, "EUR"), 2.5m })));
        Console.WriteLine(Show(t.GetMethod("Nothing")!.Invoke(s, null)));
        Console.WriteLine(Show(t.GetMethod("Null")!.Invoke(s, null)));
        Console.WriteLine(Show(t.GetMethod("Twice")!.Invoke(null, new object[] { 21 })));
        Console.WriteLine(Show(t.GetMethod("Greet")!.Invoke(s, new object[] { "ab", 3 })));
        Console.WriteLine(Show(t.GetMethod("Greet")!.Invoke(s, new object[] { "ab", Type.Missing })));
        Console.WriteLine(Show(t.GetMethod("Sum")!.Invoke(s, new object[] { new[] { 1, 2, 3 } })));
        // widening conversions of arguments: an int for a long, an enum's underlying value
        Console.WriteLine(Show(t.GetMethod("Widen")!.Invoke(s, new object[] { 7 })));
        Console.WriteLine(Show(t.GetMethod("Next")!.Invoke(s, new object[] { (short)2 })));
        // ref and out
        var tryHalve = t.GetMethod("TryHalve")!;
        var args = new object[] { 10, null };
        Console.WriteLine(Show(tryHalve.Invoke(s, args)) + " " + Show(args[1]));
        args = new object[] { 7, 0 };
        Console.WriteLine(Show(tryHalve.Invoke(s, args)) + " " + Show(args[1]));
        var bump = new object[] { 5 };
        t.GetMethod("Bump")!.Invoke(s, bump);
        Console.WriteLine("bump: " + bump[0]);
        var swap = new object[] { "left", "right" };
        t.GetMethod("Swap")!.Invoke(s, swap);
        Console.WriteLine("swap: " + swap[0] + " " + swap[1]);
        var fill = new object[] { null, null };
        t.GetMethod("Fill")!.Invoke(s, fill);
        Console.WriteLine("fill: " + Show(fill[0]) + " " + Show(fill[1]));
        var parse = typeof(int).GetMethod("TryParse", new[] { typeof(string), typeof(int).MakeByRefType() })!;
        var pargs = new object[] { "123", 0 };
        Console.WriteLine("TryParse: " + parse.Invoke(null, pargs) + " " + pargs[1]);
        // exceptions
        try { t.GetMethod("Add")!.Invoke(s, new object[] { 1 }); } catch (TargetParameterCountException) { Console.WriteLine("TargetParameterCountException"); }
        try { t.GetMethod("Add")!.Invoke(s, new object[] { 1, "x" }); } catch (ArgumentException e) { Console.WriteLine(e.GetType().Name); }
        try { t.GetMethod("Add")!.Invoke(null, new object[] { 1, 2 }); } catch (TargetException e) { Console.WriteLine(e.GetType().Name); }
        try { t.GetMethod("Add")!.Invoke(new object(), new object[] { 1, 2 }); } catch (TargetException e) { Console.WriteLine(e.GetType().Name); }
        try { t.GetMethod("Add")!.Invoke(s, new object[] { null, 2 }); } catch (ArgumentException e) { Console.WriteLine(e.GetType().Name); }
        try { t.GetMethod("Fail")!.Invoke(s, new object[] { "why" }); } catch (TargetInvocationException e) { Console.WriteLine("wrapped " + e.InnerException!.GetType().Name + " " + e.InnerException.Message.Split('\n')[0]); }
        try { t.GetMethod("Add")!.Invoke(s, new object[] { int.MaxValue, 1 }); Console.WriteLine("wraps around"); } catch (OverflowException) { Console.WriteLine("overflow"); }
        // dispatch
        Base b = new Derived();
        var describe = typeof(Base).GetMethod("Describe")!;
        Console.WriteLine(describe.Invoke(b, null));
        Console.WriteLine(typeof(Base).GetMethod("Kind")!.Invoke(b, null));
        Console.WriteLine(typeof(IShape).GetMethod("Name")!.Invoke(b, null));
        Console.WriteLine(typeof(Derived).GetMethod("Describe")!.DeclaringType + " " + typeof(Derived).GetMethod("Name")!.DeclaringType);
        // boxed struct targets and results
        Console.WriteLine(typeof(Money).GetMethod("ToString")!.Invoke(new Money(1m, "X"), null));
        Console.WriteLine(typeof(int).GetMethod("ToString", Type.EmptyTypes)!.Invoke(42, null));
        Console.WriteLine(typeof(string).GetMethod("Substring", new[] { typeof(int), typeof(int) })!.Invoke("hello", new object[] { 1, 3 }));
        // a method returned from an object's GetType and called by name
        object o = s;
        Console.WriteLine(o.GetType().GetMethod("Env")!.Invoke(o, null));
        // delegates from MethodInfo
        var add = (Func<int, int, int>)Delegate.CreateDelegate(typeof(Func<int, int, int>), s, t.GetMethod("Add")!);
        Console.WriteLine("delegate: " + add(4, 5));
        // properties and fields through their accessors
        var maxField = typeof(int).GetField("MaxValue")!;
        Console.WriteLine("MaxValue: " + maxField.GetValue(null));
        var lenProp = typeof(string).GetProperty("Length")!;
        Console.WriteLine("Length: " + lenProp.GetValue("four"));
        var listType = typeof(List<string>);
        var list = (List<string>)Activator.CreateInstance(listType)!;
        listType.GetMethod("Add")!.Invoke(list, new object[] { "x" });
        listType.GetMethod("Add")!.Invoke(list, new object[] { "y" });
        Console.WriteLine("list: " + listType.GetProperty("Count")!.GetValue(list) + " " + listType.GetProperty("Item")!.GetValue(list, new object[] { 1 }));
    }
}
