// Array.GetValue / SetValue / Array.Copy between a struct array and an object array when the struct holds references, and over
// Nullable elements (NetWasm's ArrayCopyBoxing, ArrayElementAccess and NullableArrayReadback cases): the box owns the references
// it was made from, the element owns what was stored, and nothing is freed early or kept for ever.
using System;

public sealed class Tag { public string Name; public Tag(string n) { Name = n; } }
public struct Slot { public int N; public Tag Tag; public string Text; }
public struct Pair { public Tag A; public Tag B; }

static class Program
{
    static void Main()
    {
        var slots = new Slot[3];
        slots[1] = new Slot { N = 7, Tag = new Tag("one"), Text = "t" + 1 };
        object boxed = slots.GetValue(1)!;
        slots[1] = default;
        var back = (Slot)boxed;
        Console.WriteLine($"{back.N} {back.Tag.Name} {back.Text}");
        slots.SetValue(new Slot { N = 9, Tag = new Tag("nine"), Text = "t" + 9 }, 2);
        Console.WriteLine($"{slots[2].N} {slots[2].Tag.Name} {slots[2].Text}");
        slots.SetValue(boxed, 0);
        slots.SetValue(null, 2);
        Console.WriteLine($"{slots[0].Tag.Name} {slots[2].Tag == null}");
        // the element is replaced by itself and by another: nothing it held is freed under it
        slots.SetValue(slots.GetValue(0), 0);
        slots.SetValue(new Slot { N = 1, Tag = new Tag("again") }, 0);
        Console.WriteLine($"{slots[0].Tag.Name}");
        var objects = new object[3];
        Array.Copy(slots, objects, 3);
        Console.WriteLine(((Slot)objects[0]).Tag.Name + " " + ((Slot)objects[1]).N);
        var pairs = new Pair[2];
        pairs[0] = new Pair { A = new Tag("a"), B = new Tag("b") };
        var po = new object[] { pairs[0], new Pair() };
        Array.Copy(po, pairs, 2);
        Console.WriteLine(pairs[0].A.Name + pairs[0].B.Name + (pairs[1].A == null));
        // nullables
        var ints = new int?[] { 1, null, 3 };
        object? n0 = ints.GetValue(0), n1 = ints.GetValue(1);
        Console.WriteLine($"{n0} {n1 == null} {n0!.GetType().Name}");
        ints.SetValue(null, 0);
        ints.SetValue(42, 1);
        Console.WriteLine($"{ints[0].HasValue} {ints[1]}");
        var ns = new Slot?[2];
        ns.SetValue(new Slot { N = 5, Tag = new Tag("n") }, 1);
        var got = (Slot)ns.GetValue(1)!;
        Console.WriteLine($"{ns.GetValue(0) == null} {got.N} {got.Tag.Name} {ns[1]!.Value.Tag.Name}");
        ns.SetValue(null, 1);
        Console.WriteLine(ns[1].HasValue);
        var oo = new object?[2];
        Array.Copy(ints, oo, 2);
        Console.WriteLine((oo[0] == null) + " " + oo[1]);
    }
}
