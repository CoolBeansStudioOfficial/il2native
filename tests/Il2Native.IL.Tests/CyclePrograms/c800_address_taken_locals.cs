// Frame variables whose address is taken, read through the address (TypeSets' per-local keys, on by default;
// IL2NATIVE_LOCAL_KEYS=0 turns them off): what a read sees must be every value the variable may hold, or a type test
// on it folds the wrong way and a virtual call misses its target. A local stored directly, then read by a callee
// through `ref`; a parameter whose address is passed; a local written by a callee through `out`, then read here;
// a local handed to a QCall-shaped runtime method (Type.GetType's result through ObjectHandleOnStack); an inline
// array (a collection expression's span) over locals; a local whose address goes through a ref local and a ref
// return. Each part's objects are counted at the end.
// live: 0
using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;

class Node { public int V; public Node(int v) { V = v; } public virtual string Say() => "node" + V; }
sealed class Leaf : Node { public Leaf(int v) : base(v) { } public override string Say() => "leaf" + V; }
sealed class Box { public object? Held; public override string ToString() => "box(" + Held + ")"; }

static class P
{
    [MethodImpl(MethodImplOptions.NoInlining)]
    static string Kind(ref object o) => o is Leaf l ? "leaf " + l.V : o is Node n ? "node " + n.V : o is Box b ? b.ToString() : o is string s ? "string " + s : "other " + o.GetType().Name;
    [MethodImpl(MethodImplOptions.NoInlining)] static string SayRef(ref Node n) => n.Say();
    [MethodImpl(MethodImplOptions.NoInlining)] static string Param(object p) => Kind(ref p);
    [MethodImpl(MethodImplOptions.NoInlining)] static string ParamNode(Node p) { string a = SayRef(ref p); p = new Leaf(p.V + 1); return a + "," + SayRef(ref p); }
    [MethodImpl(MethodImplOptions.NoInlining)] static void Make(int i, out object o) => o = i switch { 0 => new Leaf(i), 1 => new Node(i), 2 => new Box { Held = new Leaf(7) }, _ => "s" + i };
    [MethodImpl(MethodImplOptions.NoInlining)] static bool TryMake(int i, out Node? n) { n = i % 2 == 0 ? new Leaf(i) : null; return n != null; }
    [MethodImpl(MethodImplOptions.NoInlining)] static ref object Pick(ref object a, ref object b, bool first) => ref first ? ref a : ref b;
    [MethodImpl(MethodImplOptions.NoInlining)] static string Span(ReadOnlySpan<object> s) { var r = ""; foreach (var o in s) { object x = o; r += Kind(ref x) + ";"; } return r; }

    static void Main()
    {
        for (int i = 0; i < 4; i++)
        {
            object x = i % 2 == 0 ? new Leaf(i) : new Box { Held = i };
            Console.WriteLine("direct " + Kind(ref x));
            Node n = i < 2 ? new Leaf(i) : new Node(i);
            Console.WriteLine("node " + SayRef(ref n));
            Console.WriteLine("param " + Param(i == 3 ? "p" : new Node(i)) + " " + ParamNode(new Node(i)));
            Make(i, out var made);
            Console.WriteLine("out " + Kind(ref made) + " " + made.GetType().Name);
            if (TryMake(i, out var tm)) Console.WriteLine("try " + tm!.Say());
            object a = new Leaf(10 + i), b = new Box { Held = "b" };
            ref object r = ref Pick(ref a, ref b, i % 2 == 0);
            Console.WriteLine("pick " + Kind(ref r));
            r = new Node(20 + i);
            Console.WriteLine("after " + Kind(ref a) + " " + Kind(ref b));
            Console.WriteLine("span " + Span([new Leaf(30 + i), new Box { Held = i }, "t" + i]));
        }
        var t = Type.GetType("System.String");
        object to = t!;
        Console.WriteLine("type " + (to is Type tt ? tt.Name : "not a type"));
        Console.WriteLine("type " + Kind(ref to).Split(' ')[0]);
    }
}
