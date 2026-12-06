// split: ]TS.;]Work.
// A compiler-shaped program (docs/design/SHIFT-5.md 2.6, shift 5's split): a type system (modules, types, methods, fields, held by a
// context, referring to each other both ways), a work side (bodies of IR nodes whose operands are `object`s: methods, fields, types,
// strings, boxed constants; a lowering that makes per-function state), options set through FieldInfo.SetValue, and a driver that
// compiles method by method and lets each function's work go. SplitChecks checks that the two sides share no cycle-capable component.
using System;
using System.Collections.Generic;
using System.Text;

namespace TS
{
    public sealed class Options { public int Inline; public string Target = "wasm"; public bool Trace; }
    public sealed class Context
    {
        public readonly Options Options = new();
        public readonly List<Module> Modules = new();
        public readonly Dictionary<string, TypeDef> Types = new();
        public TypeDef Object, Int32, String;
        public TypeDef Type(string name) => Types[name];
    }
    public sealed class Module { public Context Ctx; public string Name; public readonly List<TypeDef> Defs = new(); }
    public sealed class TypeDef
    {
        public Module Module; public string Name; public TypeDef Base;
        public readonly List<MethodDef> Methods = new(); public readonly List<FieldDef> Fields = new();
        public override string ToString() => Name;
    }
    public sealed class MethodDef
    {
        public TypeDef Owner; public string Name; public TypeDef Returns; public TypeDef[] Params; public string[] Code;
        public override string ToString() => Owner.Name + "::" + Name;
    }
    public sealed class FieldDef { public TypeDef Owner; public string Name; public TypeDef Type; public override string ToString() => Owner.Name + "." + Name; }
}

namespace Work
{
    using TS;
    public enum Op { Const, Str, Arg, LdFld, Call, Add, Ret }
    public sealed class Node
    {
        public Op Op; public object X; public Node[] A = Array.Empty<Node>(); public TypeDef Type; public Block Block; public int Id;
        public override string ToString() => Op + (X != null ? " " + X : "") + (A.Length > 0 ? " (" + string.Join(", ", Array.ConvertAll(A, a => "v" + a.Id)) + ")" : "");
    }
    public sealed class Block { public Body Body; public readonly List<Node> Code = new(); public readonly List<Block> Succ = new(), Pred = new(); }
    public sealed class Body { public MethodDef Method; public readonly List<Block> Blocks = new(); public readonly Dictionary<Node, int> Uses = new(); public int Next; }

    public sealed class Importer
    {
        readonly Context _ctx;
        public Importer(Context ctx) { _ctx = ctx; }
        public Body Import(MethodDef m)
        {
            var body = new Body { Method = m };
            var block = new Block { Body = body };
            body.Blocks.Add(block);
            var stack = new Stack<Node>();
            Node Emit(Op op, object x, TypeDef t, params Node[] a)
            {
                var n = new Node { Op = op, X = x, Type = t, A = a, Block = block, Id = body.Next++ };
                foreach (var u in a) body.Uses[u] = body.Uses.GetValueOrDefault(u) + 1;
                block.Code.Add(n);
                return n;
            }
            foreach (var line in m.Code)
            {
                var w = line.Split(' ');
                switch (w[0])
                {
                    case "const": stack.Push(Emit(Op.Const, int.Parse(w[1]), _ctx.Int32)); break;
                    case "str": stack.Push(Emit(Op.Str, w[1], _ctx.String)); break;
                    case "arg": stack.Push(Emit(Op.Arg, int.Parse(w[1]), m.Params[int.Parse(w[1])])); break;
                    case "ldfld": { var f = Field(w[1]); stack.Push(Emit(Op.LdFld, f, f.Type, stack.Pop())); break; }
                    case "add": { var b = stack.Pop(); var a = stack.Pop(); stack.Push(Emit(Op.Add, null, a.Type, a, b)); break; }
                    case "call": { var callee = Method(w[1]); var args = new Node[callee.Params.Length]; for (int i = args.Length - 1; i >= 0; i--) args[i] = stack.Pop(); stack.Push(Emit(Op.Call, callee, callee.Returns, args)); break; }
                    case "ret": Emit(Op.Ret, m, m.Returns, stack.Pop()); break;
                }
            }
            return body;
        }
        FieldDef Field(string s) { var p = s.Split('.'); return _ctx.Type(p[0]).Fields.Find(f => f.Name == p[1]); }
        MethodDef Method(string s) { var p = s.Split("::"); return _ctx.Type(p[0]).Methods.Find(x => x.Name == p[1]); }
    }

