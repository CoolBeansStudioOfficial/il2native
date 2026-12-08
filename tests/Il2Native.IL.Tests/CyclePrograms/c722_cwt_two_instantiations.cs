// live: 0
// Holder keys in canonical code (docs/design/SHIFT-5.md 2.4): two ConditionalWeakTable instantiations, analysed in one canonical form.
// The work table's values point back at their keys (a cycle .NET collects: a dependent handle does not keep its key), the context's table
// lives on with values that never point at the work. Every work key and value is freed when the work is let go; the context's entries
// stay and read back. (No lambda: a static lambda's cached instance is an object of the program's types that the statics keep.)
using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;

class Tracked
{
    public static int Live;
    public Tracked() { System.Threading.Interlocked.Increment(ref Live); }
    ~Tracked() { System.Threading.Interlocked.Decrement(ref Live); }
}

sealed class WorkKey : Tracked { public int Id; public WorkKey(int id) { Id = id; } }
sealed class WorkInfo : Tracked { public WorkKey Back; public List<WorkInfo> Near = new(); public WorkInfo(WorkKey k) { Back = k; } }
sealed class TypeKey { public string Name; public TypeKey(string n) { Name = n; } }
sealed class TypeInfo { public TypeKey Of; public string Note; public TypeInfo(TypeKey k, string note) { Of = k; Note = note; } }

sealed class Context
{
    public readonly ConditionalWeakTable<TypeKey, TypeInfo> Infos = new();
    public readonly List<TypeKey> Keys = new();
}

static class P
{
    static void Collect() { for (int i = 0; i < 3; i++) { GC.Collect(); GC.WaitForPendingFinalizers(); } }

    static int Phase(Context ctx, int n)
    {
        var table = new ConditionalWeakTable<WorkKey, WorkInfo>();
        var keys = new List<WorkKey>();
        WorkInfo prev = null;
        for (int i = 0; i < 16; i++)
        {
            var k = new WorkKey(n * 100 + i);
            var info = new WorkInfo(k);
            table.Add(k, info);
            if (prev != null) { info.Near.Add(prev); prev.Near.Add(info); }
            prev = info;
            keys.Add(k);
        }
        int sum = 0;
        foreach (var k in keys) if (table.TryGetValue(k, out var v) && v.Back == k) sum += v.Near.Count;
        var tk = ctx.Keys[n % ctx.Keys.Count];
        if (ctx.Infos.TryGetValue(tk, out var ti)) sum += ti.Note.Length;
        return sum;
    }

    static void Run()
    {
        var ctx = new Context();
        for (int i = 0; i < 4; i++)
        {
            var k = new TypeKey("T" + i);
            ctx.Keys.Add(k);
            ctx.Infos.Add(k, new TypeInfo(k, "note " + i));
        }
        for (int p = 0; p < 3; p++)
        {
            int s = Phase(ctx, p);
            Collect();
            Console.WriteLine($"phase {p}: {s}, live {Tracked.Live}");
        }
        foreach (var k in ctx.Keys) Console.WriteLine(k.Name + " " + (ctx.Infos.TryGetValue(k, out var v) ? v.Note + " " + (v.Of == k) : "missing"));
        GC.KeepAlive(ctx);
    }

    static void Main()
    {
        Run();
        Collect();
        Console.WriteLine("live " + Tracked.Live);
    }
}
