// live: 2
// (the two queues are held by the static array for the program's life and are live at the end: since the type sets no longer put them
// in a group they are counted objects; the garbage cycles are what is checked, by the finalizers)
// The shape of the timer queues (TimerQueue.Instances): a static readonly array of objects, filled by a helper the
// static constructor calls, that live as long as the program. Garbage cycles that link into such an object (a timer
// queue's list, here Queue.Head) must not be merged with it: the queue is held by the static for good, so a group it
// joined would never reach a total of 0. Their finalizers say they were freed while the queues were still held (MEMORY-IR 2.5).
using System;

sealed class Queue { public Item? Head; public int Count; }
sealed class Item
{
    public static int Fin;
    public Queue? Owner; public Item? Next, Prev; public string Name = "";
    public Item(string n) { Name = n; }
    ~Item() { Fin++; }
}

static class Reg
{
    public static readonly Queue[] All = Make();
    static Queue[] Make() { var a = new Queue[2]; for (int i = 0; i < a.Length; i++) a[i] = new Queue(); return a; }
}

static class Program
{
    static void Round(int i)
    {
        var q = Reg.All[i & 1];
        var a = new Item("a" + i); var b = new Item("b" + i);
        a.Next = b; b.Prev = a; b.Next = a; a.Prev = b;   // a cycle of its own
        a.Owner = q; b.Owner = q;                          // referring to the queue
        q.Head = a; q.Count++;                             // and linked into it
        q.Head = null; q.Count--;                          // then unlinked: garbage
    }

    static void Main()
    {
        for (int i = 0; i < 200; i++) Round(i);
        GC.Collect(); GC.WaitForPendingFinalizers();
        Console.WriteLine(Reg.All[0].Count + Reg.All[1].Count);
        Console.WriteLine(Item.Fin);
    }
}
