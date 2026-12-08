// Objects that live in their frame (Memory/FrameObjects.cs, escape analysis): an object only its own frame can reach is
// made in the frame. One stored into a field escapes and must be on the heap: here a Pair made in Fill is stored into a
// holder and read after Fill has returned and other frames have run over its memory. IL2NATIVE_FRAME_OBJECTS_BREAK=1 (the
// rule broken: a stored object still counts as the frame's) leaves the holder pointing into a dead frame: other values,
// or a crash.
using System;

sealed class Pair { public int A; public int B; public long C; }
sealed class Holder { public Pair? P; }

static class P
{
    static int Fill(Holder h, int x)
    {
        var p = new Pair { A = x, B = x * 2, C = x * 3L };
        int s = p.A + p.B;
        h.P = p;
        return s;
    }

    // (frames of their own, with objects of their own in them, over the memory Fill's frame had)
    static long Scribble(int n)
    {
        var q = new Pair { A = -1, B = -2, C = -3 };
        var r = new Pair { A = n, B = n, C = n };
        long t = q.A + q.B + q.C + r.A + r.B + r.C;
        return n > 0 ? t + Scribble(n - 1) : t;
    }

    static void Main(string[] args)
    {
        var holders = new Holder[3];
        int sum = 0;
        for (int i = 0; i < holders.Length; i++) { holders[i] = new Holder(); sum += Fill(holders[i], 10 * (i + 1) + args.Length); }
        Console.WriteLine("scribble " + Scribble(8));
        foreach (var h in holders) Console.WriteLine($"pair {h.P!.A} {h.P.B} {h.P.C}");
        Console.WriteLine("sum " + sum);
    }
}
