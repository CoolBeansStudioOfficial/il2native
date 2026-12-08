// Statics and cycle-capable objects (Lower/Groups.cs): a store into a static readonly field pins its object (it lives as
// long as the program), a store into a static that is not readonly does not, so the object it replaces is freed; and an
// allocation goes straight to the arena allocation or the plain one by its type. Here self-looped nodes put in a static
// one after the other, each replaced and collected, beside one kept in a readonly static.
// IL2NATIVE_NO_STATIC_PIN=1, IL2NATIVE_NO_ALLOC_REDIRECT=1: the same output.
// IL2NATIVE_ALLOC_REDIRECT_BREAK=1 (each allocation sent to the other function) loses the cycles.
using System;
using System.Collections.Generic;

sealed class CNode { public CNode? Next; public string Name; public CNode(string n) => Name = n; }

static class Program
{
    static CNode? s_cur;
    static readonly CNode s_kept = MakeLoop("kept");

    static CNode MakeLoop(string n) { var x = new CNode(n); x.Next = x; return x; }

    static int Main(string[] args)
    {
        var weak = new List<WeakReference>();
        for (int i = 0; i < 4; i++)
        {
            var n = MakeLoop("n" + (i + args.Length));
            weak.Add(new WeakReference(n));
            s_cur = n;
            Console.WriteLine(s_cur.Next!.Name + " " + s_kept.Next!.Name);
        }
        s_cur = null;
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        int alive = 0;
        foreach (var w in weak) if (w.IsAlive) alive++;
        Console.WriteLine("weak set " + alive);
        return 0;
    }
}
