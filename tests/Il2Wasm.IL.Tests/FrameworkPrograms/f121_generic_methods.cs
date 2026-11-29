// Generic method definitions are listed (GetMethods shows string.Join's generic overloads), and MakeGenericMethod makes the
// instantiations the compiler can see: the method comes from GetMethod with a name and the arguments from typeof (ILLink's
// MethodInfo_MakeGenericMethod, ILCompiler's reflection marking of the instantiation). NativeAOT follows the same rule: an
// instantiation it did not generate throws (here PlatformNotSupportedException; NativeAOT's is a NotSupportedException), so
// only instantiations the dataflow sees are used below.
using System;
using System.Linq;
using System.Reflection;

static class G
{
    public static string Show<T>(T x) => typeof(T).Name + ":" + x;
    public static T Pick<T>(T a, T b) where T : IComparable<T> => a.CompareTo(b) >= 0 ? a : b;
    public static string Pair<K, V>(K k, V v) => k + "=" + v;
    public static void Plain() { }
}

static class Program
{
    static void Main()
    {
        foreach (var m in typeof(G).GetMethods(BindingFlags.Public | BindingFlags.Static | BindingFlags.DeclaredOnly).OrderBy(m => m.Name))
            Console.WriteLine($"{m.Name} def={m.IsGenericMethodDefinition} generic={m.IsGenericMethod} args={m.GetGenericArguments().Length} params={string.Join(",", m.GetParameters().Select(p => p.ParameterType.Name))} open={m.ContainsGenericParameters}");
        var show = typeof(G).GetMethod("Show")!;
        var arg = show.GetGenericArguments()[0];
        Console.WriteLine($"{arg.Name} {arg.IsGenericParameter} {arg.GenericParameterPosition} {arg.DeclaringMethod == show}");
        var made = show.MakeGenericMethod(typeof(int));
        Console.WriteLine($"{made.Name} {made.IsGenericMethod} {made.IsGenericMethodDefinition} {made.GetGenericArguments()[0].Name} {made.GetGenericMethodDefinition() == show}");
        Console.WriteLine(made.Invoke(null, new object[] { 5 }));
        var pair = typeof(G).GetMethod("Pair")!.MakeGenericMethod(typeof(string), typeof(double));
        Console.WriteLine(pair.Invoke(null, new object[] { "pi", 3.5 }));
        Type t = typeof(long);
        Console.WriteLine(typeof(G).GetMethod("Pick")!.MakeGenericMethod(t).Invoke(null, new object[] { 3L, 9L }));
        Console.WriteLine(typeof(string).GetMethods().Count(m => m.Name == "Join") + " " + typeof(string).GetMethods().Count(m => m.Name == "Join" && m.IsGenericMethodDefinition));
        try { show.MakeGenericMethod(typeof(int), typeof(int)); } catch (ArgumentException) { Console.WriteLine("arity"); }
        try { made.MakeGenericMethod(typeof(int)); } catch (InvalidOperationException) { Console.WriteLine("not a definition"); }
    }
}
