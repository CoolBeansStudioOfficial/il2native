// Type sets seeded with what static constructors run at compile time left (Memory/TypeSets.cs, InitOf from
// IReachHost.PreinitHolds): a static readonly field preinitialized to an object, and an array of them, are data with no
// store in the IR, so their keys hold the types of those objects. A virtual call on one then has its targets, whose effects
// count: Replace.Run lets go of the box's item, so `held`, read before the call, must be counted across it.
// IL2NATIVE_PREINIT_SEEDS_BREAK=1 (the rule broken: the keys start empty, as before the fix) gives the call no target,
// taken to write nothing: `held` stays a borrow, its object is freed by the call and the next `new Item` takes its block,
// and the program prints 999 for the item it held.
using System;
using System.Runtime.CompilerServices;

abstract class Op { public abstract void Run(Box b); }
sealed class Replace : Op { public override void Run(Box b) { b.Item = new Item(b.Item.Value + 100); } }
sealed class Keep : Op { public override void Run(Box b) { b.Count++; } }
sealed class Box { public Item Item = new Item(1); public int Count; }
sealed class Item { public int Value; public Item(int v) => Value = v; }

static class P
{
    static readonly Op s_op = new Replace();
    static readonly Op[] s_ops = { new Keep(), new Replace() };

    [MethodImpl(MethodImplOptions.NoInlining)]
    static int Use(Op op, Box box)
    {
        var held = box.Item;
        op.Run(box);
        var filler = new Item(999);
        return held.Value * 10000 + box.Item.Value * 10 + (filler.Value == 999 ? 1 : 0);
    }

    static void Main()
    {
        Console.WriteLine(Use(s_op, new Box()));
        for (int i = 0; i < s_ops.Length; i++) Console.WriteLine(Use(s_ops[i], new Box()));
        var box = new Box();
        var h = box.Item;
        s_op.Run(box);
        var f = new Item(999);
        Console.WriteLine(h.Value + " " + box.Item.Value + " " + f.Value);
    }
}
