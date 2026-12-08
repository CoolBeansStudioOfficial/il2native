// live: 1
// The work pattern (c730) in a program that reaches FieldInfo.SetValue (docs/design/SHIFT-5.md 2.1): the context's options are set by
// reflection, by name, once at startup. Only the options' fields can have a FieldInfo, so reflection cannot store into any field of
// the work side or of the rest of the type system: the sides stay apart and every phase's objects are freed before the next.
using System;
using System.Reflection;
using System.Runtime.CompilerServices;

class Tracked
{
    public static int Live;
    public Tracked() { System.Threading.Interlocked.Increment(ref Live); }
    ~Tracked() { System.Threading.Interlocked.Decrement(ref Live); }
}

class Options { public int Level; public string Target = "wasm"; public bool Checked; }
class Context { public Options Options = new(); public TypeRec[] Types = new TypeRec[3]; public int Sum; }
class TypeRec { public Context Ctx; public TypeRec Base; public string Name; }

class Node : Tracked { public Node Next; public Body Body; public TypeRec Type; }
class Body : Tracked { public Node First; public TypeRec Owner; public Body Caller; }

static class P
{
    static Context s_ctx;

    [MethodImpl(MethodImplOptions.NoInlining)]
    static void Set(object target, string name, object value) => target.GetType().GetField(name).SetValue(target, value);

    [MethodImpl(MethodImplOptions.NoInlining)]
    static Context Open(string[] settings)
    {
        var c = new Context();
        foreach (var s in settings) { var kv = s.Split('='); Set(c.Options, kv[0], kv[0] == "Level" ? int.Parse(kv[1]) : kv[0] == "Checked" ? bool.Parse(kv[1]) : kv[1]); }
        for (int t = 0; t < 3; t++) c.Types[t] = new TypeRec { Ctx = c, Name = "T" + t, Base = t > 0 ? c.Types[t - 1] : null };
        return c;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static Body Lower(TypeRec t, Body caller, int size)
    {
        var b = new Body { Owner = t, Caller = caller };
        Node prev = null;
        for (int i = 0; i < size; i++)
        {
            var n = new Node { Body = b, Type = t.Base ?? t };
            if (prev != null) prev.Next = n; else b.First = n;
            prev = n;
        }
        if (caller != null) caller.Caller = b;   // two bodies that refer to each other: a cycle
        return b;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static int Phase(Context c, int phase)
    {
        Body last = null;
        int n = 0;
        foreach (var t in c.Types) { last = Lower(t, last, c.Options.Level + phase); for (var x = last.First; x != null; x = x.Next) n++; }
        c.Sum += n;
        return n;
    }

    static int Settle()
    {
        for (int i = 0; i < 3; i++) { GC.Collect(); GC.WaitForPendingFinalizers(); }
        return Tracked.Live;
    }

    static void Main()
    {
        s_ctx = Open(new[] { "Level=2", "Target=wasm32", "Checked=true" });
        Console.WriteLine($"{s_ctx.Options.Level} {s_ctx.Options.Target} {s_ctx.Options.Checked}");
        for (int phase = 0; phase < 4; phase++)
            Console.WriteLine($"phase {phase}: {Phase(s_ctx, phase)} nodes, work objects live after it: {Settle()}");
        Console.WriteLine(s_ctx.Sum);
        s_ctx.Types = null; s_ctx.Options = null;
        Console.WriteLine("at the end: " + Settle());
    }
}
