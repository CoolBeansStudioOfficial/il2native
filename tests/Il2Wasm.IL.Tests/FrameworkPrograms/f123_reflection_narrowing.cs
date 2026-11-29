// The calls ILLink follows with their own names, binding flags and counts (HandleCallAction): Activator.CreateInstance with arguments
// (the constructors of that count, the flags it gives), Expression.New / Field / Property / Call (the member of that name; Call with
// type arguments makes the generic method over them), Type.GetInterface and GetInterfaces (the interfaces of the types the receiver can
// be, whose members are then asked for). Only behaviour is printed: which members are kept is not observable but through a miss.
using System;
using System.Linq;
using System.Linq.Expressions;
using System.Reflection;

public interface IGadget { string Describe(); int Weight { get; } }
public sealed class Gadget : IGadget
{
    public Gadget() { Console.WriteLine("gadget()"); }
    public Gadget(int a) { Console.WriteLine("gadget(int) " + a); }
    public Gadget(int a, int b) { Console.WriteLine("gadget(int,int) " + (a + b)); }
    Gadget(string s) { Console.WriteLine("gadget(string) " + s); }
    public int Count = 3;
    public static string Level { get; set; } = "high";
    string secret = "hidden";
    string Secret => secret;
    public string Describe() => "gadget " + Count;
    public int Weight => 9;
}
public static class Util
{
    public static string Twice<T>(T x) => x + "/" + x;
    public static int Twice(int x) => x * 2;
}

static class Program
{
    static void Main()
    {
        Activator.CreateInstance(typeof(Gadget));
        Activator.CreateInstance(typeof(Gadget), 5);
        Activator.CreateInstance(typeof(Gadget), 5, 6);
        Activator.CreateInstance(typeof(Gadget), BindingFlags.Instance | BindingFlags.NonPublic, null, new object[] { "private" }, null);
        var made = Expression.Lambda<Func<Gadget>>(Expression.New(typeof(Gadget))).Compile()();
        Console.WriteLine(made.Describe());
        var level = Expression.Lambda<Func<string>>(Expression.Property(null, typeof(Gadget), "Level")).Compile();
        Console.WriteLine(level());
        var count = Expression.Lambda<Func<int>>(Expression.Field(Expression.Constant(made), typeof(Gadget), "Count")).Compile();
        Console.WriteLine(count());
        var secret = Expression.Lambda<Func<string>>(Expression.Property(Expression.Constant(made), typeof(Gadget), "Secret")).Compile();
        Console.WriteLine(secret());
        var twice = Expression.Lambda<Func<string>>(Expression.Call(typeof(Util), "Twice", new[] { typeof(double) }, Expression.Constant(1.5))).Compile();
        Console.WriteLine(twice());
        var twiceInt = Expression.Lambda<Func<int>>(Expression.Call(typeof(Util), "Twice", null, Expression.Constant(21))).Compile();
        Console.WriteLine(twiceInt());
        var iface = typeof(Gadget).GetInterface("IGadget")!;
        Console.WriteLine(iface.Name + " " + string.Join(",", iface.GetMethods().Select(m => m.Name).OrderBy(n => n)));
        var first = typeof(Gadget).GetInterfaces()[0];
        Console.WriteLine(first.Name + " " + string.Join(",", first.GetProperties().Select(p => p.Name)));
    }
}
