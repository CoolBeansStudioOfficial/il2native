// live: 0
// Universal storage that is overwritten and that holds its own object: a made Holder<Pair> whose struct field refers to the
// holder itself (a one-object cycle through universal storage), its value replaced several times first (each old struct's
// references released through the descriptor), then a ring of three made holders over two different structs.
using System;

public struct Pair { public object? Ref; public int N; public string? Tag; }
public struct Wide { public long A; public object? First; public double B; public object? Second; }
public interface IGet<T> { T Get(); void Put(T v); }
public sealed class Holder<T> : IGet<T>
{
    public T Value = default!;
    public T Get() => Value;
    public void Put(T v) { Value = v; }
}

static class Program
{
    static string Name(string s) => new string(s.ToCharArray());
    static void Main()
    {
        GC.KeepAlive(new Type[] { typeof(Pair), typeof(Wide) });
        var hp = typeof(Holder<>).MakeGenericType(Type.GetType(Name("Pair"))!);
        var hw = typeof(Holder<>).MakeGenericType(Type.GetType(Name("Wide"))!);
        var self = (IGet<Pair>)Activator.CreateInstance(hp)!;
        for (int i = 0; i < 4; i++) self.Put(new Pair { Ref = new object(), N = i, Tag = Name("v" + i) });
        self.Put(new Pair { Ref = self, N = 99, Tag = Name("self") });
        Console.WriteLine(ReferenceEquals(self.Get().Ref, self) + " " + self.Get().N + " " + self.Get().Tag);

        var a = (IGet<Pair>)Activator.CreateInstance(hp)!;
        var b = (IGet<Wide>)Activator.CreateInstance(hw)!;
        var c = (IGet<Pair>)Activator.CreateInstance(hp)!;
        a.Put(new Pair { Ref = b, N = 1 });
        b.Put(new Wide { A = 2, First = c, B = 2.5, Second = Name("mid") });
        c.Put(new Pair { Ref = a, N = 3 });
        var w = b.Get();
        Console.WriteLine(w.A + " " + w.B + " " + w.Second + " " + ReferenceEquals(((IGet<Pair>)w.First!).Get().Ref, a) + " " + ReferenceEquals(a.Get().Ref, b));
    }
}
