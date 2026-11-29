// Static constructors the compile-time run must leave lazy (docs/PREINIT.md), each with what .NET does: one that throws
// (a TypeInitializationException at every access, the same object), one with an effect that is seen in order, one that
// reads state that changes before it would run, one that needs another type's constructor to finish first, one with a
// loop longer than the interpreter allows, and a static of a class with a finalizer.
using System;
using System.Collections.Generic;

static class Boom
{
    public static readonly int X = Init();
    static int Init() { throw new InvalidOperationException("boom " + Marker.Value); }
}

static class Marker { public static readonly string Value = "m"; }

static class Loud
{
    public static readonly int V;
    static Loud() { Console.WriteLine("Loud cctor runs"); V = 5; }
    public static void Touch() { Console.WriteLine("touched " + V); }
}

static class Source { public static readonly List<int> Items = new List<int>(); public static int Version = 1; }

// the constructor reads a list another type keeps changing: the count it sees is the one at its first use
static class Snapshot
{
    public static readonly int Count = Source.Items.Count;
    public static readonly int Ver = Source.Version;
}

static class Slow
{
    public static readonly long Sum = Compute();
    static long Compute() { long s = 0; for (int i = 0; i < 3000000; i++) s += i % 7; return s; }
}

sealed class Fin { public static int Finalized; public int Id = 4; ~Fin() { Finalized++; } }

static class Holder { public static readonly Fin F = new Fin(); }

static class Thrower
{
    public static readonly string Name;
    static Thrower()
    {
        Name = "thrower";
        if (Name.Length > 3) throw new ArgumentException("from the constructor");
    }
}

static class Program
{
    static void Main()
    {
        for (int i = 0; i < 2; i++)
        {
            try { Console.WriteLine(Boom.X); }
            catch (TypeInitializationException e) { Console.WriteLine("caught " + e.TypeName + " inner " + e.InnerException.GetType().Name + ": " + e.InnerException.Message); }
        }
        Console.WriteLine("before Loud");
        Loud.Touch();
        Loud.Touch();
        Source.Items.Add(1); Source.Items.Add(2); Source.Version = 9;
        Console.WriteLine(Snapshot.Count + " " + Snapshot.Ver);
        Console.WriteLine(Slow.Sum);
        Console.WriteLine(Holder.F.Id);
        for (int i = 0; i < 2; i++)
        {
            try { Console.WriteLine(Thrower.Name); }
            catch (TypeInitializationException e) { Console.WriteLine("caught " + e.InnerException.GetType().Name + " " + e.InnerException.Message); }
        }
    }
}
