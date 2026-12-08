// split: ]TS.;]Emit.
// A compiler-shaped program, back-end form (docs/design/SHIFT-5.md 2.6): the type system lays its types out once (sizes and field
// offsets cached on the types) and announces what it loads through an event the driver listens to; the work side emits each
// function through passes behind an interface, keeps its instructions in a generic worklist the type system also uses (for its own
// types), sorts with comparison delegates, and writes text with a StringBuilder. SplitChecks checks the split.
using System;
using System.Collections.Generic;
using System.Text;

namespace TS
{
    public sealed class Worklist<T> where T : class
    {
        readonly Queue<T> _q = new(); readonly HashSet<T> _seen = new();
        public void Add(T x) { if (_seen.Add(x)) _q.Enqueue(x); }
        public bool TryTake(out T x) => _q.TryDequeue(out x);
        public int Seen => _seen.Count;
    }
    public sealed class Context
    {
        public readonly List<TypeDef> Types = new(); public event Action<TypeDef> Loaded; public int Laid;
        public TypeDef Load(string name, int size, params (string, TypeDef)[] fields)
        {
            var t = new TypeDef { Ctx = this, Name = name, OwnSize = size };
            foreach (var (n, ft) in fields) t.Fields.Add(new FieldDef { Owner = t, Name = n, Type = ft });
            Types.Add(t); Loaded?.Invoke(t); return t;
        }
        public void LayOut()
        {
            var w = new Worklist<TypeDef>();
            foreach (var t in Types) w.Add(t);
            while (w.TryTake(out var t)) { int off = 0; foreach (var f in t.Fields) { f.Offset = off; off += f.Type?.Size ?? 4; if (f.Type != null) w.Add(f.Type); } t.Size = Math.Max(off, t.OwnSize); Laid++; }
        }
    }
    public sealed class TypeDef { public Context Ctx; public string Name; public int OwnSize, Size; public readonly List<FieldDef> Fields = new(); public override string ToString() => Name; }
    public sealed class FieldDef { public TypeDef Owner; public string Name; public TypeDef Type; public int Offset; }
}

namespace Emit
{
    using TS;
    public sealed class Insn { public string Op; public FieldDef Field; public TypeDef Type; public Insn Target; public int Order; public Function Fn; }
    public sealed class Function { public string Name; public TypeDef This; public readonly List<Insn> Code = new(); public readonly Dictionary<string, Insn> Labels = new(); }
    public interface IPass { string Name { get; } void Run(Function f); }
    public sealed class Select : IPass
    {
        public string Name => "select";
        public void Run(Function f)
        {
            var w = new Worklist<Insn>();
            foreach (var fl in f.This.Fields) w.Add(new Insn { Op = fl.Type == null ? "i32.load" : "call load_ref", Field = fl, Type = f.This, Fn = f });
            while (w.TryTake(out var i)) { i.Order = f.Code.Count; f.Code.Add(i); }
            var end = new Insn { Op = "br", Fn = f }; end.Target = end; f.Labels["end"] = end; f.Code.Add(end);
        }
    }
    public sealed class Schedule : IPass
    {
        readonly Comparison<Insn> _by;
        public Schedule(bool refsFirst) { _by = refsFirst ? (a, b) => (b.Field?.Type != null).CompareTo(a.Field?.Type != null) is var c && c != 0 ? c : a.Order.CompareTo(b.Order) : (a, b) => a.Order.CompareTo(b.Order); }
        public string Name => "schedule";
        public void Run(Function f) { var end = f.Code[^1]; f.Code.RemoveAt(f.Code.Count - 1); f.Code.Sort(_by); f.Code.Add(end); }
    }
    public sealed class Writer
    {
        readonly StringBuilder _sb = new();
        public void Write(Function f)
        {
            _sb.Append("(func $").Append(f.Name).Append('\n');
            foreach (var i in f.Code) _sb.Append("  ").Append(i.Op).Append(i.Field != null ? $" offset={i.Field.Offset} ;; {i.Field.Owner}.{i.Field.Name}" : i.Target != null ? " $end" : "").Append('\n');
            _sb.Append(")\n");
        }
        public override string ToString() => _sb.ToString();
    }
}

static class Program
{
    static void Main()
    {
        var ctx = new TS.Context();
        var log = new List<string>();
        ctx.Loaded += t => log.Add("loaded " + t.Name);
        var str = ctx.Load("String", 8);
        var node = ctx.Load("Node", 4, ("value", null), ("name", str));
        var tree = ctx.Load("Tree", 4, ("root", node), ("count", null), ("label", str));
        ctx.LayOut();
        Console.WriteLine(string.Join("; ", log) + $"; laid out {ctx.Laid}");
        var writer = new Emit.Writer();
        foreach (var refsFirst in new[] { false, true })
            foreach (var t in ctx.Types)
            {
                var f = new Emit.Function { Name = t.Name + (refsFirst ? "_refs" : "_plain"), This = t };
                foreach (var p in new Emit.IPass[] { new Emit.Select(), new Emit.Schedule(refsFirst) }) p.Run(f);
                writer.Write(f);
            }
        Console.Write(writer.ToString());
        foreach (var t in ctx.Types) Console.WriteLine($"{t.Name}: size {t.Size}");
    }
}
