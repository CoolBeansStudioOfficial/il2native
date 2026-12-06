// f599: shared code over value types (shift 2, the canonical cone; case __UniversalCanon). __UniversalCanon is a value type to the
// type system (base System.ValueType), so its cone was empty too. Universal sharing is off on main (IlContext.SupportsUniversalCanon),
// and value instances cannot be made by reflection, so these instantiations
// are named and stay exact here; the program pins the shapes that become Work<__UniversalCanon> once shift 4 shares them:
// `o is T`, `(T)o`, a constrained call on a T whose target writes a static the caller reads again, and List<T>/T[] of the values.
using System;
using System.Collections.Generic;
public interface IBump { int Bump(); }
public interface IWork { int Run(object o, object[] all); }
public sealed class Work<T> : IWork where T : struct, IBump
{
    public int Run(object o, object[] all)
    {
        if (o is not T) return -1;
        T t = (T)o;
        int a = Program.Log;
        int r = t.Bump();
        int d = Program.Log - a;
        var mine = new List<T>();
        foreach (var x in all) if (x is T y) mine.Add(y);
        T[] arr = mine.ToArray();
        IEnumerable<T> seq = arr;
        int n = 0;
        foreach (var y in seq) { a = Program.Log; n += y.Bump() + (Program.Log - a); }
        return r * 10000 + d * 100 + arr.Length * 10 + n;
    }
}
public struct V0 : IBump { public int K; public object? Ref; public int Bump() { Program.Log += K + 0; return 0; } }
public struct V1 : IBump { public int K; public object? Ref; public int Bump() { Program.Log += K + 1; return 1; } }
public struct V2 : IBump { public int K; public object? Ref; public int Bump() { Program.Log += K + 2; return 2; } }
public struct V3 : IBump { public int K; public object? Ref; public int Bump() { Program.Log += K + 3; return 3; } }
public struct V4 : IBump { public int K; public object? Ref; public int Bump() { Program.Log += K + 4; return 4; } }
public struct V5 : IBump { public int K; public object? Ref; public int Bump() { Program.Log += K + 5; return 5; } }
public struct V6 : IBump { public int K; public object? Ref; public int Bump() { Program.Log += K + 6; return 6; } }
public struct V7 : IBump { public int K; public object? Ref; public int Bump() { Program.Log += K + 7; return 7; } }
public struct V8 : IBump { public int K; public object? Ref; public int Bump() { Program.Log += K + 8; return 8; } }
public struct V9 : IBump { public int K; public object? Ref; public int Bump() { Program.Log += K + 9; return 9; } }
public struct V10 : IBump { public int K; public object? Ref; public int Bump() { Program.Log += K + 10; return 10; } }
public struct V11 : IBump { public int K; public object? Ref; public int Bump() { Program.Log += K + 11; return 11; } }
public struct V12 : IBump { public int K; public object? Ref; public int Bump() { Program.Log += K + 12; return 12; } }
public struct V13 : IBump { public int K; public object? Ref; public int Bump() { Program.Log += K + 13; return 13; } }
public struct V14 : IBump { public int K; public object? Ref; public int Bump() { Program.Log += K + 14; return 14; } }
public struct V15 : IBump { public int K; public object? Ref; public int Bump() { Program.Log += K + 15; return 15; } }
public struct V16 : IBump { public int K; public object? Ref; public int Bump() { Program.Log += K + 16; return 16; } }
public struct V17 : IBump { public int K; public object? Ref; public int Bump() { Program.Log += K + 17; return 17; } }
public struct V18 : IBump { public int K; public object? Ref; public int Bump() { Program.Log += K + 18; return 18; } }
public struct V19 : IBump { public int K; public object? Ref; public int Bump() { Program.Log += K + 19; return 19; } }
public static class Program
{
    public static int Log;
    static void Main()
    {
        var works = new IWork[] { new Work<V0>(), new Work<V1>(), new Work<V2>(), new Work<V3>(), new Work<V4>(), new Work<V5>(), new Work<V6>(), new Work<V7>(), new Work<V8>(), new Work<V9>(), new Work<V10>(), new Work<V11>(), new Work<V12>(), new Work<V13>(), new Work<V14>(), new Work<V15>(), new Work<V16>(), new Work<V17>(), new Work<V18>(), new Work<V19>() };
        var objs = new object[] { new V0 { K = 1, Ref = "r0" }, new V1 { K = 2, Ref = "r1" }, new V2 { K = 3, Ref = "r2" }, new V3 { K = 4, Ref = "r3" }, new V4 { K = 5, Ref = "r4" }, new V5 { K = 1, Ref = "r5" }, new V6 { K = 2, Ref = "r6" }, new V7 { K = 3, Ref = "r7" }, new V8 { K = 4, Ref = "r8" }, new V9 { K = 5, Ref = "r9" }, new V10 { K = 1, Ref = "r10" }, new V11 { K = 2, Ref = "r11" }, new V12 { K = 3, Ref = "r12" }, new V13 { K = 4, Ref = "r13" }, new V14 { K = 5, Ref = "r14" }, new V15 { K = 1, Ref = "r15" }, new V16 { K = 2, Ref = "r16" }, new V17 { K = 3, Ref = "r17" }, new V18 { K = 4, Ref = "r18" }, new V19 { K = 5, Ref = "r19" } };
        var all = new object[] { objs[3], objs[5], "s", objs[3], objs[17], 7 };
        long sum = 0;
        for (int i = 0; i < works.Length; i++)
        {
            var w = works[i];
            int x = w.Run(objs[i], all);
            int y = w.Run(objs[(i + 1) % objs.Length], all);
            Console.Write(x + "/" + y + " ");
            sum += x + y;
        }
        Console.WriteLine();
        Console.WriteLine(sum + " " + Log);
    }
}
