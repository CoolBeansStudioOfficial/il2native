// Statics a static constructor sets, run at compile time (Lower/Preinit): a type is preinitialized only when no code that
// runs later stores its reference statics (an object left in the data would never be freed, where .NET frees it once
// replaced: here a weak reference sees the first box go), and a static's preinitialized value is a fact only while no code
// stores it (a counter the program bumps reads its new values).
// IL2NATIVE_PREINIT_WRITTEN_CHECK_BREAK=1 (the type preinitialized though its reference static is replaced) keeps the first
// box alive; IL2NATIVE_PREINIT_FACTS_BREAK=1 (the compile-time value a fact though code stores the static) reads the counter as 5.
// IL2NATIVE_PREINIT_BREAK=1 (a preinitialized constructor's statics left at their defaults) prints zeros and nulls.
using System;
using System.Runtime.CompilerServices;

sealed class Box { public int V; public Box(int v) { V = v; } }

static class Holder
{
    public static Box s_box = new Box(1);
    public static readonly int[] s_data = { 1, 2, 3 };
}

static class Counter
{
    public static int s_count = 5;
    public static readonly string s_name = "counter";
}

static class Program
{
    [MethodImpl(MethodImplOptions.NoInlining)] static void Bump() { Counter.s_count += 2; }
    [MethodImpl(MethodImplOptions.NoInlining)] static void Replace() { Holder.s_box = new Box(2); }

    static int Main()
    {
        var first = new WeakReference(Holder.s_box);
        Console.WriteLine($"box {Holder.s_box.V} alive {first.IsAlive} {Holder.s_data.Length}");
        Replace();
        GC.Collect();
        GC.WaitForPendingFinalizers();
        Console.WriteLine($"box {Holder.s_box.V} first alive {first.IsAlive}");
        Bump(); Bump();
        Console.WriteLine($"{Counter.s_name} {Counter.s_count}");
        return 0;
    }
}
