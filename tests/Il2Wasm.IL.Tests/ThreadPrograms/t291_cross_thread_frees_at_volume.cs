// S3: the threaded allocator at volume across threads. Each thread allocates blocks of several sizes (objects, arrays, strings), hands
// them to the other thread through a queue under a lock, and frees what the other handed it: every block is freed by a thread that did
// not allocate it, in batches, while the allocating thread keeps allocating from the pages the other is freeing into. A block freed
// into a page another thread owns, a page that empties, and the thread caches' flushes all run. The sums are checked on both sides
// (a block handed back corrupted, or twice, or lost, shows in them), and the program holds nothing at the end.
using System;
using System.Collections.Generic;
using System.Threading;

sealed class Small { public int A, B; public Small? Next; }
sealed class Wide { public long A, B, C, D, E, F; public string? Tag; }

static class P
{
    static readonly Queue<object> s_toWorker = new(), s_toMain = new();
    static bool s_done;

    static object Make(int i)
    {
        switch (i & 3)
        {
            case 0: return new Small { A = i, B = i * 3 };
            case 1: return new Wide { A = i, F = i * 7, Tag = "w" + (i & 15) };
            case 2: { var a = new int[8 + (i & 15)]; for (int k = 0; k < a.Length; k++) a[k] = i + k; return a; }
            default: return "str" + i;
        }
    }

    static long Check(object o)
    {
        switch (o)
        {
            case Small s: return s.A + s.B / 3;
            case Wide w: return w.A + w.F / 7 + w.Tag!.Length;
            case int[] a: { long t = 0; foreach (int v in a) t += v - a[0]; return t + a.Length; }
            default: return ((string)o).Length;
        }
    }

    static long Run(Queue<object> send, Queue<object> recv, int n, int salt)
    {
        long sum = 0;
        int sent = 0, got = 0;
        while (sent < n || got < n)
        {
            for (int k = 0; k < 64 && sent < n; k++, sent++) { var o = Make(sent + salt); lock (send) send.Enqueue(o); }
            for (int k = 0; k < 64; k++)
            {
                object? o = null;
                lock (recv) { if (recv.Count > 0) o = recv.Dequeue(); }
                if (o == null) break;
                sum += Check(o);
                got++;
            }
            if (sent >= n && got < n) Thread.Yield();
        }
        return sum;
    }

    static void Main()
    {
        const int N = 60000;
        long w = 0;
        var t = new Thread(() => w = Run(s_toMain, s_toWorker, N, 1));
        t.Start();
        long m = Run(s_toWorker, s_toMain, N, 2);
        t.Join();
        Console.WriteLine("main " + m + " worker " + w + " left " + (s_toWorker.Count + s_toMain.Count));
    }
}
