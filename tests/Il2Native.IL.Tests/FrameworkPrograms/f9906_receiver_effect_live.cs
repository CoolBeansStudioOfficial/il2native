#nullable enable
using System;
using System.Runtime.CompilerServices;
sealed class Landing
{
    public int Value;
    [MethodImpl(MethodImplOptions.NoInlining)] public int Size() => Value + Side();
    [MethodImpl(MethodImplOptions.NoInlining)] static int Side() { Console.WriteLine("body"); return 1; }
}
sealed class Holder
{
    readonly Landing value;
    public Holder(Landing v) { value = v; }
    [MethodImpl(MethodImplOptions.NoInlining)] public Landing Get() => value;
}
static class P
{
    [MethodImpl(MethodImplOptions.NoInlining)]
    static int Probe(object? input) => ((Holder)input!).Get().Size();
    static void Main(string[] args)
    {
        var landing = new Landing { Value = 17 };
        Console.WriteLine(landing.Value);
        try { Probe(null); } catch (NullReferenceException) { Console.WriteLine("null"); }
        try { Probe(new object()); } catch (InvalidCastException) { Console.WriteLine("cast"); }
        Console.WriteLine(Probe(new Holder(landing)));
        
    }
}