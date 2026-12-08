// split: ]TS.;]Rounds.
// A compiler-shaped program, driver form (docs/design/SHIFT-5.md 2.5, 2.6), as il2native's own driver is built: a holder keeps one
// compiler at a time and replaces it each round until the facts are stable; each compiler imports bodies, keeps per-round facts and
// parks a per-round evaluation state in the context's `object` slot while it runs (as IlContext.PreinitState holds the
// PreinitManager), cleared when the round ends. The context also caches, per method, what the rounds learned, in a Dictionary and a
// ConditionalWeakTable whose values are type-system strings. Options are set by reflection. SplitChecks checks the split.
using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;

namespace TS
{
    public sealed class Options { public int MaxRounds = 8; public bool Fold = true; }
    public sealed class Context
    {
        public readonly Options Options = new(); public readonly List<MethodDef> Methods = new(); public object PreinitState;
        public readonly Dictionary<MethodDef, int> Learned = new(); public readonly ConditionalWeakTable<MethodDef, string> Notes = new();
    }
    public sealed class MethodDef { public Context Ctx; public string Name; public MethodDef[] Calls = Array.Empty<MethodDef>(); public int Constant; public override string ToString() => Name; }
    public sealed class PreinitValues { public readonly Dictionary<MethodDef, int> Values = new(); public MethodDef Running; }
}

namespace Rounds
{
    using TS;
    public sealed class Body { public MethodDef Method; public readonly List<Body> Callees = new(); public Compiler Owner; public int Value; }
    public sealed class Compiler
    {
        public readonly Context Ctx; public readonly int Round; public readonly Dictionary<MethodDef, Body> Bodies = new(); public readonly PreinitValues Pre = new();
        public Compiler(Context ctx, int round) { Ctx = ctx; Round = round; ctx.PreinitState = Pre; }
        public Body Import(MethodDef m)
        {
            if (Bodies.TryGetValue(m, out var b)) return b;
            b = new Body { Method = m, Owner = this };
            Bodies[m] = b;
            foreach (var c in m.Calls) b.Callees.Add(Import(c));
            return b;
        }
        public bool Solve()
        {
            bool changed = false;
            foreach (var b in Bodies.Values)
            {
                int v = b.Method.Constant;
                foreach (var c in b.Callees) if (c != b) v += Ctx.Learned.GetValueOrDefault(c.Method);
                Pre.Running = b.Method; Pre.Values[b.Method] = v;
                if (Ctx.Options.Fold && Ctx.Learned.GetValueOrDefault(b.Method) != v) { Ctx.Learned[b.Method] = v; changed = true; }
                b.Value = v;
            }
            return changed;
        }
        public void Finish() { if (Ctx.PreinitState == Pre) Ctx.PreinitState = null; }
    }
    public sealed class RoundHolder { public Compiler Current; public void Next(Compiler c) { Current?.Finish(); Current = c; } }
}

static class Program
{
    static void Main()
    {
        var ctx = new TS.Context();
        typeof(TS.Options).GetField("MaxRounds").SetValue(ctx.Options, 5);
        TS.MethodDef M(string n, int k) { var m = new TS.MethodDef { Ctx = ctx, Name = n, Constant = k }; ctx.Methods.Add(m); return m; }
        var leaf = M("Leaf", 1); var mid = M("Mid", 2); var top = M("Top", 3); var self = M("Self", 4);
        mid.Calls = new[] { leaf, leaf }; top.Calls = new[] { mid, leaf }; self.Calls = new[] { self, top };
        var holder = new Rounds.RoundHolder();
        int round = 0;
        for (; round < ctx.Options.MaxRounds; round++)
        {
            var comp = new Rounds.Compiler(ctx, round);
            holder.Next(comp);
            foreach (var m in ctx.Methods) comp.Import(m);
            bool changed = comp.Solve();
            Console.WriteLine($"round {round}: {comp.Bodies.Count} bodies, parked {(ctx.PreinitState as TS.PreinitValues)?.Running}, changed {changed}");
            if (!changed) break;
        }
        holder.Next(null);
        foreach (var m in ctx.Methods) ctx.Notes.AddOrUpdate(m, m.Name + "=" + ctx.Learned[m]);
        foreach (var m in ctx.Methods) Console.WriteLine(ctx.Notes.TryGetValue(m, out var note) ? note : "?");
        Console.WriteLine($"stable after {round + 1} rounds; parked state cleared: {ctx.PreinitState == null}");
    }
}
