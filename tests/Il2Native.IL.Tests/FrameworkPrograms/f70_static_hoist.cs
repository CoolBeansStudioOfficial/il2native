// A static's reference read once before a loop (Wasm/StaticLoads.cs fed by IlCompiler.NoteStableStatic): only a
// static nothing but its own type's static constructor stores. A static the loop's callees replace, one whose
// address is taken, and one the constructor fills in a loop of its own must each be read again where the program
// reads it. Such a static is also borrowed across calls (Memory/Borrows.cs CctorOnlyStatic): its constructor
// replaces it between calls of a helper that reads it, and the old objects must be freed then, not kept.
// IL2NATIVE_NO_STATIC_HOIST=1: every read stays where it is; IL2NATIVE_NO_CCTOR_STATICS=1: such reads are counted.
// IL2NATIVE_STATIC_HOIST_BREAK=1 (every static taken as written by its constructor only) reads a replaced one once.
using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Threading;

sealed class P { public int Life; public string Tag = ""; }

static class Stable
{
    // (stored by the constructor only: hoisted out of loops)
    public static List<P> s_items = new();
    public static readonly string[] s_words = "a bb ccc dddd".Split(' ');
}

static class Lazy
{
    // (the constructor runs inside the loop below, at the first read: the loop keeps its check)
    public static List<int> s_list = Fill();
    static List<int> Fill() { var l = new List<int>(); for (int i = 0; i < 5; i++) l.Add(i * i); return l; }
}

static class Changing
{
    public static List<int> s_list = new() { 1 };
    [MethodImpl(MethodImplOptions.NoInlining)] public static void Replace(int n) { s_list = new List<int> { n, n }; }
}

static class Unset
{
    // (no constructor, so no initialization check: only the fact that a callee stores it keeps the loop reading it again)
    public static List<int> s_list;
    [MethodImpl(MethodImplOptions.NoInlining)] public static void Replace(int n) { s_list = new List<int> { n, n, n }; }
}

static class Addressed
{
    public static string s_name = "first";
    [MethodImpl(MethodImplOptions.NoInlining)] public static void Swap(ref string slot, string v) => Interlocked.Exchange(ref slot, v);
}

static class SelfLoop
{
    // (its constructor reads and replaces it in a loop: never hoisted there)
    public static int[] s_arr;
    static SelfLoop()
    {
        s_arr = new int[1];
        for (int i = 0; i < 4; i++) { var a = new int[s_arr.Length + 1]; Array.Copy(s_arr, a, s_arr.Length); a[^1] = i; s_arr = a; }
    }
}

sealed class Box { public int V; public static int Live; public Box(int v) { V = v; Live++; } ~Box() { } }

static class Replacing
{
    public static Box s_box;
    public static readonly List<int> s_seen = new();
    [MethodImpl(MethodImplOptions.NoInlining)] static void Note() { var b = s_box; s_seen.Add(b.V); Touch(); s_seen.Add(b.V * 10); }
    [MethodImpl(MethodImplOptions.NoInlining)] static void Touch() { s_seen.Add(-1); }
    static Replacing()
    {
        s_box = new Box(1);
        for (int i = 2; i < 5; i++) { Note(); s_box = new Box(i); }
        Note();
    }
}

static class Program
{
    static int Main()
    {
        for (int i = 0; i < 40; i++) Stable.s_items.Add(new P { Life = i % 7, Tag = Stable.s_words[i & 3] });
        long sum = 0;
        for (int f = 0; f < 5; f++)
        {
            int w = 0;
            for (int i = 0; i < Stable.s_items.Count; i++)
            {
                var p = Stable.s_items[i];
                if (--p.Life > 0) { Stable.s_items[w++] = p; sum += p.Tag.Length; }
            }
            Stable.s_items.RemoveRange(w, Stable.s_items.Count - w);
        }
        Console.WriteLine($"stable {sum} {Stable.s_items.Count}");
        long lz = 0;
        for (int i = 0; i < 5; i++) lz += Lazy.s_list[i];
        Console.WriteLine($"lazy {lz}");
        long ch = 0;
        for (int i = 0; i < 6; i++) { ch += Changing.s_list[0] + Changing.s_list.Count; if (i % 2 == 0) Changing.Replace(i + 10); }
        Console.WriteLine($"changing {ch}");
        Unset.s_list = new List<int> { 7 };
        long un = 0;
        for (int i = 0; i < 6; i++) { un += Unset.s_list[0] + Unset.s_list.Count; if (i % 2 == 0) Unset.Replace(i + 20); }
        Console.WriteLine($"unset {un}");
        var names = new List<string>();
        for (int i = 0; i < 3; i++) { names.Add(Addressed.s_name); Addressed.Swap(ref Addressed.s_name, "n" + i); }
        Console.WriteLine("addressed " + string.Join(",", names) + " " + Addressed.s_name);
        long sl = 0;
        for (int i = 0; i < SelfLoop.s_arr.Length; i++) sl += SelfLoop.s_arr[i] * (i + 1);
        Console.WriteLine($"selfloop {SelfLoop.s_arr.Length} {sl}");
        Console.WriteLine("replacing " + string.Join(",", Replacing.s_seen) + " " + Replacing.s_box.V);
        return 0;
    }
}
