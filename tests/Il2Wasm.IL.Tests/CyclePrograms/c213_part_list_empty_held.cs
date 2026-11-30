// live: 0
// A list of parts held from outside while it is empty (MEMORY-IR 5.2): it holds no owner, so when its owner is let go the
// list lives on as a plain counted object and goes exactly when its holder does (weak references say when: nothing early,
// nothing late). The same list given elements while held holds the owner from the first one to the last, whichever way the
// elements go.
using System;
using System.Collections.Generic;

sealed class Node
{
    public Node? Parent;
    public List<Node> Kids = new();
    public string Name;
    public Node(string name) { Name = name; }
}

static class Program
{
    static void Collect() { for (int i = 0; i < 3; i++) { GC.Collect(); GC.WaitForPendingFinalizers(); } }

    static string Alive<T>(WeakReference<T> w) where T : class => w.TryGetTarget(out _) ? "alive" : "gone";

    static void Say(string what, params object[] ws)
    {
        Collect();
        Console.WriteLine(what + ": " + string.Join(" ", ws));
    }

    // held empty, the owner goes, the holder lets go
    static void EmptyOwnerGoes()
    {
        var root = new Node("r");
        var wRoot = new WeakReference<Node>(root);
        var wList = new WeakReference<List<Node>>(root.Kids);
        var l = root.Kids;
        root = null;
        Collect();
        Console.WriteLine("EmptyOwnerGoes held: owner " + Alive(wRoot) + " list " + Alive(wList) + " count " + l.Count);
        l = null;
        Collect();
        Console.WriteLine("EmptyOwnerGoes dropped: owner " + Alive(wRoot) + " list " + Alive(wList));
    }

    // held empty, given an element while held, the owner let go, the element read, the holder let go
    static void ElementWhileHeld()
    {
        var root = new Node("r");
        var wRoot = new WeakReference<Node>(root);
        var l = root.Kids;
        var e = new Node("e") { Parent = root };
        var wE = new WeakReference<Node>(e);
        root.Kids.Add(e);
        e = null;
        root = null;
        Collect();
        Console.WriteLine("ElementWhileHeld held: owner " + Alive(wRoot) + " element " + Alive(wE) + " " + l.Count + " " + l[0].Parent!.Name);
        l = null;
        Collect();
        Console.WriteLine("ElementWhileHeld dropped: owner " + Alive(wRoot) + " element " + Alive(wE));
    }

    // held with elements, they all go while held (the owner can go at once), the holder lets go
    static void ElementsGoWhileHeld()
    {
        var root = new Node("r");
        var wRoot = new WeakReference<Node>(root);
        for (int i = 0; i < 3; i++) root.Kids.Add(new Node("k" + i) { Parent = root });
        var l = root.Kids;
        root.Kids.RemoveAt(0);
        root.Kids.Clear();
        root = null;
        Collect();
        Console.WriteLine("ElementsGoWhileHeld held: owner " + Alive(wRoot) + " count " + l.Count);
        l = null;
        Collect();
        Console.WriteLine("ElementsGoWhileHeld dropped: owner " + Alive(wRoot));
    }

    // two holders of one list, one after the other
    static void TwoHolders()
    {
        var root = new Node("r");
        var wRoot = new WeakReference<Node>(root);
        root.Kids.Add(new Node("a") { Parent = root });
        var l1 = root.Kids;
        var l2 = root.Kids;
        root = null;
        Collect();
        Console.WriteLine("TwoHolders both: owner " + Alive(wRoot));
        l1 = null;
        Collect();
        Console.WriteLine("TwoHolders one: owner " + Alive(wRoot) + " " + l2[0].Parent!.Name);
        l2 = null;
        Collect();
        Console.WriteLine("TwoHolders none: owner " + Alive(wRoot));
    }

    static void Main()
    {
        EmptyOwnerGoes(); ElementWhileHeld(); ElementsGoWhileHeld(); TwoHolders();
    }
}
