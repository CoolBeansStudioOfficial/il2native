// B11a: RuntimeHelpers.Box over a reference-typed ref, through a generic (Wrap<T>(ref T)). For a reference type the box is
// the reference itself, read through the ref as Box reads it (InternalBox's reference branch made it from a loaded int,
// an unknown type set: a root of IL2NATIVE_TYPESETS_TOPROOTS). A worker boxes Nodes it made and publishes them in Cells; the
// main thread boxes its own Notes, which no worker sees, through a second generic (Mine<T>: a reference-type T shares one
// body, whose result is every T's). Values box as .NET's (a copy), and null as null.
// The Notes are still shared: InternalBox's value branch (a box from a type id) is unknown too, and Box's result joins
// both branches, so Cell.Item saturates. B11b (the leaf-top boxes) adds "escape: local Note" here.
// escape: shared Node, Cell
using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Threading;

class Node { public int V; public Node(int v) { V = v; } public override string ToString() => "Node" + V; }
class Note { public string S; public Note(string s) { S = s; } public override string ToString() => "Note:" + S; }
class Cell { public object? Item; }

static class Program
{
    [MethodImpl(MethodImplOptions.NoInlining)]
    static object? Wrap<T>(ref T x) => RuntimeHelpers.Box(ref Unsafe.As<T, byte>(ref x), typeof(T).TypeHandle);

    [MethodImpl(MethodImplOptions.NoInlining)]
    static object? Mine<T>(ref T x) => RuntimeHelpers.Box(ref Unsafe.As<T, byte>(ref x), typeof(T).TypeHandle);

    static void Main()
    {
        var cells = new List<Cell>();
        var t = new Thread(() =>
        {
            for (int i = 0; i < 5; i++)
            {
                var n = new Node(i);
                var c = new Cell { Item = Wrap(ref n) };
                lock (cells) cells.Add(c);
                if (!ReferenceEquals(c.Item, n)) Console.WriteLine("worker: not the same object");
            }
        });
        t.Start();
        t.Join();

        var mine = new List<Note>();
        for (int i = 0; i < 3; i++)
        {
            var note = new Note("n" + i);
            object? b = Mine(ref note);
            Console.WriteLine(ReferenceEquals(b, note));
            mine.Add((Note)b!);
        }
        int v = 41;
        object? bv = Mine(ref v);
        v++;
        Console.WriteLine((int)bv! + " " + v + " " + (bv is int));
        string? none = null;
        Console.WriteLine(Mine(ref none) == null);
        foreach (var c in cells) Console.WriteLine(c.Item);
        foreach (var n in mine) Console.WriteLine(n.S);
    }
}
