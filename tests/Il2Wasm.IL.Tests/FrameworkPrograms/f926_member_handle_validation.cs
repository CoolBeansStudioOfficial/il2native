// MethodBase.GetMethodFromHandle and FieldInfo.GetFieldFromHandle with and without the declaring type's handle: a member of a
// non-generic type round-trips with one argument; a member of a generic instance needs the type (ArgumentException without it);
// the exact type and an unrelated type; a method inherited by a derived type; a field and a constructor of a generic instance;
// a generic method's instance; by-ref and pointer signatures. Also ldtoken of members through expression trees (the C# compiler
// emits ldtoken of the method and GetMethodFromHandle(method, type) for a generic owner).
using System;
using System.Linq.Expressions;
using System.Reflection;

public class Plain { public int F; public int M(int x) => x + 1; }
public class Box<T> { public T? Value; public Box() { } public Box(T v) { Value = v; } public T? Get() => Value; public static int Twice(int x) => x * 2; }
public class Base { public int Shared; public virtual int Who() => 1; public int Same() => 7; }
public sealed class Derived : Base { public override int Who() => 2; }
public class Other { }
public static unsafe class Sigs
{
    public static void ByRef(ref int a, out string b, in long c) { b = a.ToString(); a += (int)c; }
    public static int Ptr(int* p, byte** q) => p == null ? 0 : *p;
    public static T Id<T>(T x) => x;
}

static class Program
{
    static string Try(Func<object?> f)
    {
        try { var r = f(); return r?.ToString() ?? "null"; }
        catch (Exception e) { return e.GetType().Name; }
    }

    static void Main()
    {
        var pm = typeof(Plain).GetMethod("M")!;
        Console.WriteLine("plain method: " + Try(() => MethodBase.GetMethodFromHandle(pm.MethodHandle)));
        Console.WriteLine("plain method, its type: " + Try(() => MethodBase.GetMethodFromHandle(pm.MethodHandle, typeof(Plain).TypeHandle)));
        var pf = typeof(Plain).GetField("F")!;
        Console.WriteLine("plain field: " + Try(() => FieldInfo.GetFieldFromHandle(pf.FieldHandle)));

        var bi = typeof(Box<int>);
        var gm = bi.GetMethod("Get")!;
        Console.WriteLine("generic method, no type: " + Try(() => MethodBase.GetMethodFromHandle(gm.MethodHandle)));
        Console.WriteLine("generic method, exact type: " + Try(() => MethodBase.GetMethodFromHandle(gm.MethodHandle, bi.TypeHandle)?.DeclaringType));
        Console.WriteLine("generic method, other type: " + Try(() => MethodBase.GetMethodFromHandle(gm.MethodHandle, typeof(Other).TypeHandle)));
        var gs = bi.GetMethod("Twice")!;
        Console.WriteLine("generic static, no type: " + Try(() => MethodBase.GetMethodFromHandle(gs.MethodHandle)));
        Console.WriteLine("generic static, exact type: " + Try(() => MethodBase.GetMethodFromHandle(gs.MethodHandle, bi.TypeHandle)?.Invoke(null, new object[] { 21 })));
        var gf = bi.GetField("Value")!;
        Console.WriteLine("generic field, no type: " + Try(() => FieldInfo.GetFieldFromHandle(gf.FieldHandle)));
        Console.WriteLine("generic field, exact type: " + Try(() => FieldInfo.GetFieldFromHandle(gf.FieldHandle, bi.TypeHandle)?.DeclaringType));
        Console.WriteLine("generic field, other type: " + Try(() => FieldInfo.GetFieldFromHandle(gf.FieldHandle, typeof(Other).TypeHandle)));
        var gc = bi.GetConstructor(new[] { typeof(int) })!;
        Console.WriteLine("generic ctor, no type: " + Try(() => MethodBase.GetMethodFromHandle(gc.MethodHandle)));
        Console.WriteLine("generic ctor, exact type: " + Try(() => MethodBase.GetMethodFromHandle(gc.MethodHandle, bi.TypeHandle)?.DeclaringType));

        var bs = typeof(Base).GetMethod("Same")!;
        Console.WriteLine("inherited method, derived type: " + Try(() => MethodBase.GetMethodFromHandle(bs.MethodHandle, typeof(Derived).TypeHandle)?.DeclaringType));
        Console.WriteLine("method, unrelated type: " + Try(() => MethodBase.GetMethodFromHandle(bs.MethodHandle, typeof(Other).TypeHandle)));
        var bf = typeof(Base).GetField("Shared")!;
        Console.WriteLine("inherited field, derived type: " + Try(() => FieldInfo.GetFieldFromHandle(bf.FieldHandle, typeof(Derived).TypeHandle)?.DeclaringType));

        var id = typeof(Sigs).GetMethod("Id")!.MakeGenericMethod(typeof(string));
        Console.WriteLine("generic method instance: " + Try(() => MethodBase.GetMethodFromHandle(id.MethodHandle)));
        Console.WriteLine("by-ref signature: " + Try(() => MethodBase.GetMethodFromHandle(typeof(Sigs).GetMethod("ByRef")!.MethodHandle)));
        Console.WriteLine("pointer signature: " + Try(() => MethodBase.GetMethodFromHandle(typeof(Sigs).GetMethod("Ptr")!.MethodHandle)));

        // (ldtoken through expression trees)
        Expression<Func<Plain, int>> e1 = p => p.M(3);
        Console.WriteLine("tree, plain: " + ((MethodCallExpression)e1.Body).Method);
        Expression<Func<Box<string>, string?>> e2 = b => b.Get();
        Console.WriteLine("tree, generic owner: " + ((MethodCallExpression)e2.Body).Method.DeclaringType);
        Expression<Func<string, string>> e3 = s => Sigs.Id(s);
        Console.WriteLine("tree, generic method: " + ((MethodCallExpression)e3.Body).Method);
        Expression<Func<Box<int>, int>> e4 = b => b.Value;
        Console.WriteLine("tree, generic field: " + ((MemberExpression)e4.Body).Member.DeclaringType);
    }
}
