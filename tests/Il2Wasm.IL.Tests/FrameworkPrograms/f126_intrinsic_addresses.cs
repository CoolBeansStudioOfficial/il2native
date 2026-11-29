// Method groups and function pointers of methods the compiler expands inline (intrinsics): the address of one is a function that does
// what the expansion does (NetWasm's FunctionPointersToIntrinsics and EscapingIntrinsicAddresses; NativeAOT gives such methods
// a body or an IL stub for the same reason).
using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;

class Base { public object Cloner() => MemberwiseClone(); }
class Derived : Base { }

static unsafe class Program
{
    delegate ref int ArrayHead(int[] a);

    static void Try(string name, Func<object?> f)
    {
        try { Console.WriteLine(name + ": " + f()); }
        catch (Exception e) { Console.WriteLine(name + ": " + e.GetType().Name + " " + (e.StackTrace ?? "").Split('\n')[0].Trim()); }
    }

    static void Main(string[] args)
    {
        int n = args.Length + 4;
        Try("sqrt pointer", () => { delegate*<double, double> p = &Math.Sqrt; return p(n * n); });
        Try("increment pointer", () => { delegate*<ref int, int> p = &Interlocked.Increment; int c = n; return p(ref c); });
        Try("as pointer", () => { delegate*<object, string> p = &Unsafe.As<string>; return p("abc").Length; });
        object boxed = n;
        Try("GetType group", () => { Func<Type> f = boxed.GetType; return f(); });
        Try("GetTypeFromHandle group", () => { Func<RuntimeTypeHandle, Type?> f = Type.GetTypeFromHandle; return f(typeof(string).TypeHandle); });
        Try("Unsafe.As group", () => { Func<object, string> f = Unsafe.As<string>; return f("abcd").Length; });
        Try("IsReferenceOrContainsReferences", () => { Func<bool> f = RuntimeHelpers.IsReferenceOrContainsReferences<string>; Func<bool> g = RuntimeHelpers.IsReferenceOrContainsReferences<int>; return f() + " " + g(); });
        Try("GetArrayDataReference group", () => { ArrayHead h = MemoryMarshal.GetArrayDataReference; int[] a = { 1, 2 }; h(a) = 40; return a[0]; });
        Try("MemberwiseClone group", () => { Func<object> f = new Derived().Cloner; return f().GetType().Name; });
        Try("Math group", () => { Func<double, double> f = Math.Sqrt; Func<int, int, int> m = Math.Max; Func<double, double> a = Math.Abs; return f(16) + " " + m(3, 9) + " " + a(-2.5); });
    }
}
