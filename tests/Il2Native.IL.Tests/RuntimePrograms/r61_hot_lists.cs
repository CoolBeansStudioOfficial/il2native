// Freed small blocks wait on a list per size (Rt.HotFree, Rt.HotTake; the class functions of Lower/AllocClasses.cs take from it
// too), up to 256 KB in all, and are taken back last freed first: a structure let go in one go and made again gets its
// blocks back without the pages, each block once. Trees and lists of three sizes are made, let go (under the limit and well
// over it), made again interleaved, and every object keeps its own fields. IL2NATIVE_HOT_LISTS_BREAK=1 (the rule broken: a
// block taken stays at the head of its list) gives the next objects of the size the same block: their fields overwrite
// each other and the sums change.
using System;

sealed class N24 { public N24? L, R; public int V; }
sealed class N32 { public N32? Next; public long A; public int B; public object? O; }
sealed class N48 { public long A, B, C, D; public N48? Next; }

static class P
{
    static N24? Tree(int d, ref int c) { if (d < 0) return null; var n = new N24 { V = c++ }; n.L = Tree(d - 1, ref c); n.R = Tree(d - 1, ref c); return n; }
    static long Sum(N24? n) => n == null ? 0 : n.V * 3L + Sum(n.L) + Sum(n.R);

    static N32? List32(int k) { N32? h = null; for (int i = 0; i < k; i++) h = new N32 { Next = h, A = i * 7L, B = i, O = (i & 1) == 0 ? null : "o" }; return h; }
    static long Sum32(N32? h) { long s = 0; for (; h != null; h = h.Next) s += h.A + h.B + (h.O == null ? 0 : 5); return s; }

    static N48? List48(int k) { N48? h = null; for (int i = 0; i < k; i++) h = new N48 { Next = h, A = i, B = -i, C = i * 2L, D = 1 }; return h; }
    static long Sum48(N48? h) { long s = 0; for (; h != null; h = h.Next) s += h.A * 3 + h.B + h.C + h.D; return s; }

    static void Main()
    {
        long total = 0;
        for (int round = 0; round < 6; round++)
        {
            int c = round;
            var t = Tree(round < 3 ? 8 : 14, ref c);        // 511 nodes (under the limit), then 32767 (well over it)
            var a = List32(round * 500 + 10);
            var b = List48(round * 300 + 5);
            long s1 = Sum(t), s2 = Sum32(a), s3 = Sum48(b);
            t = null; a = null;                              // let go: onto the lists
            int c2 = 1000;
            var t2 = Tree(9, ref c2);                        // made again from them, interleaved with the other sizes
            var a2 = List32(700);
            var b2 = List48(900);
            Console.WriteLine($"{round}: {s1} {s2} {s3} | {Sum(t2)} {Sum32(a2)} {Sum48(b2)} {Sum48(b)}");
            total += s1 + s2 + s3 + Sum(t2) + Sum32(a2) + Sum48(b2);
        }
        Console.WriteLine(total);
    }
}
