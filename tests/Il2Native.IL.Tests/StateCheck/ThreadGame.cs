// A program with a worker thread, for the snapshot check of a threaded module (docs/SNAPSHOT.md, state-check-threads.mjs):
// the worker builds a ring of byte arrays and counts its turns; the host parks it, keeps the memory, lets it go, and puts
// the state back into an instance that never ran, where a new worker goes on from the count.
using System;
using System.Runtime.InteropServices;
using System.Threading;

namespace ThreadGame;

public sealed class Slot
{
    public byte[] Data = [];
    public int Turn;
}

public static class G
{
    static readonly Slot[] s_ring = new Slot[64];
    static int s_ticks;
    static int s_stop;
    static Thread? s_worker;

    static void Loop()
    {
        while (Volatile.Read(ref s_stop) == 0)
        {
            int t = Volatile.Read(ref s_ticks);
            // (a few kilobytes a turn: the allocator takes a new page now and then, its slow path a safe point)
            s_ring[t & 63] = new Slot { Data = new byte[2048 + (t & 255)], Turn = t };
            s_ring[t & 63].Data[0] = (byte)t;
            Volatile.Write(ref s_ticks, t + 1);
            Thread.Sleep(1);
        }
    }

    // a worker that goes on from the count in memory (a restored state has the one it was taken from, which is not there)
    [UnmanagedCallersOnly(EntryPoint = "start")]
    public static void Start()
    {
        Volatile.Write(ref s_stop, 0);
        s_worker = new Thread(Loop) { IsBackground = true };
        s_worker.Start();
    }

    [UnmanagedCallersOnly(EntryPoint = "ticks")]
    public static int Ticks() => Volatile.Read(ref s_ticks);

    // what the ring holds: its turns and the first byte of each array
    [UnmanagedCallersOnly(EntryPoint = "digest")]
    public static int Digest()
    {
        int h = 17;
        foreach (var s in s_ring) if (s != null) h = h * 31 + s.Turn * 7 + s.Data.Length + s.Data[0];
        return h;
    }

    [UnmanagedCallersOnly(EntryPoint = "stop")]
    public static void Stop()
    {
        Volatile.Write(ref s_stop, 1);
        s_worker?.Join();
    }
}
