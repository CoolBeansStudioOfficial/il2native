// Reflection's reach of fields (Memory/ReflectWrites.cs, the reflect scope): FieldInfo.SetValue is reached for Link's field
// only (the type flow follows typeof(Link)), and that field is then taken as written by reflection, so the self-loops and
// pairs SetValue makes are cycles of a cycle-capable type: Link's own code only ever stores fresh objects down a chain.
// Each round's links are let go and must be freed (the exit check: every live object is reachable from the statics).
// IL2NATIVE_NO_REFLECT_SCOPE=1: every field taken as settable, as before.
// IL2NATIVE_REFLECT_SCOPE_BREAK=1 (the scope empty: no field taken as settable) leaves Link acyclic, and the loops leak.
using System;
using System.Reflection;
using System.Runtime.CompilerServices;

sealed class Link
{
    public Link? Next;
    public int V;
    public Link(int v) { V = v; }
    [MethodImpl(MethodImplOptions.NoInlining)] public Link Grow(int v) { Next = new Link(v); return Next; }
}

static class Program
{
    [MethodImpl(MethodImplOptions.NoInlining)] static FieldInfo NextField() => typeof(Link).GetField(nameof(Link.Next))!;

    [MethodImpl(MethodImplOptions.NoInlining)]
    static int Round(FieldInfo f, int r)
    {
        var a = new Link(r);
        var b = a.Grow(r + 1);
        // (b back to a: a pair; then a self-loop of a fresh one)
        f.SetValue(b, a);
        var c = new Link(r + 2);
        f.SetValue(c, c);
        var n = (Link)f.GetValue(b)!;
        return n.V + ((Link)f.GetValue(c)!).V + b.V;
    }

    static int Main()
    {
        var f = NextField();
        long sum = 0;
        for (int r = 0; r < 5; r++) sum += Round(f, r * 10);
        Console.WriteLine($"sum {sum}");
        return 0;
    }
}
