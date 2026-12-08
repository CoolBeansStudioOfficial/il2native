// live: 1
// (what its statics and its lambdas' cache keep: the rest is freed)
// The same parent-linked chains, but the main thread leaves one in a static for the worker to walk and cut
// (the worker's last reference to its nodes goes there). Objects of the type may be reached by two threads: the groups keep
// their locks (their stripe is a real one; IL2NATIVE_NO_LOCAL_GROUPS=1 makes every program like this one).
// escape: shared Node
// groups: shared Node
// IL2NATIVE_LOOPFREE_COUNTS_BREAK=1 (every count taken as loop-free, the members' too) breaks their count words.
// IL2NATIVE_LOCAL_GROUPS_BREAK=1 (every component taken as local, this shared one too) takes no lock for its groups.
using System;
using System.Threading;

sealed class Node
{
    public Node? Parent;
    public Node? Child;
    public int V;
}

static class Program
{
    static Node? s_chain;
    static long s_walked;

    static Node Build(int seed, int length)
    {
        var root = new Node { V = seed };
        var cur = root;
        for (int i = 0; i < length; i++)
        {
            var n = new Node { V = i + seed, Parent = cur };
            cur.Child = n;
            cur = n;
        }
        return cur;
    }

    static void Main()
    {
        s_chain = Build(5, 200);
        var t = new Thread(() =>
        {
            long sum = 0;
            for (var p = s_chain; p != null; p = p.Parent) sum += p.V;
            s_chain = null;
            s_walked = sum;
        });
        t.Start();
        t.Join();
        var own = Build(1, 150);
        long mine = 0;
        for (var p = own; p != null; p = p.Parent) mine += p.V;
        Console.WriteLine(s_walked + " " + mine + " " + (s_chain == null));
    }
}
