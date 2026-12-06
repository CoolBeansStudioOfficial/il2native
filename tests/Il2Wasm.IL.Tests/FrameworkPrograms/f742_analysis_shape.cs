// split: ]TS.;]Ana.
// A compiler-shaped program, analysis form (docs/design/SHIFT-5.md 2.6): the type system (types, methods, a call graph between methods)
// is queried by work passes written with LINQ and iterators: closures that capture the pass's own state, lazy sequences over the
// pass's nodes, per-method summaries kept in a Dictionary keyed by type-system methods, and a fixed point over them. Each pass's
// objects are let go when it ends; the type system keeps only numbers it is given back. SplitChecks checks the split.
using System;
using System.Collections.Generic;
using System.Linq;

namespace TS
{
    public sealed class Program { public readonly List<TypeDef> Types = new(); public readonly Dictionary<MethodDef, int> Costs = new(); public IEnumerable<MethodDef> Methods => Types.SelectMany(t => t.Methods); }
    public sealed class TypeDef { public Program Program; public string Name; public TypeDef Base; public readonly List<MethodDef> Methods = new(); }
    public sealed class MethodDef { public TypeDef Owner; public string Name; public readonly List<MethodDef> Calls = new(); public int Size; public bool Virtual; public override string ToString() => Owner.Name + "." + Name; }
}

namespace Ana
{
    using TS;
    public sealed class Summary { public MethodDef Method; public int Cost; public readonly HashSet<Summary> Callees = new(); public readonly List<Summary> Callers = new(); public bool Recursive; }
    public sealed class CostPass
    {
        readonly TS.Program _p; readonly Dictionary<MethodDef, Summary> _sums = new(); public int Rounds;
        public CostPass(TS.Program p) { _p = p; }
        Summary Of(MethodDef m) => _sums.TryGetValue(m, out var s) ? s : _sums[m] = new Summary { Method = m, Cost = m.Size };
        IEnumerable<Summary> Reachable(Summary root)
        {
            var seen = new HashSet<Summary>(); var stack = new Stack<Summary>(); stack.Push(root);
            while (stack.Count > 0) { var s = stack.Pop(); if (!seen.Add(s)) continue; yield return s; foreach (var c in s.Callees) stack.Push(c); }
        }
        public IReadOnlyDictionary<MethodDef, int> Run()
        {
            foreach (var m in _p.Methods) { var s = Of(m); foreach (var c in m.Calls) { var cs = Of(c); s.Callees.Add(cs); cs.Callers.Add(s); } }
            foreach (var s in _sums.Values) s.Recursive = Reachable(s).Skip(1).Any(r => r.Callees.Contains(s));
            bool changed = true;
            while (changed)
            {
                Rounds++;
                changed = false;
                foreach (var s in _sums.Values.Where(x => !x.Recursive).OrderBy(x => x.Method.ToString(), StringComparer.Ordinal))
                {
                    int cost = s.Method.Size + s.Callees.Where(c => c != s && !c.Recursive).Sum(c => c.Cost);
                    if (cost != s.Cost && cost < 10000) { s.Cost = cost; changed = true; }
                }
            }
            return _sums.ToDictionary(kv => kv.Key, kv => kv.Value.Cost);
        }
    }
    public sealed class DevirtPass
    {
        public IEnumerable<string> Run(TS.Program p) =>
            from m in p.Methods
            where m.Virtual
            let overrides = p.Types.Where(t => t.Base == m.Owner).SelectMany(t => t.Methods).Where(o => o.Name == m.Name).ToList()
            select $"{m}: {(overrides.Count == 0 ? "sealed" : overrides.Count + " overrides")}";
    }
}

static class Program
{
    static void Main()
    {
        var p = new TS.Program();
        TS.TypeDef T(string n, TS.TypeDef b) { var t = new TS.TypeDef { Program = p, Name = n, Base = b }; p.Types.Add(t); return t; }
        TS.MethodDef M(TS.TypeDef t, string n, int size, bool v = false) { var m = new TS.MethodDef { Owner = t, Name = n, Size = size, Virtual = v }; t.Methods.Add(m); return m; }
        var a = T("A", null); var b = T("B", a); var c = T("C", a);
        var run = M(a, "Run", 3, true); var step = M(a, "Step", 2); var loop = M(a, "Loop", 4);
        var brun = M(b, "Run", 5, true); var help = M(c, "Help", 1);
        run.Calls.Add(step); step.Calls.Add(help); brun.Calls.Add(step); brun.Calls.Add(run); loop.Calls.Add(loop); loop.Calls.Add(step);
        for (int round = 0; round < 3; round++)
        {
            var pass = new Ana.CostPass(p);
            var costs = pass.Run();
            foreach (var (m, cost) in costs) p.Costs[m] = cost + round;
            Console.WriteLine($"round {round}: {pass.Rounds} iterations, " + string.Join(", ", costs.OrderBy(kv => kv.Key.ToString(), StringComparer.Ordinal).Select(kv => kv.Key + "=" + kv.Value)));
        }
        foreach (var line in new Ana.DevirtPass().Run(p)) Console.WriteLine(line);
        Console.WriteLine(p.Costs.Values.Sum());
    }
}
