// Generic dictionaries of static methods of a template (the instance comes in the context global): static methods,
// static fields with initializers and static constructors that look at T, called for two made instances in turn from
// instance code, from static code and through delegates, so each call's context names a different instance than the last.
using System;

public interface ITally { int Bump(); string Who(); Func<string> Namer(); }
public sealed class Tally<T> : ITally where T : class
{
    static int s_count = typeof(T).Name.Length;
    static readonly string s_name;
    static Tally() { s_name = "[" + typeof(T).Name + "]"; }
    static int Next() => ++s_count + (new T[0].GetType().Name.Length * 1000);
    static string Describe() => s_name + typeof(Tally<T>).GetGenericArguments()[0].Name;
    public int Bump() => Next();
    public string Who() => Describe() + s_count;
    public Func<string> Namer() => Describe;
}
public sealed class Apple { }
public sealed class Banana { }

static class Program
{
    static void Main()
    {
        GC.KeepAlive(new Type[] { typeof(Apple), typeof(Banana) });
        var a = (ITally)Activator.CreateInstance(typeof(Tally<>).MakeGenericType(Type.GetType("Apple")!))!;
        var b = (ITally)Activator.CreateInstance(typeof(Tally<>).MakeGenericType(Type.GetType("Banana")!))!;
        var fa = a.Namer(); var fb = b.Namer();
        for (int i = 0; i < 4; i++)
        {
            var t = i % 2 == 0 ? a : b;
            Console.WriteLine(t.Bump() + " " + t.Who() + " " + fa() + " " + fb());
        }
        long sum = 0;
        for (int i = 0; i < 2000; i++) sum += (i % 3 == 0 ? a : b).Bump();
        Console.WriteLine(sum + " " + a.Who() + " " + b.Who());
    }
}
