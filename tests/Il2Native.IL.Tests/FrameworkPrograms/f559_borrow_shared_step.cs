// Shift 2 piece 2 (SHIFT-2.md 2.2, 2.3): a step whose key is Shared ends the suffix test. One node is in two lists at once
// (its element key is then Shared), so a borrow of `xs[i].Name` must flip at a store to `ys[j].Name` when the two elements
// are the same node, and a borrow of `xs[i]` itself at a store to `ys[j]` only when the arrays alias. A node reachable from
// two parents (`p.Left` and `q.Right` hold one node) shares the field key too. IL2NATIVE_PATH_ALIAS_BREAK=1: reused memory.
using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;

sealed class Name { public string S; public Name(string s) { S = s; } }
sealed class Node { public Name Name; public Node Left, Right; public Node(string s) { Name = new Name(s); } }

static class Program
{
    static List<Name> s_churn = new();
    static void Churn(string k) { s_churn.Clear(); for (int i = 0; i < 32; i++) s_churn.Add(new Name(k + i)); }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static string Lists(List<Node> xs, List<Node> ys, int i, int j)
    {
        var t = xs[i].Name;
        ys[j].Name = new Name("new" + j);
        Churn("c");
        return t.S;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static string Arrays(Node[] xs, Node[] ys, int i, int j)
    {
        var t = xs[i].Name;
        ys[j].Name = new Name("arr" + j);
        Churn("d");
        return t.S;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static string Parents(Node p, Node q)
    {
        var t = p.Left.Name;
        q.Right.Name = new Name("right");
        Churn("e");
        return t.S;
    }

    static int Main()
    {
        var shared = new Node("shared");
        var xs = new List<Node> { new Node("x0"), shared };
        var ys = new List<Node> { shared, new Node("y1") };
        Console.WriteLine(Lists(xs, ys, 1, 0) + " " + shared.Name.S);
        Console.WriteLine(Lists(xs, ys, 0, 1) + " " + xs[0].Name.S);
        var arr = new[] { new Node("a0"), new Node("a1") };
        Console.WriteLine(Arrays(arr, arr, 1, 1) + " " + arr[1].Name.S);
        Console.WriteLine(Arrays(arr, new[] { arr[0] }, 0, 0) + " " + arr[0].Name.S);
        var kid = new Node("kid");
        var p = new Node("p") { Left = kid }; var q = new Node("q") { Right = kid };
        Console.WriteLine(Parents(p, q) + " " + kid.Name.S + " " + s_churn.Count);
        return 0;
    }
}
