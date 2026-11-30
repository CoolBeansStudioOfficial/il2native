// Storing into a covariant array an element whose type reaches the array's element type only through variance:
// a Producer<string> into a Producer<object>[], an IEnumerable<string> into an IEnumerable<object>[], a contravariant action.
using System;
using System.Collections.Generic;

delegate T Producer<out T>();
delegate void Consumer<in T>(T value);
interface IParent<out T> { T Get(); }
sealed class Child : IParent<string> { public string Get() => "child"; }

static class Program
{
    static string Produce() => "made";
    static void Eat(object o) { }

    static void Try(string name, Func<string> f)
    {
        try { Console.WriteLine(name + " " + f()); }
        catch (Exception e) { Console.WriteLine(name + " " + e.GetType().Name); }
    }

    static void Main()
    {
        Try("producer", () => { object[] a = new Producer<object>[1]; a[0] = new Producer<string>(Produce); return ((Producer<object>)a[0])() is string ? "ok" : "bad"; });
        Try("enumerable", () => { object[] a = new IEnumerable<object>[1]; a[0] = new List<string> { "x" }; return ((IEnumerable<object>)a[0]).GetType().Name; });
        Try("parent", () => { object[] a = new IParent<object>[1]; a[0] = new Child(); return ((IParent<object>)a[0]).Get().ToString(); });
        Try("consumer", () => { object[] a = new Consumer<string>[1]; a[0] = new Consumer<object>(Eat); return "ok"; });
        Try("producer wrong", () => { object[] a = new Producer<string>[1]; a[0] = new Producer<object>(() => new object()); return "stored"; });
        Try("int producer", () => { object[] a = new Producer<object>[1]; a[0] = new Producer<int>(() => 1); return "stored"; });
    }
}
