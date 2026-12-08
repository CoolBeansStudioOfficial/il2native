// A reference read out of a field of a struct variable whose address only its own methods get (Memory/Borrows.cs, the
// struct-field borrow: the variable holds the count) is a borrow until the variable or the field is written: a method of
// the struct that replaces the field, and a direct store to the field, each free the old object while the value read
// before is still used (it must have kept its count). Junk of the same size is made after each replace, so a freed
// object's memory is reused. IL2NATIVE_NO_STRUCT_FIELD_BORROWS=1: counted, as before.
// IL2NATIVE_STRUCT_FIELD_BORROWS_BREAK=1 (such a borrow names no key, so no write ends it) reads the freed objects.
using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;

sealed class Node { public long V; public string Tag; public Node(long v) { V = v; Tag = "n" + v; } }

struct Cur
{
    public Node N;
    public int Turns;
    // (read through the getter, as an enumerator's Current is: inlined, a field load of the variable's address)
    public Node Current => N;
    [MethodImpl(MethodImplOptions.NoInlining)] public void Set(Node n) { N = n; Turns++; }
}

static class Program
{
    static readonly List<Node> s_junk = new();
    [MethodImpl(MethodImplOptions.NoInlining)] static void Junk(int k) { for (int i = 0; i < 8; i++) s_junk.Add(new Node(-1000 - k * 10 - i)); }

    static int Main()
    {
        var c = new Cur();
        c.Set(new Node(1));
        var a = c.Current;
        c.Set(new Node(2));
        Junk(1);
        Console.WriteLine($"set {a.V} {a.Tag} {c.N.V} {c.Turns}");
        var b = c.Current;
        c.N = new Node(3);
        Junk(2);
        Console.WriteLine($"store {b.V} {b.Tag} {c.N.V}");
        long sum = 0;
        for (int i = 0; i < 5; i++)
        {
            var x = c.Current;
            c.Set(new Node(10 + i));
            Junk(3 + i);
            sum += x.V * 7 + x.Tag.Length;
        }
        Console.WriteLine($"loop {sum} {c.N.Tag} {c.Turns}");
        s_junk.Clear();
        return 0;
    }
}
