// A static read, written through Volatile.Write (a ref reinterpreted as a struct with the field, in the framework), and read again:
// the second read is not the first. Console.Out's double-checked initialisation of s_outputEncoding is this shape, and a merge
// of the two reads (RedundantLoads) left Console.Out with a null encoding (NullReferenceException in RemovePreamble). The solver
// records a store through a reinterpreting ref (Unsafe.As, Add...) under the helper's field and, since the fix, under the ref's
// own location too (MethodSummary.Provenance).
using System;
using System.Threading;

static class P
{
    static object? s_o;
    static string? s_s;
    static readonly object s_lock = new();

    static object Get()
    {
        var a = Volatile.Read(ref s_o);
        if (a == null)
        {
            lock (s_lock)
            {
                if (s_o == null) Volatile.Write(ref s_o, new object());
                a = s_o;
            }
        }
        return a;
    }

    static string Name(int i)
    {
        if (s_s == null)
        {
            Volatile.Write(ref s_s, "name" + i);
        }
        return s_s + (s_s.Length > 0 ? "!" : "?");
    }

    static void Main()
    {
        Console.WriteLine(Get() != null);
        Console.WriteLine(ReferenceEquals(Get(), Get()));
        Console.WriteLine(Name(1));
        Console.WriteLine(Name(2));
    }
}
