// Pass-through results (Memory/TypeSets.cs, PassThrough): a call to a method that returns one of its parameters as it came
// in gives what this call passes for them, not what every caller passes. Pick returns either parameter, so what it gives
// here is a Leaf or the Box itself; stored into the box's Item, it makes Box hold a Box: Box stays cycle-capable and the
// self-loop is collected.
// IL2NATIVE_PASS_THROUGH_BREAK=1 (the rule broken: only the first returnable parameter seen) gives Item the set {Leaf}:
// Box is proved acyclic, the self-loop is never collected, and the exit check finds objects that no static reaches.
using System;
using System.Runtime.CompilerServices;

sealed class Leaf { public string Name = "leaf"; }
sealed class Box { public object? Item; public string Name; public Box(string n) => Name = n; }

static class P
{
    [MethodImpl(MethodImplOptions.NoInlining)]
    static object Pick(object first, object second, bool takeFirst)
    {
        // (a branch with a call on one side: no select, the returns stay two)
        if (takeFirst) { Console.Write("first: "); return first; }
        return second;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static void Fill(Box b, bool leaf) => b.Item = Pick(new Leaf(), b, leaf);

    [MethodImpl(MethodImplOptions.NoInlining)]
    static string Loop(string name, bool leaf)
    {
        var b = new Box(name);
        Fill(b, leaf);
        return b.Item is Box x ? x.Name : ((Leaf)b.Item!).Name;
    }

    static void Main(string[] args)
    {
        for (int i = 0; i < 4; i++) Console.WriteLine(Loop("box" + i, (i + args.Length) % 2 == 0));
        GC.Collect();
        Console.WriteLine("done");
    }
}
