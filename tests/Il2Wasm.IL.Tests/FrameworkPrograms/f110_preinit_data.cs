// Static constructors the compiler runs at compile time (docs/PREINIT.md): the statics are data in the module, with no
// run-time constructor. What the program sees must be what .NET shows: values, object identity, strings, arrays that code
// changes afterwards, virtual calls on the objects, structs, generic statics, and a type that is used before and after.
using System;

interface IShape { int Area(); }
abstract class Base { public abstract string Name(); public virtual int Weight() => 1; }
sealed class Derived : Base { public int W = 7; public override string Name() => "derived"; public override int Weight() => W * 2; }
sealed class Square : IShape { public int S; public Square(int s) { S = s; } public int Area() => S * S; }

class Node
{
    public int V; public Node Next; public string Label;
    public Node(int v, Node next, string label) { V = v; Next = next; Label = label; }
}

class Animal { public int Legs = 4; public string Name = "animal"; }
class Dog : Animal { public string Sound = "woof"; public long Age = 7; public Dog() { Name = "dog"; Legs++; } }

struct Pair { public int X; public string S; public long L; }

static class Plain
{
    public static readonly int[] Table = { 1, 2, 3, 5, 8 };
    public static readonly long Big = 1L << 40;
    public static readonly double Pi = 3.5;
    public static readonly char[] Chars = new char[] { 'a', 'b', 'c' };
    public static readonly string Lit = "literal";
    public static readonly string Made = string.Concat("ma", "de");
    public static int Counter = 41;

    public static readonly Base B = new Derived();
    public static readonly IShape Shape = new Square(6);
    public static Pair Origin = new Pair { X = 3, S = "origin", L = -5 };
    public static readonly object Boxed = 12345;
    public static readonly byte[] Bytes = { 255, 0, 128, 7 };
    public static readonly short Small = -3;
    public static readonly bool Flag = true;
    public static readonly string Empty = string.Empty;
    public static readonly Animal Pet = new Dog();
    public static readonly System.Collections.Generic.List<int> Grown = new System.Collections.Generic.List<int> { 1, 2, 3, 4, 5, 6, 7 };
    public static readonly string Joined = string.Empty + "x" + string.Empty;
}

// a class that points to its own kind is cycle-capable (docs/MEMORY-IR.md 5.1): its statics stay lazy
static class Chain
{
    public static readonly Node Head = new Node(1, new Node(2, null, "second"), "first");
}

static class Gen<T>
{
    public static readonly T[] Empty = new T[0];
    public static readonly int Id = typeof(T) == typeof(int) ? 1 : 2;
}

static class Ordered
{
    public static readonly int Value;
    static Ordered() { Value = Plain.Table[2] * 10; }
}

static class Reader
{
    // reads another type's readonly statics while it initializes
    public static readonly string Sum = Plain.Lit + "/" + Plain.Table.Length + "/" + Plain.Big;
}

static class Program
{
    static void Main()
    {
        Console.WriteLine(string.Join(",", Plain.Table) + " " + Plain.Big + " " + Plain.Pi + " " + new string(Plain.Chars));
        Console.WriteLine(Plain.Lit + " " + Plain.Made + " " + ReferenceEquals(Plain.Lit, "literal") + " " + ReferenceEquals(Plain.Made, "made"));
        Plain.Counter++;
        Plain.Table[0] = 99;
        Console.WriteLine(Plain.Counter + " " + Plain.Table[0] + " " + Plain.Table.Length);
        Console.WriteLine(Chain.Head.V + Chain.Head.Label + Chain.Head.Next.V + Chain.Head.Next.Label + (Chain.Head.Next.Next == null));
        Chain.Head.Next.V = 20;
        Chain.Head.Next.Next = new Node(3, null, "third");
        Console.WriteLine(Chain.Head.Next.V + " " + Chain.Head.Next.Next.Label);
        Console.WriteLine(Plain.B.Name() + " " + Plain.B.Weight() + " " + (Plain.B is Derived) + " " + Plain.B.GetType().Name);
        ((Derived)Plain.B).W = 100;
        Console.WriteLine(Plain.B.Weight() + " " + Plain.Shape.Area() + " " + Plain.Shape.GetType().Name);
        Plain.Origin.X += 4;
        Console.WriteLine(Plain.Origin.X + Plain.Origin.S + Plain.Origin.L);
        Console.WriteLine(Plain.Boxed + " " + ((int)Plain.Boxed + 1) + " " + Plain.Boxed.GetType().Name);
        Console.WriteLine(Plain.Bytes[0] + " " + Plain.Bytes[2] + " " + Plain.Small + " " + Plain.Flag);
        Console.WriteLine(Gen<int>.Empty.Length + " " + Gen<string>.Empty.Length + " " + Gen<int>.Id + Gen<string>.Id + " " + ReferenceEquals(Gen<int>.Empty, Gen<int>.Empty));
        Console.WriteLine(Ordered.Value + " " + Reader.Sum);
        Plain.Grown.Add(8); Plain.Grown.RemoveAt(0);
        Console.WriteLine(string.Join(",", Plain.Grown) + " " + Plain.Grown.Count + " " + Plain.Grown.Capacity);
        Console.WriteLine(Plain.Pet.Legs + Plain.Pet.Name + ((Dog)Plain.Pet).Sound + ((Dog)Plain.Pet).Age + Plain.Pet.GetType().Name);
        Console.WriteLine(Plain.Empty.Length + " " + ReferenceEquals(Plain.Empty, string.Empty) + " " + ReferenceEquals(Plain.Empty, "") + " " + Plain.Joined);
    }
}
