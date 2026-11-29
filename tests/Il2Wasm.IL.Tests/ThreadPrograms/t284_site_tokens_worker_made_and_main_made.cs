// S3 round 3 (6.3): objects of one type made on the main thread and on a worker. The worker makes one Entity and leaves it in a
// static for the main thread; the main thread makes two of its own, one of them reachable only through a field of another of
// its own objects. By site only the worker's entity is shared (by type, all three).
// escape: shared Entity
// tokens: Entity 1/3
using System;
using System.Threading;

sealed class Entity
{
    public int Id;
    public Entity? Child;
}

static class Program
{
    static Entity? s_out;

    static void Main()
    {
        var a = new Entity { Id = 1 };
        a.Child = new Entity { Id = 2 };
        var t = new Thread(() => { s_out = new Entity { Id = 30 }; });
        t.Start();
        t.Join();
        long sum = 0;
        for (int i = 0; i < 1000; i++) { a.Id += a.Child.Id; sum += a.Id; }
        Console.WriteLine(s_out!.Id + " " + sum);
    }
}
