// A static's reference read once before a loop (Wasm/StaticLoads.cs fed by IlCompiler.NoteStableStatic): only a
// static nothing but its own type's static constructor stores. A static the loop's callees replace, one whose
// address is taken, and one the constructor fills in a loop of its own must each be read again where the program
// reads it. IL2WASM_NO_STATIC_HOIST=1: every read stays where it is.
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
        var names = new List<string>();
        for (int i = 0; i < 3; i++) { names.Add(Addressed.s_name); Addressed.Swap(ref Addressed.s_name, "n" + i); }
        Console.WriteLine("addressed " + string.Join(",", names) + " " + Addressed.s_name);
        long sl = 0;
        for (int i = 0; i < SelfLoop.s_arr.Length; i++) sl += SelfLoop.s_arr[i] * (i + 1);
        Console.WriteLine($"selfloop {SelfLoop.s_arr.Length} {sl}");
        return 0;
    }
}
