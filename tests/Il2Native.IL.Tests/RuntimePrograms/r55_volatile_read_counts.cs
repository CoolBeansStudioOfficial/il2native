// Volatile.Read<T>(ref location) reads `Unsafe.As<T, VolatileObject>(ref location).Value`: the field is the helper's, the memory
// is each caller's location. The type sets join what the location holds (TypeSets' LdFld rule, IL2NATIVE_NO_REINTERPRET_FIELD_READS=1
// leaves only what other instantiations stored in VolatileObject.Value): a Type stored through Volatile.Write made the read look like
// an immortal RuntimeType only, its counts were elided, and a caller that joins it with a fresh object released it once a call: the
// holder was freed under its static (Console.WriteLine(int) did this to Console.Out in r06).
using System;
using System.Runtime.CompilerServices;
using System.Threading;

sealed class Holder
{
    public int Value;
    public string Name = "holder";
}

static class Program
{
    static Holder? s_holder;
    static Type? s_type;

    [MethodImpl(MethodImplOptions.NoInlining)] static Holder Make() { var h = new Holder { Value = 7 }; Volatile.Write(ref s_holder, h); return h; }
    [MethodImpl(MethodImplOptions.NoInlining)] static Holder Get() => Volatile.Read(ref s_holder) ?? Make();
    [MethodImpl(MethodImplOptions.NoInlining)] static void Churn() { for (int i = 0; i < 40; i++) { var x = new Holder { Value = i, Name = new string('q', 3) }; GC.KeepAlive(x); } }

    static void Main()
    {
        Volatile.Write(ref s_type, typeof(Holder));
        Console.WriteLine(Volatile.Read(ref s_type)!.Name);
        int sum = 0;
        for (int k = 0; k < 6; k++)
        {
            var h = Get();
            sum += h.Value;
            Churn();
            Console.WriteLine(Get().Name + " " + Get().Value);
        }
        Console.WriteLine(sum);
    }
}
