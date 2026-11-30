// live: 0
// A list held by a static and reversed in place where the walk's next node (`var next = n.Next`) is borrowed: the store
// `n.Next = prev` displaces the old value, which is that borrowed node; its count (held only by the field) went at the store
// and the node was freed while the walk went on (use of a freed node, "table index is out of bounds" in a delegate invoke
// two calls later). The self-store rule (Borrows.StoresOwnSlot) took the store of `prev`, a member of the walk's phi group,
// for the borrowed value put back into its own slot; only a value read from the very slot stored to is that.
using System;

sealed class ListNode { public ListNode? Next; public string Name = ""; public int Value; }

static class Program
{
    static ListNode? s_head;

    static long Build(int n)
    {
        ListNode? head = null;
        for (int i = 0; i < n; i++) head = new ListNode { Next = head, Name = "n" + (i % 7), Value = i };
        s_head = head;
        return n;
    }

    static long Reverse()
    {
        long sum = 0;
        ListNode? prev = null;
        for (var n = s_head; n != null;) { var next = n.Next; n.Next = prev; prev = n; n = next; }
        for (var n = prev; n != null; n = n.Next) sum = sum * 31 + n.Value;
        s_head = prev;
        return sum;
    }

    static long Drop() { s_head = null; return 0; }

    static void Phase(Func<long> f, ref long total) { total = total * 7 + f(); }

    static void Main()
    {
        long total = 0;
        foreach (int size in new[] { 1, 2, 3, 10, 1000 })
            for (int rep = 0; rep < 3; rep++)
            {
                Phase(() => Build(size), ref total);
                Phase(Reverse, ref total);
                Phase(Reverse, ref total);
                Phase(Drop, ref total);
            }
        Console.WriteLine(total);
        Build(5);
        Console.WriteLine(Reverse() + " " + Reverse());
        Drop();
        // the same through a field of a holder, a node taken out and put back
        var holder = new Holder();
        for (int i = 0; i < 6; i++) holder.Head = new ListNode { Next = holder.Head, Value = i };
        for (int k = 0; k < 3; k++) holder.Flip();
        Console.WriteLine(holder.Sum());
        holder.Head = null;
    }

    sealed class Holder
    {
        public ListNode? Head;
        public void Flip()
        {
            ListNode? prev = null;
            for (var n = Head; n != null;) { var next = n.Next; n.Next = prev; prev = n; n = next; }
            Head = prev;
        }
        public long Sum() { long s = 0; for (var n = Head; n != null; n = n.Next) s = s * 31 + n.Value; return s; }
    }
}
