// Generic dictionaries in a loop: a shared method with several lookups called many times for one made instance and then
// for another (the speed case piece A was measured on); the sums show every call answered for its own instance.
using System;
using System.Collections.Generic;

public interface IWork { int Run(object o, int n); }
public sealed class Worker<T> : IWork where T : class
{
    public int Run(object o, int n)
    {
        int k = 0;
        if (o is T) k++;
        if (typeof(T) == typeof(Pear)) k += 2;
        var l = new List<T>(n);
        return k + l.Capacity + new T[n].Length;
    }
}
public sealed class Apple { }
public sealed class Pear { }

static class Program
{
    static void Main()
    {
        GC.KeepAlive(new Type[] { typeof(Apple), typeof(Pear) });
        var a = (IWork)Activator.CreateInstance(typeof(Worker<>).MakeGenericType(Type.GetType("Apple")!))!;
        var p = (IWork)Activator.CreateInstance(typeof(Worker<>).MakeGenericType(Type.GetType("Pear")!))!;
        object apple = new Apple();
        long s1 = 0, s2 = 0, s3 = 0;
        for (int i = 0; i < 20000; i++) s1 += a.Run(apple, i & 3);
        for (int i = 0; i < 20000; i++) s2 += p.Run(apple, i & 3);
        for (int i = 0; i < 20000; i++) s3 += (i % 2 == 0 ? a : p).Run(apple, 1);
        Console.WriteLine(s1 + " " + s2 + " " + s3);
    }
}
