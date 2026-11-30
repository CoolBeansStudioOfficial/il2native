// Threads calling the same method through MethodInfo.Invoke, the method looked up and the first call inside the threads: every call runs (none lost
// to the first-call setup of the reflection thunk, its invoker or the type's static constructor), the results are right.
using System;
using System.Reflection;
using System.Threading;

static class A { public static int Count; public static readonly int Seed = Init(); static int Init() { Thread.SpinWait(3000); return 7; } public static int Hit(int x) { Interlocked.Increment(ref Count); return x + Seed; } }
static class B { public static int Count; public static readonly int Seed = Init(); static int Init() { Thread.SpinWait(3000); return 7; } public static int Hit(int x) { Interlocked.Increment(ref Count); return x + Seed; } }
static class C { public static int Count; public static readonly int Seed = Init(); static int Init() { Thread.SpinWait(3000); return 7; } public static int Hit(int x) { Interlocked.Increment(ref Count); return x + Seed; } }
static class D { public static int Count; public static int Hit(int x) { Interlocked.Increment(ref Count); return x * 3; } }
sealed class E { public int Count; public int Hit(int x) { Interlocked.Increment(ref Count); return x * 2; } }
sealed class F { public int Count; public F() { Thread.SpinWait(1000); } public int Hit(int x) { Interlocked.Increment(ref Count); return x * 2; } }

static class Program
{
    static void Run(string name, Type type, Func<int> count, object? target)
    {
        const int Threads = 8, Each = 125;
        var go = new ManualResetEventSlim();
        var threads = new Thread[Threads];
        long results = 0;
        for (int t = 0; t < Threads; t++)
        {
            int id = t;
            threads[t] = new Thread(() =>
            {
                go.Wait();
                var hit = type.GetMethod("Hit")!;
                for (int i = 0; i < Each; i++) Interlocked.Add(ref results, (int)hit.Invoke(target, new object[] { id * Each + i })!);
            });
            threads[t].Start();
        }
        go.Set();
        foreach (var t in threads) t.Join();
        Console.WriteLine(name + " " + count() + " " + results);
    }

    static void Main()
    {
        Run("A", typeof(A), () => A.Count, null);
        Run("B", typeof(B), () => B.Count, null);
        Run("C", typeof(C), () => C.Count, null);
        Run("D", typeof(D), () => D.Count, null);
        var e = new E(); Run("E", typeof(E), () => e.Count, e);
        var f = new F(); Run("F", typeof(F), () => f.Count, f);
        for (int round = 0; round < 20; round++)
        {
            var g = new E();
            Run("E" + round, typeof(E), () => g.Count, g);
        }
    }
}
