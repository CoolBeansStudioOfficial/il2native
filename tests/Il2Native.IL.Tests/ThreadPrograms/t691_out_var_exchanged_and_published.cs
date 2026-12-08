// An `out var` local whose address goes to Interlocked.Exchange (and CompareExchange): the local's address reaches a
// method the type sets may not follow, so its key escapes (TypeSets' per-local keys) and its reads must still see every
// value written through it. The values that come out, the old one Exchange returns and the new one left in the local,
// are published to the main thread through a shared List; their types are shared. The main thread's own `out var`
// object, exchanged the same way but never handed over, stays local.
// escape: shared Made, Swapped, Third
// escape: local MineMade, MineSwapped
using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Threading;

class Made { public int V; public Made(int v) { V = v; } public override string ToString() => "Made" + V; }
class Swapped { public int V; public Swapped(int v) { V = v; } public override string ToString() => "Swapped" + V; }
class Third { public override string ToString() => "Third"; }
class MineMade { public int V; public MineMade(int v) { V = v; } }
class MineSwapped { public int V; public MineSwapped(int v) { V = v; } }
struct Slot { public int Op; public object? Ref; }

static class P
{
    [MethodImpl(MethodImplOptions.NoInlining)] static bool TryMake(int i, out object o) { o = new Made(i); return true; }
    [MethodImpl(MethodImplOptions.NoInlining)] static void MakeMine(int i, out object o) => o = new MineMade(i);

    static void Work(List<Slot> outList)
    {
        for (int i = 0; i < 4; i++)
        {
            if (!TryMake(i, out var o)) continue;
            object old = Interlocked.Exchange(ref o, new Swapped(i));
            outList.Add(new Slot { Op = i, Ref = old });
            outList.Add(new Slot { Op = 10 + i, Ref = o });
            // (CompareExchange: replaces o only when it still holds what Exchange left)
            object seen = Interlocked.CompareExchange(ref o, i % 2 == 0 ? new Third() : o, o);
            outList.Add(new Slot { Op = 20 + i, Ref = o });
            outList.Add(new Slot { Op = 30 + i, Ref = seen });
        }
    }

    static void Main()
    {
        var list = new List<Slot>();
        var t = new Thread(() => Work(list));
        t.Start();
        int sum = 0;
        for (int i = 0; i < 4; i++)
        {
            MakeMine(i, out var m);
            object prev = Interlocked.Exchange(ref m, new MineSwapped(100 + i));
            sum += ((MineMade)prev).V + ((MineSwapped)m).V;
        }
        t.Join();
        foreach (var s in list) Console.WriteLine(s.Op + " " + s.Ref + " " + s.Ref?.GetType().Name);
        Console.WriteLine("mine " + sum);
    }
}
