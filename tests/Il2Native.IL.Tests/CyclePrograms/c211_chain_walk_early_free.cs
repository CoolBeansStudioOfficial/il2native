// live: 1
// (the kept owner, held by a static for the program's life)
// The smallest program (c090 reduced) in which the chain walk freed a list in use: o.All, the list of a kept owner, is
// freed by the group machinery (not by a release: IL2NATIVE_IL_WATCH sees no release of it) in the first Part(), and the second Part()
// adds to a freed list. Needs: a and both kids with Up = o, a.Peer = a, two kids in a.Kids, a in o.All, then o.All.Clear().
// The cause: Adopt gave a member without an owner to a container that was dying (a kid of a dead group), so the kept owner became owned by it and its own list an ancestor (its slot an up-reference, uncounted); Adopt now leaves a dying container alone.
using System;
using System.Collections.Generic;
sealed class Res
{
    public static int Ran;
    public Res? Peer; public Owner? Up; public readonly List<Res> Kids = new(); public string Name;
    public Res(string n) { Name = n; }
    ~Res() { Ran++; }
}
sealed class Owner { public string Label = "owner"; public List<Res> All = new(); public Res? First; }
static class Program
{
    static Owner? s_keep;
    static void Part()
    {
        var o = s_keep!;
        var a = new Res("a") { Up = o }; a.Peer = a; for (int i = 0; i < 2; i++) { var k = new Res("kid") { Up = o }; a.Kids.Add(k); } o.All.Add(a); o.All.Clear();
    }
    static void Main()
    {
        s_keep = new Owner();
        for (int i = 0; i < 3; i++) { Part(); Console.WriteLine("part " + i); }
        GC.Collect(); GC.WaitForPendingFinalizers();
        Console.WriteLine(Res.Ran + " " + s_keep.All.Count);
    }
}
