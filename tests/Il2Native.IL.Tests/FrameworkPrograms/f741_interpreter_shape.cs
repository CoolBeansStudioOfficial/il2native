// split: ]TS.;]Vm.
// A compiler-shaped program, interpreter form (docs/design/SHIFT-5.md 2.6): the type system describes classes, fields with default
// values (`object`: boxed numbers and strings) and methods; the work side runs them: frames that refer to their caller and to the
// method they run, instances whose field values are `object`s (numbers, strings, other instances), and errors that carry the frame
// they were raised in. Each call's frame and the objects it made are let go when it returns. SplitChecks checks the split.
using System;
using System.Collections.Generic;
using System.Reflection;

namespace TS
{
    public sealed class Context { public readonly Dictionary<string, ClassDef> Classes = new(); public readonly Limits Limits = new(); }
    public sealed class Limits { public int MaxDepth = 64; public int MaxSteps = 100000; }
    public sealed class ClassDef { public Context Ctx; public string Name; public ClassDef Base; public readonly List<FieldDef> Fields = new(); public readonly Dictionary<string, MethodDef> Methods = new(); }
    public sealed class FieldDef { public ClassDef Owner; public string Name; public object Default; }
    public sealed class MethodDef { public ClassDef Owner; public string Name; public int Params; public string[] Code; public override string ToString() => Owner.Name + "." + Name; }
}

namespace Vm
{
    using TS;
    public sealed class Instance
    {
        public readonly ClassDef Class; public readonly Dictionary<FieldDef, object> Values = new();
        public Instance(ClassDef c) { Class = c; for (var k = c; k != null; k = k.Base) foreach (var f in k.Fields) Values[f] = f.Default; }
        public FieldDef Field(string name) { for (var k = Class; k != null; k = k.Base) { var f = k.Fields.Find(x => x.Name == name); if (f != null) return f; } throw new MissingFieldException(Class.Name, name); }
    }
    public sealed class Frame { public Frame Caller; public MethodDef Method; public object[] Args; public readonly Stack<object> Stack = new(); public int Pc; public Interpreter Vm; }
    public sealed class VmError : Exception { public readonly Frame At; public VmError(string m, Frame at, Exception inner = null) : base(m, inner) { At = at; } }
    public sealed class Interpreter
    {
        readonly Context _ctx; public int Steps; public readonly List<string> Output = new();
        public Interpreter(Context ctx) { _ctx = ctx; }
        public object Call(MethodDef m, object[] args, Frame caller)
        {
            var f = new Frame { Caller = caller, Method = m, Args = args, Vm = this };
            int depth = 0; for (var k = f; k != null; k = k.Caller) depth++;
            if (depth > _ctx.Limits.MaxDepth) throw new VmError("too deep in " + m, f);
            try
            {
                for (f.Pc = 0; f.Pc < m.Code.Length; f.Pc++)
                {
                    if (++Steps > _ctx.Limits.MaxSteps) throw new VmError("too many steps", f);
                    var w = m.Code[f.Pc].Split(' ');
                    switch (w[0])
                    {
                        case "push": f.Stack.Push(int.TryParse(w[1], out int i) ? i : w[1]); break;
                        case "arg": f.Stack.Push(args[int.Parse(w[1])]); break;
                        case "new": f.Stack.Push(new Instance(_ctx.Classes[w[1]])); break;
                        case "get": { var o = (Instance)f.Stack.Pop(); f.Stack.Push(o.Values[o.Field(w[1])]); break; }
                        case "set": { var v = f.Stack.Pop(); var o = (Instance)f.Stack.Pop(); o.Values[o.Field(w[1])] = v; f.Stack.Push(o); break; }
                        case "add": { var b = f.Stack.Pop(); var a = f.Stack.Pop(); f.Stack.Push(a is int x && b is int y ? x + y : string.Concat(a, b)); break; }
                        case "call":
                        {
                            // (call name n: n arguments, the first is the receiver)
                            var a = new object[int.Parse(w[2])]; for (int j = a.Length - 1; j >= 0; j--) a[j] = f.Stack.Pop();
                            var o = (Instance)a[0]; MethodDef target = null;
                            for (var k = o.Class; k != null && target == null; k = k.Base) k.Methods.TryGetValue(w[1], out target);
                            if (target == null || target.Params != a.Length) throw new VmError("no method " + w[1] + "/" + a.Length + " on " + o.Class.Name, f);
                            f.Stack.Push(Call(target, a, f)); break;
                        }
                        case "print": Output.Add(Show(f.Stack.Pop())); break;
                        case "ret": return f.Stack.Pop();
                    }
                }
                return null;
            }
            catch (MissingFieldException e) { throw new VmError("in " + m + ": " + e.Message, f, e); }
        }
        static string Show(object o) => o is Instance i ? i.Class.Name + "{" + string.Join(", ", i.Values.Values) + "}" : o?.ToString() ?? "null";
    }
}

static class Program
{
    static TS.Context Load()
    {
        var c = new TS.Context();
        TS.ClassDef Class(string name, TS.ClassDef b) { var k = new TS.ClassDef { Ctx = c, Name = name, Base = b }; c.Classes[name] = k; return k; }
        var shape = Class("Shape", null); shape.Fields.Add(new TS.FieldDef { Owner = shape, Name = "name", Default = "shape" });
        var rect = Class("Rect", shape); rect.Fields.Add(new TS.FieldDef { Owner = rect, Name = "w", Default = 1 }); rect.Fields.Add(new TS.FieldDef { Owner = rect, Name = "h", Default = 2 });
        var box = Class("Box", null); box.Fields.Add(new TS.FieldDef { Owner = box, Name = "item", Default = null });
        void M(TS.ClassDef k, string name, int ps, params string[] code) => k.Methods[name] = new TS.MethodDef { Owner = k, Name = name, Params = ps, Code = code };
        M(rect, "area", 1, "arg 0", "get w", "arg 0", "get h", "add", "ret");
        M(shape, "label", 1, "arg 0", "get name", "push :", "add", "ret");
        M(box, "wrap", 2, "arg 0", "arg 1", "set item", "ret");
        M(rect, "deep", 1, "arg 0", "call deep 1", "ret");
        M(rect, "bad", 1, "arg 0", "get nothing", "ret");
        var main = Class("Main", null);
        M(main, "run", 0, "new Rect", "push 5", "set w", "call area 1", "print", "new Rect", "call label 1", "print", "new Box", "new Rect", "call wrap 2", "print", "push 0", "ret");
        return c;
    }

    static void Main()
    {
        var ctx = Load();
        typeof(TS.Limits).GetField("MaxDepth").SetValue(ctx.Limits, 16);
        var vm = new Vm.Interpreter(ctx);
        vm.Call(ctx.Classes["Main"].Methods["run"], Array.Empty<object>(), null);
        foreach (var name in new[] { "deep", "bad" })
        {
            try { vm.Call(ctx.Classes["Rect"].Methods[name], new object[] { new Vm.Instance(ctx.Classes["Rect"]) }, null); }
            catch (Vm.VmError e)
            {
                int depth = 0; for (var k = e.At; k != null; k = k.Caller) depth++;
                vm.Output.Add($"error: {e.Message} at depth {depth}" + (e.InnerException != null ? " (" + e.InnerException.GetType().Name + ")" : ""));
            }
        }
        foreach (var line in vm.Output) Console.WriteLine(line);
        Console.WriteLine(vm.Steps + " steps");
    }
}
