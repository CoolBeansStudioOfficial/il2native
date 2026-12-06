// Shift 2's uniqueness (2.3 rule 3): Array.Copy between two live arrays leaves every copied element in both, so the
// elements' key is Shared; a write through the destination's element shows through the source's.
// owners: shared Cell[]
using System;

sealed class Cell { public int V; public Cell(int v) { V = v; } }

static class Program
{
    static void Main()
    {
        var src = new Cell[6];
        for (int i = 0; i < src.Length; i++) src[i] = new Cell(i * i);
        var dst = new Cell[4];
        Array.Copy(src, 2, dst, 0, 4);
        dst[1].V = -1;
        dst[3].V += 100;
        int s = 0;
        foreach (var c in src) s += c.V;
        Console.WriteLine(src[3].V + " " + src[5].V + " " + s);
    }
}
