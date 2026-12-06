using System;
public struct Pt { public int X; public string? S; }
public sealed class Maker<T> where T : class
{
    public Array Grid(int n) => new T[n, n];
    public Array Jag(int n) => new T[n][];
}
public sealed class Apple { }
static class Program
{
    static void Main()
    {
        GC.KeepAlive(new Type[] { typeof(Apple), typeof(Pt) });
        try { var a = Array.CreateInstance(Type.GetType("Pt")!, 3); a.SetValue(new Pt { X = 4 }, 1); Console.WriteLine(a.GetType() + " " + ((Pt)a.GetValue(1)!).X); }
        catch (Exception e) { Console.WriteLine("struct array -> " + e.GetType().Name + ": " + e.Message); }
        try { var a = Array.CreateInstance(typeof(Apple), 2, 3); Console.WriteLine(a.GetType() + " " + a.Length); }
        catch (Exception e) { Console.WriteLine("rank 2 -> " + e.GetType().Name + ": " + e.Message); }
        var m = Activator.CreateInstance(typeof(Maker<>).MakeGenericType(Type.GetType("Apple")!))!;
        foreach (var meth in new[] { "Grid", "Jag" })
        {
            try { var r = (Array)m.GetType().GetMethod(meth)!.Invoke(m, new object[] { 2 })!; Console.WriteLine(meth + " " + r.GetType() + " " + r.Length); }
            catch (Exception e) { Console.WriteLine(meth + " -> " + (e.InnerException ?? e).GetType().Name + ": " + (e.InnerException ?? e).Message); }
        }
    }
}
