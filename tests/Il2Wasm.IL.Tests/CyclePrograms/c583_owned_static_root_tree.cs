// live: 0
// A tree under a static root (the Owned store's detached-root case, docs/design/SHIFT-2.md 2.5): a scene held by a
// static, whose nodes keep children in arrays and a List; new nodes and detached subtrees stored into containers read
// from the static, nodes swapped between two slots by takes, a builder's result stored at once, and a subtree dropped.
// Then a store of the root into a node of its own tree (a cycle through the static's object), freed when the static
// lets go. Every node is freed (the heap check); the output is .NET's.
using System;
using System.Collections.Generic;

sealed class S
{
    public S?[] Slots = new S?[3];
    public List<S> More = new();
    public int Id;
}

static class Program
{
    static int s_ids;
    static S? s_scene;

    static S Make(int d) { var n = new S { Id = s_ids++ }; if (d > 0) for (int i = 0; i < 3; i++) n.Slots[i] = Make(d - 1); return n; }
    static long Sum(S? n, int budget)
    {
        if (n == null || budget < 0) return 0;
        long s = n.Id;
        foreach (var k in n.Slots) s = s * 3 + Sum(k, budget - 1);
        foreach (var k in n.More) s = s * 5 + Sum(k, budget - 1);
        return s & 0xFFFFFFFFF;
    }

    static void Main()
    {
        long sum = 0;
        for (int round = 0; round < 5; round++)
        {
            s_scene = Make(3);
            s_scene.Slots[0]!.Slots[1] = Make(1);                // a builder's result
            var a = s_scene.Slots[1]!.Slots[0]!;                  // swap two subtrees by takes
            s_scene.Slots[1]!.Slots[0] = null;
            var b = s_scene.Slots[2]!.Slots[2]!;
            s_scene.Slots[2]!.Slots[2] = a;
            s_scene.Slots[1]!.Slots[0] = b;
            var n = new S { Id = -round };
            n.More.Add(Make(1));
            s_scene.Slots[0]!.More.Add(n);                        // a new node with children
            s_scene.Slots[2]!.Slots[0] = null;                    // a subtree dropped
            sum += Sum(s_scene, 6);
            if (round == 2)
            {
                s_scene.Slots[1]!.Slots[1]!.More.Add(s_scene);    // the root below itself
                sum += Sum(s_scene, 6);
            }
        }
        s_scene = null;
        Console.WriteLine(sum);
    }
}
