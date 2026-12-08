// A program whose worker only computes, for the snapshot check of a threaded module (state-check-threads.mjs): its loop
// never allocates, waits or sleeps, so only a safe point in the loop itself (StateExports.cs, loop safe points) lets the
// host park it. The exports are ThreadGame's: start, ticks, digest, stop.
using System;
using System.Runtime.InteropServices;
using System.Threading;

namespace SpinGame;

public static class G
{
    static int s_ticks;
    static int s_sum;
    static int s_stop;
    static Thread? s_worker;

    static void Loop()
    {
        while (Volatile.Read(ref s_stop) == 0)
        {
            int t = Volatile.Read(ref s_ticks);
            // (a little arithmetic a turn, kept in memory: the state a snapshot keeps)
            int x = t;
            for (int i = 0; i < 64; i++) x = x * 1103515245 + 12345;
            Volatile.Write(ref s_sum, s_sum ^ x);
            Volatile.Write(ref s_ticks, t + 1);
        }
    }

    [UnmanagedCallersOnly(EntryPoint = "start")]
    public static void Start()
    {
        Volatile.Write(ref s_stop, 0);
        s_worker = new Thread(Loop) { IsBackground = true };
        s_worker.Start();
    }

    [UnmanagedCallersOnly(EntryPoint = "ticks")]
    public static int Ticks() => Volatile.Read(ref s_ticks);

    [UnmanagedCallersOnly(EntryPoint = "digest")]
    public static int Digest() => Volatile.Read(ref s_ticks) * 31 + Volatile.Read(ref s_sum);

    [UnmanagedCallersOnly(EntryPoint = "stop")]
    public static void Stop()
    {
        Volatile.Write(ref s_stop, 1);
        s_worker?.Join();
    }
}
