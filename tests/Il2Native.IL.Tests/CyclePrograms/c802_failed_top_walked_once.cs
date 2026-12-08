// live: 2003
// drop-walked-max: 20000
// A ring of 2,000 cells under one top (Root, which each cell refers back to), kept alive by one reference from another
// structure into a cell: the check at the drop of the top fails, by a reference from outside what it owns. Then 4,000
// times a cell's spare slot gets a new cell and its old one dies, inside the top's tree, with a reference to a cell of
// the ring. Each of those destructions queued the top again (76518ef1, DyingNote), and the queue walked the whole ring
// each time: 4,000 walks of 2,000 cells, 8 million members, and the self-hosted compiler's hello never ended, its whole
// live state walked at every ordinary release. A top whose check failed is walked again
// only once its number has changed (Runtime.cs, NoteChecked): here the number never changes, so it's walked once.
// IL2NATIVE_RECHECK_GATE_BREAK=1 (the mark not read) walks it at every queueing: past drop-walked-max.
using System;

class N { public N Next; public N Other; public Root Owner; public int V; }
class Root { public N[] Items; }

static class P
{
    static N Keep;

    static Root Make(int s)
    {
        var r = new Root { Items = new N[s] };
        for (int i = 0; i < s; i++) r.Items[i] = new N { V = i, Owner = r };
        for (int i = 0; i < s; i++) r.Items[i].Next = r.Items[(i + 1) % s];
        return r;
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    static void Setup(int s)
    {
        var r = Make(s);
        Keep = new N { V = -1 };
        Keep.Other = r.Items[5];
    }

    static void Main()
    {
        Setup(2000);
        long sum = 0;
        for (int i = 0; i < 4000; i++)
        {
            var m = Keep.Other;
            m.Other = new N { V = i, Next = m.Next.Next };
            sum += m.Other.V + m.Other.Next.V;
        }
        Console.WriteLine(sum);
        int n = 0;
        for (var c = Keep.Other.Next; c != Keep.Other; c = c.Next) n++;
        Console.WriteLine(n + 1);
    }
}
