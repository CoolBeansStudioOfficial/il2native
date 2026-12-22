// live: 0
// A string has no reference fields, but a literal can be the key of a
// dependent-handle edge. Fresh-below reasoning must not treat that edge as
// absent just because a constructor is passed an interned string.
using System;
using System.Runtime.CompilerServices;

sealed class Link
{
    public Link? Next;
    public object? Tag;

    public Link(Link? next, object? tag)
    {
        Next = next;
        Tag = tag;
    }
}

static class Program
{
    static readonly ConditionalWeakTable<object, Link> Table = new();

    static void Main()
    {
        var root = new Link(null, null);
        Table.Add("held-key", root);
        root.Next = new Link(null, "held-key");

        Console.WriteLine(Table.TryGetValue(root.Next.Tag!, out var holder) &&
            ReferenceEquals(root, holder));
        Console.WriteLine(Table.Remove("held-key"));
        Console.WriteLine(!Table.TryGetValue(root.Next.Tag!, out _));
        Console.WriteLine(root.Next.Tag);
    }
}
