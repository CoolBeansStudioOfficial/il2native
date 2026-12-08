// The shape of System.Threading.TimerQueue: a static constructor builds the objects through a callee (an array of queues,
// each made by a constructor that reads a clock), timers link into a queue's doubly linked lists and refer back to it,
// and a timer's payload must be freed when its timer is deleted. The callee is inlined into the type initializer or it is
// not (IL2NATIVE_INLINE_CCTOR=1 inlines there): the payloads' finalizers count what lives, and it is the same either way.
using System;
using System.Runtime.CompilerServices;

class Payload
{
    public static int Live;
    public Payload() { System.Threading.Interlocked.Increment(ref Live); }
    ~Payload() { System.Threading.Interlocked.Decrement(ref Live); }
}

sealed class Timer
{
    public Queue Owner; public Timer Next, Prev; public object State; public uint Due;
}

sealed class Queue
{
    public readonly int Id; public long Last; public Timer First;
    public Queue(int id) { Id = id; Last = Environment.TickCount64; }

    public static Queue[] Instances { get; } = Create();
    static Queue[] Create()
    {
        var qs = new Queue[Math.Max(2, Environment.ProcessorCount)];
        for (int i = 0; i < qs.Length; i++) qs[i] = new Queue(i);
        return qs;
    }

    public void Add(Timer t)
    {
        t.Owner = this;
        if (First != null) { t.Next = First; First.Prev = t; }
        First = t;
    }
    public void Delete(Timer t)
    {
        if (t.Prev != null) t.Prev.Next = t.Next; else First = t.Next;
        if (t.Next != null) t.Next.Prev = t.Prev;
        t.Next = t.Prev = null; t.Owner = null;
    }
}

static class Program
{
    [MethodImpl(MethodImplOptions.NoInlining)]
    static void Round(int n)
    {
        var q = Queue.Instances[n % Queue.Instances.Length];
        var ts = new Timer[4];
        for (int i = 0; i < ts.Length; i++) { ts[i] = new Timer { State = new Payload(), Due = (uint)i }; q.Add(ts[i]); }
        q.Delete(ts[1]); q.Delete(ts[3]);
        ts[1] = null; ts[3] = null;
        q.Delete(ts[0]); q.Delete(ts[2]);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static void Keep()
    {
        // a timer left in the queue stays live until it is deleted
        var q = Queue.Instances[0];
        var t = new Timer { State = new Payload() };
        q.Add(t);
        s_kept = t;
    }
    static Timer s_kept;

    static int Main()
    {
        for (int i = 0; i < 6; i++) Round(i);
        GC.Collect(); GC.WaitForPendingFinalizers();
        Console.WriteLine("after rounds " + Payload.Live);
        Keep();
        GC.Collect(); GC.WaitForPendingFinalizers();
        Console.WriteLine("kept " + Payload.Live);
        Queue.Instances[0].Delete(s_kept); s_kept = null;
        GC.Collect(); GC.WaitForPendingFinalizers();
        Console.WriteLine("deleted " + Payload.Live);
        return 0;
    }
}
