// live: 1
// Reflection's results are typed by the records' thunks (Memory/TypeRoots.cs, rule 2): the arguments a MethodInfo.Invoke gives
// its method (Meta.ArgsFrom: what the object[] held, or a box of a value parameter's type), the object a MethodInfo.Invoke and a
// ConstructorInfo.Invoke return (the join of their thunks' results), and the value FieldInfo.GetValue reads (the join of the
// field thunks'). And an open instance delegate made by Delegate.CreateDelegate (a delegate made dynamically: the delegate-only
// parameter rule is off for the program, and every method made into a delegate keeps unknown parameters, as before). Each case
// has its own pair of types, and the result alone closes its cycle (the owner's object slot pointing at what reflection gave),
// which a missed type would leave uncollected. Every cycle is let go; the log alone is left.
using System;
using System.Reflection;

class Tracked
{
    public static int Live;
    public Tracked() { System.Threading.Interlocked.Increment(ref Live); }
    ~Tracked() { System.Threading.Interlocked.Decrement(ref Live); }
}

class Log : Tracked { public int Calls; }
class A1 : Tracked { public object Next = "none"; public int N; }
class B1 : Tracked { public object Back = "none"; public int N; }
class O2 : Tracked { public object Any = "none"; }
class E2 : Tracked { public object Back = "none"; public int N; }
class O3 : Tracked { public object Any = "none"; }
class Made3 : Tracked { public object Back = "none"; public int N; public Made3(int n) { N = n; } }
class O4 : Tracked { public object Any = "none"; }
class E4 : Tracked { public object Back = "none"; }
class H4 : Tracked { public object Kept = new E4(); }
class A5 : Tracked { public object Next = "none"; }
class B5 : Tracked { public object Back = "none"; public int N; }

class Api
{
    public static void Link(A1 a, B1 b, int n) { b.Back = a; a.Next = b; a.N = n; }
    public static object Make(int n) => new E2 { N = n };
    public static object Text(int n) => "text " + n;
}

class Holder : Tracked
{
    public A5 Keep = new A5();
    public int Open(B5 b) { b.Back = Keep; Keep.Next = b; Keep = null; return b.N; }
}

static class P
{
    static readonly Log s_log = new Log();
    static readonly MethodInfo s_link = typeof(Api).GetMethod("Link")!;
    static readonly MethodInfo s_make = typeof(Api).GetMethod("Make")!;
    static readonly MethodInfo s_text = typeof(Api).GetMethod("Text")!;
    static readonly ConstructorInfo s_ctor = typeof(Made3).GetConstructor(new[] { typeof(int) })!;
    static readonly FieldInfo s_kept = typeof(H4).GetField("Kept")!;

    static void Main()
    {
        int sum = 0;
        for (int i = 0; i < 20; i++)
        {
            var a = new A1();
            s_link.Invoke(null, new object[] { a, new B1 { N = i }, i });           // (arguments: a cycle made inside)
            sum += a.N;
            var o2 = new O2();
            var r = s_make.Invoke(null, new object[] { i })!;                       // (a method's result)
            o2.Any = r; ((E2)r).Back = o2;
            sum += ((string)s_text.Invoke(null, new object[] { i })!).Length;
            var o3 = new O3();
            var m = s_ctor.Invoke(new object[] { i });                              // (a constructor's result)
            o3.Any = m; ((Made3)m).Back = o3;
            sum += ((Made3)m).N;
            var o4 = new O4();
            var k = s_kept.GetValue(new H4())!;                                     // (a field's value)
            o4.Any = k; ((E4)k).Back = o4;
            s_log.Calls += 4;
        }
        var open = (Func<Holder, B5, int>)Delegate.CreateDelegate(typeof(Func<Holder, B5, int>), typeof(Holder).GetMethod("Open")!);
        for (int i = 0; i < 5; i++) sum += open(new Holder(), new B5 { N = i });
        for (int i = 0; i < 3; i++) { GC.Collect(); GC.WaitForPendingFinalizers(); }
        Console.WriteLine(Tracked.Live);
        Console.WriteLine(sum + " " + s_log.Calls);
    }
}
