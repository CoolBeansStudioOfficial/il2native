// foreach over a List<T> without its enumerator (Ir/ForeachList.cs): the loop tests List.Enumerator.MoveNext's own conditions
// (the version, then the index against the size) and Current is the element taken at that test. The version check throws
// the InvalidOperationException .NET's does, at the next MoveNext, not at the change; a change that does not end the
// loop (Clear, then the element used) keeps the element alive; elements of every kind (references, ints, bytes, structs
// with references, nullables); nested loops over one list; continue, break, return, goto out, a try inside and around,
// a loop that adds (the enumerator ends with an exception), an empty list, a null list. IL2NATIVE_NO_FOREACH_LIST=1: the
// enumerator as written.
using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;

struct Pair { public string K; public int V; }

static class Program
{
    static string Try(Func<string> f)
    {
        try { return f(); }
        catch (InvalidOperationException e) { return "InvalidOperation: " + e.Message; }
        catch (NullReferenceException) { return "NullReference"; }
        catch (Exception e) { return e.GetType().Name; }
    }

    [MethodImpl(MethodImplOptions.NoInlining)] static long Ints(List<int> l) { long s = 0; foreach (var x in l) s = s * 3 + x; return s; }
    [MethodImpl(MethodImplOptions.NoInlining)] static long Bytes(List<byte> l) { long s = 0; foreach (var x in l) s += x; return s; }
    [MethodImpl(MethodImplOptions.NoInlining)] static string Strs(List<string> l) { var s = ""; foreach (var x in l) s += x + "."; return s; }
    [MethodImpl(MethodImplOptions.NoInlining)] static string Pairs(List<Pair> l) { var s = ""; foreach (var p in l) s += p.K + p.V; return s; }
    [MethodImpl(MethodImplOptions.NoInlining)] static string Nulls(List<int?> l) { var s = ""; foreach (var p in l) s += p.HasValue ? p.Value.ToString() : "n"; return s; }
    [MethodImpl(MethodImplOptions.NoInlining)] static long Nested(List<int> l) { long s = 0; foreach (var a in l) foreach (var b in l) s += a * b; return s; }
    [MethodImpl(MethodImplOptions.NoInlining)] static long Flow(List<int> l) { long s = 0; foreach (var x in l) { if (x % 2 == 0) continue; if (x > 7) break; s += x; } return s; }
    [MethodImpl(MethodImplOptions.NoInlining)] static int Ret(List<int> l) { foreach (var x in l) if (x == 5) return x * 100; return -1; }
    [MethodImpl(MethodImplOptions.NoInlining)] static int Goto(List<int> l) { foreach (var x in l) { if (x == 3) goto done; } return 0; done: return 1; }
    [MethodImpl(MethodImplOptions.NoInlining)] static string Fin(List<int> l) { var s = ""; try { foreach (var x in l) { try { if (x == 2) throw new Exception("two"); s += x; } finally { s += "f"; } } } catch (Exception e) { s += e.Message; } return s; }
    [MethodImpl(MethodImplOptions.NoInlining)] static string Adding(List<int> l) { var s = ""; foreach (var x in l) { s += x; if (x == 2) l.Add(99); } return s; }
    [MethodImpl(MethodImplOptions.NoInlining)] static string Removing(List<int> l) { var s = ""; foreach (var x in l) { s += x; if (x == 2) l.RemoveAt(0); } return s; }
    [MethodImpl(MethodImplOptions.NoInlining)] static string RemovingLast(List<int> l) { var s = ""; foreach (var x in l) { s += x; if (x == 3) l.RemoveAt(l.Count - 1); } return s; }
    [MethodImpl(MethodImplOptions.NoInlining)] static string Setting(List<int> l) { var s = ""; foreach (var x in l) { s += x; l[0] = 7; } return s; }
    [MethodImpl(MethodImplOptions.NoInlining)] static string Clearing(List<string> l) { var s = ""; foreach (var x in l) { l.Clear(); s += x.Length; } return s; }
    [MethodImpl(MethodImplOptions.NoInlining)] static long Null(List<int> l) { long s = 0; foreach (var x in l) s += x; return s; }
    [MethodImpl(MethodImplOptions.NoInlining)] static string Twice(List<string> l) { var s = ""; foreach (var x in l) s += x; foreach (var y in l) s += y.ToUpper(); return s; }
    [MethodImpl(MethodImplOptions.NoInlining)] static string Mixed(List<string> a, List<string> b) { var s = ""; foreach (var x in a) { foreach (var y in b) s += x + y; b = a; } return s; }
    [MethodImpl(MethodImplOptions.NoInlining)] static string Closure(List<int> l) { var fs = new List<Func<int>>(); foreach (var x in l) fs.Add(() => x * 2); var s = ""; foreach (var f in fs) s += f() + ","; return s; }

    static List<int> I(int n) { var l = new List<int>(); for (int i = 1; i <= n; i++) l.Add(i); return l; }

    static int Main()
    {
        Console.WriteLine("ints " + Ints(I(6)) + " " + Ints(new List<int>()));
        Console.WriteLine("bytes " + Bytes(new List<byte> { 250, 3, 4 }));
        Console.WriteLine("strs " + Strs(new List<string> { "a", "bb", null, "c" }));
        Console.WriteLine("pairs " + Pairs(new List<Pair> { new Pair { K = "x", V = 1 }, new Pair { K = "y", V = 2 } }));
        Console.WriteLine("nulls " + Nulls(new List<int?> { 1, null, 3 }));
        Console.WriteLine("nested " + Nested(I(5)));
        Console.WriteLine("flow " + Flow(I(10)) + " ret " + Ret(I(9)) + " " + Ret(I(3)) + " goto " + Goto(I(5)) + " " + Goto(I(2)));
        Console.WriteLine("fin " + Fin(I(4)));
        Console.WriteLine("adding " + Try(() => Adding(I(4))));
        Console.WriteLine("removing " + Try(() => Removing(I(4))));
        Console.WriteLine("removing last " + Try(() => RemovingLast(I(3))) + " | " + Try(() => RemovingLast(I(5))));
        Console.WriteLine("setting " + Try(() => Setting(I(3))));
        Console.WriteLine("clearing " + Try(() => Clearing(new List<string> { "aa", "bbb" })));
        Console.WriteLine("null " + Try(() => Null(null!).ToString()));
        Console.WriteLine("twice " + Twice(new List<string> { "p", "q" }));
        Console.WriteLine("mixed " + Try(() => Mixed(new List<string> { "1", "2" }, new List<string> { "a", "b" })));
        Console.WriteLine("closure " + Closure(I(4)));
        return 0;
    }
}
