// live: 0
// Delegates over virtual methods (ldvirtftn: the target's exact types give the pseudo-types, docs/design/SHIFT-5.md 2.2a): a
// Scheduler holds Func<int, int> over Shape subclasses picked at run time, each pointing at the scheduler's current batch (a cycle
// through the batch's list of delegates); a long-lived Clock makes a Func<int, int> over its own virtual method. The batches are
// freed each round; the dispatch goes to the override, as in .NET.
using System;
using System.Collections.Generic;

class Tracked
{
    public static int Live;
    public Tracked() { Live++; }
    ~Tracked() { Live--; }
}

abstract class Shape : Tracked { public Batch? In; public abstract int Area(int s); }
sealed class Square : Shape { public override int Area(int s) => s * s; }
sealed class Tri : Shape { public override int Area(int s) => s * s / 2; }
class Circle : Shape { public override int Area(int s) => 3 * s * s; }
sealed class Ring : Circle { public override int Area(int s) => base.Area(s) - 1; }

class Clock { public int T; public virtual int Step(int x) => T += x; }
sealed class FastClock : Clock { public override int Step(int x) => T += 2 * x; }

sealed class Batch : Tracked { public readonly List<Func<int, int>> Work = new(); }

static class Program
{
    static Shape Make(int i) => (i % 4) switch { 0 => new Square(), 1 => new Tri(), 2 => new Circle(), _ => new Ring() };

    static void Main()
    {
        Clock clock = new FastClock();
        Func<int, int> tick = clock.Step;
        long total = 0;
        for (int r = 0; r < 30; r++)
        {
            var batches = new List<Batch>();
            for (int b = 0; b < 5; b++)
            {
                var batch = new Batch();
                for (int i = 0; i < 6; i++) { Shape s = Make(i + b + r); s.In = batch; batch.Work.Add(s.Area); }
                batches.Add(batch);
            }
            foreach (var batch in batches) foreach (var w in batch.Work) total += w(r % 7 + 1) + tick(1);
            if (r % 10 == 9)
            {
                batches.Clear();
                for (int i = 0; i < 3; i++) { GC.Collect(); GC.WaitForPendingFinalizers(); }
                Console.WriteLine(r + ": " + Tracked.Live + " live");
            }
        }
        Console.WriteLine(total + " " + clock.T);
    }
}