    public sealed class Lowering
    {
        readonly Body _body; readonly Dictionary<Node, string> _locals = new(); readonly StringBuilder _out = new(); public readonly HashSet<MethodDef> Calls = new();
        public Lowering(Body body) { _body = body; }
        public string Run(Options o)
        {
            _out.Append("func ").Append(_body.Method).Append('\n');
            foreach (var b in _body.Blocks)
                foreach (var n in b.Code)
                {
                    if (n.Op == Op.Call) Calls.Add((MethodDef)n.X);
                    string v = n.Op switch
                    {
                        Op.Const => ((int)n.X).ToString(), Op.Str => "\"" + n.X + "\"", Op.Arg => "p" + n.X,
                        Op.LdFld => _locals[n.A[0]] + "." + ((FieldDef)n.X).Name,
                        Op.Add => _locals[n.A[0]] + " + " + _locals[n.A[1]],
                        Op.Call => n.X + "(" + string.Join(", ", Array.ConvertAll(n.A, a => _locals[a])) + ")",
                        _ => "return " + _locals[n.A[0]],
                    };
                    if (_body.Uses.GetValueOrDefault(n) > 1 || n.Op is Op.Call or Op.Ret) { _out.Append("  ").Append(n.Op == Op.Ret ? v : $"t{n.Id}: {n.Type} = {v}").Append('\n'); _locals[n] = "t" + n.Id; }
                    else _locals[n] = n.Op == Op.Add ? "(" + v + ")" : v;
                }
            if (o.Trace) _out.Append("  ; ").Append(_body.Blocks[0].Code.Count).Append(" nodes\n");
            return _out.ToString();
        }
    }
}

static class Program
{
    static TS.Context Load()
    {
        var c = new TS.Context();
        var core = new TS.Module { Ctx = c, Name = "core" }; c.Modules.Add(core);
        var app = new TS.Module { Ctx = c, Name = "app" }; c.Modules.Add(app);
        TS.TypeDef Def(TS.Module m, string name, TS.TypeDef b) { var t = new TS.TypeDef { Module = m, Name = name, Base = b }; m.Defs.Add(t); c.Types[name] = t; return t; }
        c.Object = Def(core, "Object", null); c.Int32 = Def(core, "Int32", c.Object); c.String = Def(core, "String", c.Object);
        var point = Def(app, "Point", c.Object);
        point.Fields.Add(new TS.FieldDef { Owner = point, Name = "X", Type = c.Int32 });
        point.Fields.Add(new TS.FieldDef { Owner = point, Name = "Y", Type = c.Int32 });
        var math = Def(app, "Math", c.Object);
        void M(TS.TypeDef t, string name, TS.TypeDef ret, TS.TypeDef[] ps, params string[] code) => t.Methods.Add(new TS.MethodDef { Owner = t, Name = name, Returns = ret, Params = ps, Code = code });
        M(math, "Add", c.Int32, new[] { c.Int32, c.Int32 }, "arg 0", "arg 1", "add", "ret");
        M(point, "Sum", c.Int32, new[] { point }, "arg 0", "ldfld Point.X", "arg 0", "ldfld Point.Y", "call Math::Add", "ret");
        M(point, "Twice", c.Int32, new[] { point }, "arg 0", "call Point::Sum", "arg 0", "call Point::Sum", "add", "const 1", "add", "ret");
        M(math, "Name", c.String, Array.Empty<TS.TypeDef>(), "str math", "ret");
        return c;
    }

    static void Configure(TS.Options o, string setting)
    {
        var kv = setting.Split('=');
        var f = typeof(TS.Options).GetField(kv[0]);
        f.SetValue(o, f.FieldType == typeof(int) ? int.Parse(kv[1]) : f.FieldType == typeof(bool) ? bool.Parse(kv[1]) : kv[1]);
    }

    static void Main()
    {
        var ctx = Load();
        foreach (var s in new[] { "Inline=2", "Trace=true", "Target=wasm32" }) Configure(ctx.Options, s);
        Console.WriteLine($"options: {ctx.Options.Inline} {ctx.Options.Target} {ctx.Options.Trace}");
        var importer = new Work.Importer(ctx);
        var queue = new Queue<TS.MethodDef>(); var done = new HashSet<TS.MethodDef>();
        queue.Enqueue(ctx.Type("Point").Methods[1]); queue.Enqueue(ctx.Type("Math").Methods[1]);
        while (queue.Count > 0)
        {
            var m = queue.Dequeue();
            if (!done.Add(m)) continue;
            var body = importer.Import(m);
            var low = new Work.Lowering(body);
            Console.Write(low.Run(ctx.Options));
            foreach (var callee in low.Calls) queue.Enqueue(callee);
        }
        Console.WriteLine($"{done.Count} functions; {ctx.Types.Count} types");
    }
}
