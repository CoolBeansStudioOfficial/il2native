// live: 2
// (what its statics and its lambdas' cache keep: the rest is freed)
// S3 round 3 (6.3): objects of one type made on the main thread and on a worker. The worker makes one Entity and leaves it in a
// static for the main thread; the main thread makes two of its own, which no thread but it reaches. By site only the worker's
// entity is shared (by type, all three). (What an object's field holds is told apart by field, not by object: an entity with a
// Child that the main thread set would share that child with the worker's entity, Child being one key for every Entity.)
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
        var b = new Entity { Id = 2 };
        var t = new Thread(() => { s_out = new Entity { Id = 30 }; });
        t.Start();
        t.Join();
        long sum = 0;
        for (int i = 0; i < 1000; i++) { a.Id += b.Id; sum += a.Id; }
        Console.WriteLine(s_out!.Id + " " + sum);
    }
}
