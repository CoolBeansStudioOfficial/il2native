// worker-statics: System.RuntimeType.s_byId, System.RuntimeType.s_retired
// atomic-counts: System.RuntimeType.Make
// Type objects made on worker threads: typeof and GetType() are a call lowering makes by itself
// (Type.FromId, Memory/LoweringCalls.cs), which no summary names. Its type table (RuntimeType.s_byId) is counted by every thread
// that makes a type object, so the analysis takes it for a worker's static and counts it atomically: before, a lost increment of
// the plain counts freed the table while the static still held it (t800 under load). Four threads, released together, each make
// the type objects of many classes for the first time, in different orders, with nothing but typeof and GetType() (no reflection
// call that reaches the table through the IL); every thread gets the one object of each type.
using System;
using System.Threading;

class C0 { } class C1 { } class C2 { } class C3 { } class C4 { } class C5 { } class C6 { } class C7 { }
class C8 { } class C9 { } class C10 { } class C11 { } class C12 { } class C13 { } class C14 { } class C15 { }
class G<T> { }

static class Program
{
    static Type[] Make() =>
    [
        typeof(C0), typeof(C1), typeof(C2), typeof(C3), typeof(C4), typeof(C5), typeof(C6), typeof(C7),
        typeof(C8), typeof(C9), typeof(C10), typeof(C11), typeof(C12), typeof(C13), typeof(C14), typeof(C15),
        typeof(G<C0>), typeof(G<C1>), typeof(G<C2>), typeof(G<C3>), typeof(G<int>), typeof(G<string>), typeof(G<long>), typeof(G<byte>),
        new C0().GetType(), new C7().GetType(), new G<C5>().GetType(), new G<double>().GetType(),
    ];

    static int s_go;

    // (the worker's code is plain loops and typeof: nothing else of it reaches the type table, so only lowering's own call does)
    static Type[] Ordered(int k)
    {
        var r = Make();
        if (k % 2 == 0) return r;
        var back = new Type[r.Length];
        for (int j = 0; j < r.Length; j++) back[j] = r[r.Length - 1 - j];
        return back;
    }

    static void Main()
    {
        const int n = 4;
        var results = new Type[n][];
        var threads = new Thread[n];
        for (int i = 0; i < n; i++)
        {
            int k = i;
            threads[i] = new Thread(() =>
            {
                while (Volatile.Read(ref s_go) == 0) { }
                var r = Ordered(k);
                for (int round = 0; round < 50; round++) { var again = Ordered(k); for (int j = 0; j < r.Length; j++) if (!ReferenceEquals(r[j], again[j])) r[j] = null!; }
                if (k % 2 == 1) { var back = new Type[r.Length]; for (int j = 0; j < r.Length; j++) back[j] = r[r.Length - 1 - j]; r = back; }
                results[k] = r;
            });
            threads[i].Start();
        }
        Volatile.Write(ref s_go, 1);
        foreach (var t in threads) t.Join();
        var mine = Make();
        bool same = true;
        for (int i = 0; i < n; i++) for (int j = 0; j < mine.Length; j++) if (!ReferenceEquals(results[i][j], mine[j])) { same = false; Console.WriteLine($"thread {i}: {results[i][j]} is not {mine[j]}"); }
        Console.WriteLine($"one type object per type, on every thread: {same}");
        foreach (var t in mine) Console.WriteLine(t.Name);
    }
}
