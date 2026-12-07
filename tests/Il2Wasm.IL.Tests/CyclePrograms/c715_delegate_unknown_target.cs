// live: 0
// A delegate whose target the type sets cannot pin down (docs/design/SHIFT-5.md 2.2a: D's own id, "any target") in one slot with
// delegates whose targets are known: an Action made over an object that came through an object-typed array of many types
// (IHandler implementations picked at run time), next to Actions over a known Owner. The slot then holds D's own id, and every
// target is reachable through it, so the cycles through either kind are still found: everything is freed each round.
using System;
using System.Collections.Generic;

class Tracked
{
    public static int Live;
    public Tracked() { Live++; }
    ~Tracked() { Live--; }
}

interface IHandler { void Handle(); }
sealed class H0 : Tracked, IHandler { public Holder? Back; public int N; public void Handle() => N++; }
sealed class H1 : Tracked, IHandler { public Holder? Back; public int N; public void Handle() => N += 2; }
sealed class H2 : Tracked, IHandler { public Holder? Back; public int N; public void Handle() => N += 3; }
sealed class Owner : Tracked { public Holder? Back; public int N; public void Act() => N += 10; }

sealed class Holder : Tracked { public readonly List<Action> Actions = new(); }

static class Program
{
    static object Make(int i, Holder h) => (i % 4) switch
    {
        0 => new H0 { Back = h }, 1 => new H1 { Back = h }, 2 => new H2 { Back = h }, _ => new Owner { Back = h },
    };

    static void Main()
    {
        long total = 0;
        for (int r = 0; r < 30; r++)
        {
            var holders = new List<Holder>();
            for (int k = 0; k < 6; k++)
            {
                var h = new Holder();
                var objs = new object[8];
                for (int i = 0; i < objs.Length; i++) objs[i] = Make(i + k + r, h);
                foreach (var o in objs)
                {
                    if (o is IHandler ih) h.Actions.Add(ih.Handle);
                    else h.Actions.Add(((Owner)o).Act);
                }
                holders.Add(h);
            }
            foreach (var h in holders) foreach (var a in h.Actions) { a(); total++; }
            if (r % 10 == 9)
            {
                holders.Clear();
                for (int i = 0; i < 3; i++) { GC.Collect(); GC.WaitForPendingFinalizers(); }
                Console.WriteLine(r + ": " + Tracked.Live + " live");
            }
        }
        Console.WriteLine(total);
    }
}
