// A DependentHandle made directly, outside any ConditionalWeakTable (Memory/Groups.cs: the program's one dependent hub,
// which every type its constructors are given as the target leads to). The value holds its target: once the target is
// dropped, both go (the value kept only through the handle), the handle reads both dead, and nothing leaks.
// IL2NATIVE_NO_DEPENDENT_TARGETS=1 (every type leads to the hub): the same output.
// IL2NATIVE_DEPENDENT_TARGETS_BREAK=1 (no target type leads to the hub) proves the pair acyclic: the cycle through the
// handle's value is never collected, and the exit check finds objects that no static reaches.
using System;
using System.Runtime;
using System.Runtime.CompilerServices;

sealed class Target { public string Name; public Target(string n) => Name = n; }
sealed class Value { public Target? Back; public string Tag = ""; }

static class Program
{
    static DependentHandle s_h;

    [MethodImpl(MethodImplOptions.NoInlining)]
    static void Make(string n)
    {
        var t = new Target(n);
        var v = new Value { Back = t, Tag = "value of " + n };
        s_h = new DependentHandle(t, v);
        Console.WriteLine("handle: " + (s_h.Dependent is Value dv ? dv.Tag : "none") + " -> " + (s_h.Target is Target dt ? dt.Name : "none") + " (" + t.Name + ", " + v.Tag + ")");
    }

    static void Main(string[] args)
    {
        for (int i = 0; i < 3; i++)
        {
            Make("t" + (i + args.Length));
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
            Console.WriteLine("target " + (s_h.Target != null ? "kept" : "gone") + ", value " + (s_h.Dependent != null ? "kept" : "gone"));
            s_h.Dispose();
        }
        Console.WriteLine("done");
    }
}
