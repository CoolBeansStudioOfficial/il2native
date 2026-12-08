using Il2Native.IL.Lower;
using Il2Native.IL.Memory;
using Il2Native.IL.Types;
using Internal.TypeSystem;

namespace Il2Native.IL.Tests;

/// <summary>Memory/TypeSets.cs, shift 5 piece holder (docs/design/SHIFT-5.md 2.3, 3.3, 8): the frozen read view of the solved type
/// sets. A program is reached and solved twice (the second solve is the first with type sets) in two compilations: in one, every
/// field's and element type's set is read the way the passes read it today, one thread; in the other the reads are frozen
/// (ProgramSolution.FreezeReads) and the same sets are read from four threads at once, each in its own order. The answers must be the
/// same, and the frozen reads must add no variable to the solve.</summary>
static class HolderChecks
{
    const string Source = """
        using System;
        public abstract class Node { public Node Parent; public object Tag; public void SetParent(Node p) { Parent = p; } }
        public sealed class TypeNode : Node { public TypeNode[] Members = new TypeNode[2]; }
        public sealed class WorkNode : Node { public WorkNode[] Kids = new WorkNode[2]; public WorkNode Next; public void Add(WorkNode k) { Kids[0] = k; k.SetParent(this); k.Next = this; } }
        public class Cell<T> where T : class { public T Value; public Cell(T v) { Value = v; } }
        public static class P
        {
            public static int Main()
            {
                var root = new TypeNode();
                var t = new TypeNode(); t.SetParent(root); root.Members[0] = t;
                var w = new WorkNode(); w.SetParent(t); w.Tag = "x";
                var k = new WorkNode(); w.Add(k); k.Tag = new Cell<WorkNode>(w);
                var c = new Cell<TypeNode>(t);
                object[] objs = { w, c, "s" };
                return objs.Length + (c.Value == t ? 1 : 0) + (w.Kids[0] == k ? 1 : 0);
            }
        }
        """;

    static ProgramSolution Solve(string name)
    {
        var lib = Build.CoreLib();
        var prog = Build.Program(name, Source);
        var ctx = new IlContext();
        ctx.AddAssemblies([lib, prog]);
        ctx.SetCoreLib();
        var mod = ctx.Load(name);
        var comp = new IlCompiler(ctx);
        ProgramSolution? sol = null;
        for (int round = 0; round < 2; round++)
        {
            var solver = new Solver(comp);
            solver.Root(mod.EntryPoint!);
            solver.Reach();
            sol = solver.Solve();
        }
        return sol!;
    }

    /// <summary>Every read the passes make of the sets, by a stable name: the reference fields and the element types of every
    /// constructed type.</summary>
    static List<(string Name, Func<IEnumerable<TypeDesc>?> Read)> Reads(ProgramSolution sol)
    {
        var l = new List<(string, Func<IEnumerable<TypeDesc>?>)>();
        foreach (var t in sol.Constructed.OrderBy(Key, StringComparer.Ordinal))
        {
            if (t is ArrayType at)
            {
                var e = at.ElementType;
                if (e.IsValueType || e.IsPointer || e.IsByRef) continue;
                l.Add(("elements " + Key(e), () => sol.ElementsHold(e)));
                l.Add(("exact elements " + Key(e), () => sol.ElementsHoldExact(e)));
                continue;
            }
            if (t is not MetadataType mt || t.IsValueType) continue;
            // (the elements of arrays of the type, which no code may make: keys that are no variable of the solve)
            l.Add(("elements " + Key(t), () => sol.ElementsHold(t)));
            l.Add(("exact elements " + Key(t), () => sol.ElementsHoldExact(t)));
            foreach (var f in mt.GetFields())
                if (!f.FieldType.IsValueType && !f.FieldType.IsPointer && !f.FieldType.IsByRef && !f.FieldType.IsFunctionPointer)
                    l.Add(("field " + Key(f), () => sol.FieldHolds(f)));
        }
        return l;
    }

    static string Show(IEnumerable<TypeDesc>? s) => s == null ? "Top" : "{" + string.Join(", ", s.Select(Key).OrderBy(x => x, StringComparer.Ordinal)) + "}";

    /// <summary>A stable name with the second compilation's assembly name made the first's.</summary>
    static string Key(object o) => StableKey.Of(o).Replace("[holder2]", "[holder]");

    public static void Run(Checks c)
    {
        c.Section("type sets: the frozen read view (shift 5 holder: FreezeReads, reads from four threads)");
        if (Environment.GetEnvironmentVariable("IL2NATIVE_NO_TYPESETS") == "1") { c.Info("IL2NATIVE_NO_TYPESETS=1: skipped"); return; }
        // (today's reads, one thread)
        var a = Solve("holder");
        var plain = Reads(a).Select(r => (r.Name, Show(r.Read()))).ToList();
        c.True($"the type sets were solved and read ({plain.Count} reads)", a.TypeSetsSolved && plain.Count > 5);
        // (frozen, four threads, each in its own order, all at once)
        var b = Solve("holder2");
        if (Environment.GetEnvironmentVariable("IL2NATIVE_HOLDER_CHECK_NOFREEZE") != "1") b.FreezeReads();   // (=1: the check must fail)
        int varsBefore = b.TypeSetVariables;
        var reads = Reads(b);
        var results = new string[4][];
        using var go = new ManualResetEventSlim(false);
        var threads = Enumerable.Range(0, 4).Select(ti => new Thread(() =>
        {
            var r = new string[reads.Count];
            go.Wait();
            for (int pass = 0; pass < 3; pass++)
                for (int j = 0; j < reads.Count; j++)
                {
                    int i = ti % 2 == 0 ? (j * (ti + 1) + pass) % reads.Count : reads.Count - 1 - j;
                    var s = Show(reads[i].Read());
                    if (r[i] == null) r[i] = s; else if (r[i] != s) r[i] = "unstable: " + r[i] + " then " + s;
                }
            results[ti] = r;
        })).ToList();
        foreach (var t in threads) t.Start();
        go.Set();
        foreach (var t in threads) t.Join();
        bool sameNames = reads.Select(r => r.Name).SequenceEqual(plain.Select(p => p.Name));
        c.True("both compilations read the same keys", sameNames);
        for (int ti = 0; ti < 4; ti++)
        {
            int diff = 0; string? first = null;
            for (int i = 0; i < reads.Count && sameNames; i++)
                if (results[ti][i] != plain[i].Item2) { diff++; first ??= $"{plain[i].Name}: {results[ti][i]} (today {plain[i].Item2})"; }
            c.True($"thread {ti}: the frozen reads give today's sets ({reads.Count} keys, 3 passes){(first != null ? $": {diff} differ, first {first}" : "")}", sameNames && diff == 0);
        }
        c.Eq("the frozen reads made no variable", b.TypeSetVariables, varsBefore);
    }
}
