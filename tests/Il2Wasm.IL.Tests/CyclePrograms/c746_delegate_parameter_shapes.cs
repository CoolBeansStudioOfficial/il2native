// live: 1
// A method made only into delegates gets its parameters from the delegates' Invoke calls and its creations' targets, not
// unknown sets (Memory/TypeRoots.cs, rule 3), for each delegate shape: closed over an instance (the target is parameter 0),
// closed over a static's first parameter (an extension method: Invoke's arguments shift by one), and a plain static (Invoke's
// arguments are the parameters). Each case has its own pair of types, and its method closes the pair's cycle with stores of
// its parameters (B.Back -> A, A.Next -> B); the parameters' types differ by position, so a wrong mapping, or a target not
// written, would leave a slot's set without its type, the store would be a plain counted reference and the cycle would never
// be freed. Every cycle is let go; the log alone is left.
using System;

class Tracked
{
    public static int Live;
    public Tracked() { System.Threading.Interlocked.Increment(ref Live); }
    ~Tracked() { System.Threading.Interlocked.Decrement(ref Live); }
}

class Log : Tracked { public int Calls; }
class A1 : Tracked { public object Next = "none"; public int N; }
class B1 : Tracked { public object Back = "none"; public int N; }
class A2 : Tracked { public object Next = "none"; public int N; }
class B2 : Tracked { public object Back = "none"; public int N; }
class A3 : Tracked { public object Next = "none"; public int N; }
class B3 : Tracked { public object Back = "none"; public int N; }

static class Ext
{
    // (closed static: a is the creation's target, b is Invoke's argument 0)
    public static int Join(this A1 a, B1 b) { b.Back = a; a.Next = b; return a.N + b.N; }
}

class Joiner : Tracked
{
    public int N;
    // (closed instance: this is the target, a is Invoke's argument 0)
    public int Join(A2 a) { var b = new B2 { N = N }; b.Back = a; a.Next = b; return a.N + b.N; }
}

static class P
{
    static readonly Log s_log = new Log();

    // (plain static: Invoke's arguments 0 and 1 are b and a, in that order)
    static int JoinStatic(B3 b, A3 a) { b.Back = a; a.Next = b; return a.N - b.N; }

    static int Run1(Func<B1, int> f, int n) { s_log.Calls++; return f(new B1 { N = n }); }
    static int Run2(Func<A2, int> f, int n) { s_log.Calls++; return f(new A2 { N = n }); }
    static int Run3(Func<B3, A3, int> f, int n) { s_log.Calls++; return f(new B3 { N = n }, new A3 { N = n * 2 }); }

    static void Main()
    {
        int sum = 0;
        for (int i = 0; i < 20; i++)
        {
            Func<B1, int> ext = new A1 { N = i }.Join;
            sum += Run1(ext, i);
            Func<A2, int> inst = new Joiner { N = i }.Join;
            sum += Run2(inst, i + 1);
            Func<B3, A3, int> st = JoinStatic;
            sum += Run3(st, i);
        }
        for (int i = 0; i < 3; i++) { GC.Collect(); GC.WaitForPendingFinalizers(); }
        Console.WriteLine(Tracked.Live);
        Console.WriteLine(sum + " " + s_log.Calls);
    }
}
