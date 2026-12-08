// live: 1
// Delegate-only parameters through the ways one Invoke reaches other methods (Memory/TypeRoots.cs, rule 3): a multicast
// delegate (Combine: Invoke runs every method of the list), a contravariant delegate (an Action<object> called as an
// Action<B>), and a delegate invoked in shared generic code (Func<T, int> over a reference T, compiled once for every T, here
// B3 and string). Each case has its own pair of types, and its targets close the pair's cycle with a store of the parameter
// (A.Next -> B; B.Owner -> A is made by the caller), which a missed argument would leave uncollected. Every cycle is let go;
// the log alone is left.
using System;

class Tracked
{
    public static int Live;
    public Tracked() { System.Threading.Interlocked.Increment(ref Live); }
    ~Tracked() { System.Threading.Interlocked.Decrement(ref Live); }
}

class Log : Tracked { public int Calls; }
class A1 : Tracked { public object Next = "none"; }
class B1 : Tracked { public A1 Owner; public int N; }
class A2 : Tracked { public object Next = "none"; }
class B2 : Tracked { public A2 Owner; public int N; }
class A3 : Tracked { public object Next = "none"; }
class B3 : Tracked { public A3 Owner; public int N; }

static class P
{
    static readonly Log s_log = new Log();

    static void First(B1 b) { s_log.Calls += b.N; }
    static void Second(B1 b) { b.Owner.Next = b; s_log.Calls++; }
    static void Any(object o) { if (o is B2 b) b.Owner.Next = b; s_log.Calls++; }
    static int Generic<T>(T x) where T : class { if (x is B3 b) { b.Owner.Next = b; return b.N; } return x.ToString()!.Length; }
    static int Call<T>(Func<T, int> f, T x) => f(x);

    static void Main()
    {
        int sum = 0;
        for (int i = 0; i < 20; i++)
        {
            Action<B1> both = First;
            both += Second;
            both(new B1 { N = i, Owner = new A1() });
            Action<object> any = Any;
            Action<B2> asB = any;
            asB(new B2 { N = i, Owner = new A2() });
            sum += Call<B3>(Generic<B3>, new B3 { N = i, Owner = new A3() });
            sum += Call<string>(Generic<string>, "text");
        }
        for (int i = 0; i < 3; i++) { GC.Collect(); GC.WaitForPendingFinalizers(); }
        Console.WriteLine(Tracked.Live);
        Console.WriteLine(sum + " " + s_log.Calls);
    }
}
