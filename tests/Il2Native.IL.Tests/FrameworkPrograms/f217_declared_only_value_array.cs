// An array type of a value type the program only names (typeof(Pt[])): an array of it made by reflection is a real array or a clear NotSupportedException (the program has no code for
// arrays of it), never a trap or corrupt memory (checked mode); the result is one boolean, the same either way.
using System;

struct Pt { public int X; public string Tag; }

static class Program
{
    static bool Exercise(Type e)
    {
        Array made;
        try { made = Array.CreateInstance(e, 3); }
        catch (NotSupportedException) { return true; }
        var p = new Pt { X = 7, Tag = "t" };
        made.SetValue(p, 1);
        var back = (Pt)made.GetValue(1)!;
        var clone = (Array)made.Clone();
        return made.Length == 3 && back.X == 7 && back.Tag == "t" && ((Pt)clone.GetValue(1)!).X == 7 && made.GetType() == e.MakeArrayType();
    }

    static void Main()
    {
        GC.KeepAlive(typeof(Pt[]));
        foreach (var name in new[] { "Pt" })
            Console.WriteLine(Exercise(Type.GetType(name)!));
    }
}
