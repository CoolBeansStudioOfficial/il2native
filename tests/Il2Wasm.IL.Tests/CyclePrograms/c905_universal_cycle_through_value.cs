// live: 0
// Universal shared code and cycles (docs/design/SHIFT-4.md 2.2, D1): a Cell<S> made at run time over a struct the program never
// instantiates it with runs the universal template's code, and its Value is laid out from S's descriptor. Here S's counted field points back
// at the cell that holds it, so the cell and the value form a cycle through a universal field. Each round drops the cycle; the heap check
// requires every cell and string to be freed. Then a cell held by a static and by its own value, with a second cell reached only through the
// first one's value: live while the static holds it, freed once the static is cleared. The output is .NET's.
using System;

public struct S { public object? Back; public string? Tag; public int N; }
public interface ICell { void SetFrom(object o); object Boxed(); }
public sealed class Cell<T> : ICell
{
    public T Value = default!;
    public void SetFrom(object o) { Value = (T)o; }
    public object Boxed() => Value!;
}

static class Program
{
    static ICell? s_root;
    static string Name(string s) => new string(s.ToCharArray());
    static ICell Make(string arg) => (ICell)Activator.CreateInstance(typeof(Cell<>).MakeGenericType(Type.GetType(Name(arg))!))!;

    static void Main()
    {
        GC.KeepAlive(typeof(S));
        long sum = 0;
        for (int round = 0; round < 6; round++)
        {
            var c = Make("S");
            c.SetFrom(new S { Back = c, Tag = "t" + round, N = round });
            var v = (S)c.Boxed();
            sum += v.N + v.Tag!.Length + (ReferenceEquals(v.Back, c) ? 100 : 0);
        }
        Console.WriteLine(sum);
        for (int round = 0; round < 4; round++)
        {
            var second = Make("S");
            s_root = Make("S");
            second.SetFrom(new S { Back = s_root, Tag = "second" + round, N = round });
            s_root.SetFrom(new S { Back = second, Tag = "root" + round, N = 10 + round });
            var r = (S)s_root.Boxed();
            var o = (S)((ICell)r.Back!).Boxed();
            Console.WriteLine(r.Tag + " " + o.Tag + " " + ReferenceEquals(o.Back, s_root));
            s_root = null;
        }
    }
}
