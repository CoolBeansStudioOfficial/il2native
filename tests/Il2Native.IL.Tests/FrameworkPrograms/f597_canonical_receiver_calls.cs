// f597: calls on a __Canon receiver in shared code (shift 2, the canonical cone; case __Canon). Work<T> over 20 types made by
// MakeGenericType runs as Work<__Canon>: `t.Reset()` (T : class) and `t.Bump()` (a constrained call) are calls on a receiver
// of type __Canon. Its cone was empty, so the solve gave these calls no targets and so no effects: on main the second read of
// Program.Log was folded into the first and the delta printed 0. A canonical form admits every type, as object does.
using System;
using System.Collections.Generic;
public interface IReset { void Reset(); }
public interface IBump { int Bump(); }
public sealed class Holder { public Payload P = new Payload(); }
public sealed class Payload { public int V = 42; public string S = "abcdef"; public List<int> L = new List<int> { 1, 2, 3 }; }
public interface IWork { int Run(Holder h, object t); int Run2(Holder h, object t); int Run3(object t); }
public sealed class Work<T> : IWork where T : class, IReset, IBump
{
    public int Run(Holder h, object o) { T t = (T)o; var p = h.P; int a = Program.Log; t.Reset(); return p.V * 1000 + p.S.Length * 100 + p.L.Count * 10 + (Program.Log - a); }
    public int Run2(Holder h, object o) { var l = new List<T> { (T)o }; var p = h.P; int a = Program.Log; foreach (var t in l) t.Reset(); return p.V * 100 + (Program.Log - a) + h.P.V * 10000; }
    public int Run3(object o) => Bumper<T>.Go(o);
}
public static class Bumper<T> where T : IBump
{
    public static int Go(object o) { if (o is not T t) return -1; int a = Program.Log; int r = t.Bump(); return r * 100 + (Program.Log - a); }
}
public sealed class R0 : IReset, IBump { public Holder H = null!; public void Reset() { H.P = new Payload { V = 0, S = "x" }; Program.Log += 1; } public int Bump() { Program.Log += 3; return 0; } }
public sealed class R1 : IReset, IBump { public Holder H = null!; public void Reset() { H.P = new Payload { V = 1, S = "x" }; Program.Log += 2; } public int Bump() { Program.Log += 4; return 1; } }
public sealed class R2 : IReset, IBump { public Holder H = null!; public void Reset() { H.P = new Payload { V = 2, S = "x" }; Program.Log += 3; } public int Bump() { Program.Log += 5; return 2; } }
public sealed class R3 : IReset, IBump { public Holder H = null!; public void Reset() { H.P = new Payload { V = 3, S = "x" }; Program.Log += 4; } public int Bump() { Program.Log += 6; return 3; } }
public sealed class R4 : IReset, IBump { public Holder H = null!; public void Reset() { H.P = new Payload { V = 4, S = "x" }; Program.Log += 5; } public int Bump() { Program.Log += 7; return 4; } }
public sealed class R5 : IReset, IBump { public Holder H = null!; public void Reset() { H.P = new Payload { V = 5, S = "x" }; Program.Log += 6; } public int Bump() { Program.Log += 8; return 5; } }
public sealed class R6 : IReset, IBump { public Holder H = null!; public void Reset() { H.P = new Payload { V = 6, S = "x" }; Program.Log += 7; } public int Bump() { Program.Log += 9; return 6; } }
public sealed class R7 : IReset, IBump { public Holder H = null!; public void Reset() { H.P = new Payload { V = 7, S = "x" }; Program.Log += 8; } public int Bump() { Program.Log += 10; return 7; } }
public sealed class R8 : IReset, IBump { public Holder H = null!; public void Reset() { H.P = new Payload { V = 8, S = "x" }; Program.Log += 9; } public int Bump() { Program.Log += 11; return 8; } }
public sealed class R9 : IReset, IBump { public Holder H = null!; public void Reset() { H.P = new Payload { V = 9, S = "x" }; Program.Log += 10; } public int Bump() { Program.Log += 12; return 9; } }
public sealed class R10 : IReset, IBump { public Holder H = null!; public void Reset() { H.P = new Payload { V = 10, S = "x" }; Program.Log += 11; } public int Bump() { Program.Log += 13; return 10; } }
public sealed class R11 : IReset, IBump { public Holder H = null!; public void Reset() { H.P = new Payload { V = 11, S = "x" }; Program.Log += 12; } public int Bump() { Program.Log += 14; return 11; } }
public sealed class R12 : IReset, IBump { public Holder H = null!; public void Reset() { H.P = new Payload { V = 12, S = "x" }; Program.Log += 13; } public int Bump() { Program.Log += 15; return 12; } }
public sealed class R13 : IReset, IBump { public Holder H = null!; public void Reset() { H.P = new Payload { V = 13, S = "x" }; Program.Log += 14; } public int Bump() { Program.Log += 16; return 13; } }
public sealed class R14 : IReset, IBump { public Holder H = null!; public void Reset() { H.P = new Payload { V = 14, S = "x" }; Program.Log += 15; } public int Bump() { Program.Log += 17; return 14; } }
public sealed class R15 : IReset, IBump { public Holder H = null!; public void Reset() { H.P = new Payload { V = 15, S = "x" }; Program.Log += 16; } public int Bump() { Program.Log += 18; return 15; } }
public sealed class R16 : IReset, IBump { public Holder H = null!; public void Reset() { H.P = new Payload { V = 16, S = "x" }; Program.Log += 17; } public int Bump() { Program.Log += 19; return 16; } }
public sealed class R17 : IReset, IBump { public Holder H = null!; public void Reset() { H.P = new Payload { V = 17, S = "x" }; Program.Log += 18; } public int Bump() { Program.Log += 20; return 17; } }
public sealed class R18 : IReset, IBump { public Holder H = null!; public void Reset() { H.P = new Payload { V = 18, S = "x" }; Program.Log += 19; } public int Bump() { Program.Log += 21; return 18; } }
public sealed class R19 : IReset, IBump { public Holder H = null!; public void Reset() { H.P = new Payload { V = 19, S = "x" }; Program.Log += 20; } public int Bump() { Program.Log += 22; return 19; } }
public static class Program
{
    public static int Log;
    static void Main()
    {
        var types = new Type[] { typeof(R0), typeof(R1), typeof(R2), typeof(R3), typeof(R4), typeof(R5), typeof(R6), typeof(R7), typeof(R8), typeof(R9), typeof(R10), typeof(R11), typeof(R12), typeof(R13), typeof(R14), typeof(R15), typeof(R16), typeof(R17), typeof(R18), typeof(R19) };
        long sum = 0;
        for (int i = 0; i < types.Length; i++)
        {
            var tt = Type.GetType(types[i].Name)!;
            var w = (IWork)Activator.CreateInstance(typeof(Work<>).MakeGenericType(tt))!;
            var h = new Holder();
            var t = Activator.CreateInstance(tt)!;
            tt.GetField("H")!.SetValue(t, h);
            int x = w.Run(h, t), y = w.Run2(h, t), z = w.Run3(t);
            Console.Write(x + "/" + y + "/" + z + " ");
            sum += x + y + z;
        }
        Console.WriteLine();
        Console.WriteLine(sum + " " + Log);
    }
}
