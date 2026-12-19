using System.Diagnostics;
using System.Globalization;
using Il2Native.IL.Ir;
using Il2Native.Wasm;
using Label = Il2Native.IL.Ir.Label;

namespace Il2Native.IL.Tests;

/// <summary>The WASM back end on the IR's low stage alone (Wasm/BackEnd.cs, Wasm/LowStructure.cs): low functions written
/// in the text form and with the builder (nested blocks, loops and ifs, a switch whose edges to one target set its phis
/// apart, an irreducible loop, phis that swap and rotate, a try whose catch takes the exception's handle and rethrows
/// it, calls direct, indirect and imported, globals, loads, stores and atomics, i64, f64 and v128 values) compiled with
/// and without the encoder's passes, the module validated and its functions run under node against expected results.</summary>
static class LowBackEndChecks
{
    public static void Run(Checks c)
    {
        c.Section("low back end: the low stage to a module, run under node");
        RunModule(c, Build, debug: true);
        c.Section("low back end: random graphs (irreducible ones too) against the low stage's interpreter");
        RunModule(c, () => RandomModule(20261208, 150));
        c.Section("low back end: random nested code with tries, throws and rethrows against the interpreter");
        RunModule(c, () => RandomTryModule(1208, 120));
    }

    internal static void RunModule(Checks c, Func<(LowModule, List<(string fn, double[] args, string expected)>)> build, bool debug = false)
    {
        foreach (bool optimize in new[] { false, true })
        {
            var (m, calls) = build();
            foreach (var f in m.Functions)
                if (f.Body != null && LowVerifier.Check(f, m) is { } problem) c.True("the low code is valid: " + problem, false);
            WasmOutput o;
            try { o = WasmBackEnd.Compile(m.ForEncoding(), new WasmOptions { Optimize = optimize, ValidateAlways = true }); }
            catch (Exception e) { c.True($"compiled (optimize {optimize}): {e}", false); continue; }
            c.True($"no validation problems (optimize {optimize}){string.Concat(o.ValidationProblems.Select(p => "\n      " + p))}", o.ValidationProblems.Count == 0);
            c.True($"the source map is Source Map v3 (optimize {optimize})", o.SourceMap.StartsWith("{\"version\":3,"));
            if (debug)
            {
                bool Has(string section) => o.Bytes.AsSpan().IndexOf(System.Text.Encoding.UTF8.GetBytes(section)) >= 0;
                c.True($"the module has its lines, frames and inline sections (optimize {optimize})", Has("il2native.lines") && Has("il2native.frames") && Has("il2native.inline"));
                c.True($"the source map names the file and maps code (optimize {optimize}): {o.SourceMap}", o.SourceMap.Contains("\"memory.cs\"") && !o.SourceMap.Contains("\"mappings\":\"\""));
            }
            var dir = Path.Combine(Path.GetTempPath(), "il2native-lowbe-" + Environment.ProcessId);
            Directory.CreateDirectory(dir);
            var wasm = Path.Combine(dir, optimize ? "opt.wasm" : "plain.wasm");
            var js = Path.Combine(dir, "run.mjs");
            File.WriteAllBytes(wasm, o.Bytes);
            File.WriteAllText(js, Runner(calls));
            var psi = new ProcessStartInfo(Environment.GetEnvironmentVariable("IL2NATIVE_NODE") ?? "node", [js, wasm]) { RedirectStandardOutput = true, RedirectStandardError = true };
            using var p = Process.Start(psi)!;
            var stdout = p.StandardOutput.ReadToEnd();
            var stderr = p.StandardError.ReadToEnd();
            p.WaitForExit();
            var lines = stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries);
            c.True($"node validates and instantiates the module (optimize {optimize}){(stderr.Length > 0 ? ": " + stderr.Trim() : "")}", lines.Length > 0 && lines[0] == "valid");
            foreach (var l in lines.Skip(1))
                c.True($"{l[(l.IndexOf(' ') + 1)..]} (optimize {optimize})", l.StartsWith("ok "));
            if (lines.Length - 1 != calls.Count) c.True($"every call ran ({lines.Length - 1} of {calls.Count})", false);
        }
    }

    // ------------------------------------------------------------------ random graphs

    /// <summary>Random functions of two i32 parameters: a graph of blocks (no edge back to the entry, the blocks the
    /// entry does not reach left out), each with phis whose values come from the predecessor's end, values of its own and
    /// of its dominators, variables read and written, and a return, branch, two-way branch (both ways to one block too)
    /// or switch (with targets repeated). A variable of fuel, one less in each block, sends the two-way branches and the
    /// switches to the last block, which returns, once it is spent. Each is called with a few arguments; what the interpreter finds is expected (a
    /// call that runs too long is left out).</summary>
    static (LowModule, List<(string fn, double[] args, string expected)>) RandomModule(int seed, int count)
    {
        var m = new LowModule();
        var calls = new List<(string, double[], string)>();
        var r = new Random(seed);
        for (int i = 0; i < count; i++)
        {
            var f = RandomFunction(r, "r" + i);
            f.Order = m.Functions.Count;
            m.Functions.Add(f);
            f.Exports.Add(f.Name);
            foreach (var (a, b) in new[] { (0, 0), (1, 2), (7, -3), (r.Next(-50, 50), r.Next(-50, 50)) })
                if (Interpret(f, a, b, 20000) is int v) calls.Add((f.Name, new double[] { a, b }, v.ToString(CultureInfo.InvariantCulture)));
        }
        return (m, calls);
    }

    static LowFunction RandomFunction(Random r, string name)
    {
        var f = new LowFunction(name, new LowSig([VK.I32, VK.I32], [VK.I32]));
        var body = new Body { Stage = Stage.Low, Function = f };
        f.Body = body;
        body.Root = new Region { Kind = RegionKind.Root };
        body.Regions.Add(body.Root);
        int nb = r.Next(2, 12);
        var all = Enumerable.Range(0, nb).Select(i => new Block { Id = i, Region = body.Root }).ToList();
        var kind = new int[nb];
        // (the last block returns; a two-way branch's false edge and a switch's default go there once the fuel is spent)
        var exit = all[nb - 1];
        for (int i = 0; i < nb - 1; i++)
        {
            kind[i] = r.Next(10) switch { 0 => 0, 1 or 2 => 1, 3 or 4 or 5 or 6 => 2, _ => 3 };
            int Target() => r.Next(1, nb);
            switch (kind[i])
            {
                case 1: all[i].Succs.Add(all[Target()]); break;
                case 2: { var t = Target(); all[i].Succs.Add(all[t]); all[i].Succs.Add(r.Next(5) == 0 ? all[t] : r.Next(3) != 0 ? exit : all[Target()]); break; }
                case 3: { int k = r.Next(1, 5); for (int j = 0; j < k; j++) all[i].Succs.Add(all[Target()]); all[i].Succs.Add(exit); break; }
            }
        }
        // (the blocks the entry reaches)
        var live = new HashSet<Block> { all[0] };
        var work = new Stack<Block>([all[0]]);
        while (work.Count > 0) foreach (var s in work.Pop().Succs) if (live.Add(s)) work.Push(s);
        foreach (var b in all.Where(live.Contains)) { b.Id = body.Blocks.Count; body.Blocks.Add(b); body.Root.Blocks.Add(b); }
        foreach (var b in body.Blocks) foreach (var s in b.Succs) s.Preds.Add(b);
        var entry = body.Blocks[0];
        body.Args = [new Node { Op = Opc.Arg, Kind = VK.I32, I = 0, Id = body.NextId(), Block = entry }, new Node { Op = Opc.Arg, Kind = VK.I32, I = 1, Id = body.NextId(), Block = entry }];
        for (int i = 0; i < 4; i++) body.Vars.Add(new Var { Kind = VK.I32 });
        var idom = LowVerifier.Dominators(body);
        var children = body.Blocks.ToDictionary(b => b, _ => new List<Block>());
        foreach (var b in body.Blocks) if (b != entry) children[idom[b]].Add(b);
        var avail = new Dictionary<Block, List<Node>>();
        Node New(Block b, Opc op, VK k, params Node[] a)
        {
            var n = new Node { Op = op, Kind = k, A = a, Id = body.NextId(), Block = b };
            b.Code.Add(n);
            return n;
        }
        var order = new Stack<Block>([entry]);
        while (order.Count > 0)
        {
            var b = order.Pop();
            foreach (var c in children[b]) order.Push(c);
            var vals = b == entry ? new List<Node>(body.Args) : new List<Node>(avail[idom[b]]);
            if (b.Preds.Count > 0)
                for (int i = r.Next(0, 3); i > 0; i--)
                {
                    var p = new Node { Op = Opc.Phi, Kind = VK.I32, Id = body.NextId(), Block = b };
                    b.Phis.Add(p);
                    vals.Add(p);
                }
            if (b == entry)
            {
                New(b, Opc.VarSt, VK.Void, body.Args[0]).I = 0;
                var fuel0 = New(b, Opc.Const, VK.I32); fuel0.I = r.Next(5, 40);
                New(b, Opc.VarSt, VK.Void, fuel0).I = 3;
            }
            // (the fuel: one less in each block; ok while some is left)
            var fuel = New(b, Opc.VarLd, VK.I32); fuel.I = 3;
            var one = New(b, Opc.Const, VK.I32); one.I = 1;
            var less = New(b, Opc.Lo, VK.I32, fuel, one); less.L = LOp.I32Sub;
            New(b, Opc.VarSt, VK.Void, less).I = 3;
            var zero = New(b, Opc.Const, VK.I32);
            var ok = New(b, Opc.Lo, VK.I32, zero, less); ok.L = LOp.I32LtS;
            Node Pick() => vals[r.Next(vals.Count)];
            for (int i = r.Next(1, 7); i > 0; i--)
            {
                switch (r.Next(7))
                {
                    case 0: { var n = New(b, Opc.Const, VK.I32); n.I = r.Next(-5, 20); vals.Add(n); break; }
                    case 1: { var n = New(b, Opc.VarLd, VK.I32); n.I = r.Next(4); vals.Add(n); break; }
                    case 2: New(b, Opc.VarSt, VK.Void, Pick()).I = r.Next(3); break;
                    case 3: { var n = New(b, Opc.Select, VK.I32, Pick(), Pick(), Pick()); vals.Add(n); break; }
                    case 4: { var n = New(b, Opc.Lo, VK.I32, Pick()); n.L = LOp.I32Eqz; vals.Add(n); break; }
                    default:
                    {
                        var n = New(b, Opc.Lo, VK.I32, Pick(), Pick());
                        n.L = new[] { LOp.I32Add, LOp.I32Sub, LOp.I32Mul, LOp.I32Xor, LOp.I32And, LOp.I32LtS, LOp.I32Eq }[r.Next(7)];
                        vals.Add(n);
                        break;
                    }
                }
            }
            switch (b.Succs.Count == 0 ? 0 : b.Succs.Count == 1 ? 1 : b.Succs.Count == 2 && kind[all.IndexOf(b)] == 2 ? 2 : 3)
            {
                case 0: New(b, Opc.Ret, VK.Void, Pick()); break;
                case 1: New(b, Opc.Br, VK.Void); break;
                case 2:
                {
                    var no = New(b, Opc.Const, VK.I32);
                    New(b, Opc.BrIf, VK.Void, New(b, Opc.Select, VK.I32, Pick(), no, ok));
                    break;
                }
                default:
                {
                    var dflt = New(b, Opc.Const, VK.I32); dflt.I = -1;
                    New(b, Opc.Switch, VK.Void, New(b, Opc.Select, VK.I32, Pick(), dflt, ok));
                    break;
                }
            }
            avail[b] = vals;
        }
        foreach (var b in body.Blocks)
            foreach (var p in b.Phis)
                p.A = b.Preds.Select(q => avail[q][r.Next(avail[q].Count)]).ToArray();
        return f;
    }

    // ------------------------------------------------------------------ random nested code with exceptions

    /// <summary>Random functions of one i32 parameter written with the builder: an accumulator changed by arithmetic, ifs,
    /// blocks, loops (each turn takes one of the function's fuel, and a loop ends once it is spent), branches, two-way
    /// branches and branch tables to the labels around, throws of a kind that carries a value, calls of a function that
    /// throws for some values, and tries whose catches (by kind and of everything, with the exception's handle and
    /// without) go to blocks around the try, where the values change the accumulator and a handle may be thrown again.
    /// Each is called with a few arguments; what the interpreter finds (a value, or "throw") is expected.</summary>
    static (LowModule, List<(string fn, double[] args, string expected)>) RandomTryModule(int seed, int count)
    {
        var m = new LowModule();
        var calls = new List<(string, double[], string)>();
        var r = new Random(seed);
        var tag = new LowTag("exc", new LowSig([VK.I32], []));
        m.Tags.Add(tag);
        // thrower(x): x + 1, or a throw of x + 7 when x is a multiple of 5
        var thrower = m.AddFunction("thrower", new LowSig([VK.I32], [VK.I32]));
        {
            var b = new LowBuilder(thrower);
            b.Get(0); b.I32(5); b.Op(LOp.I32RemS); b.Op(LOp.I32Eqz);
            b.If(); b.Get(0); b.I32(7); b.Op(LOp.I32Add); b.Throw(tag); b.End();
            b.Get(0); b.I32(1); b.Op(LOp.I32Add);
            b.Finish();
        }
        for (int i = 0; i < count; i++)
        {
            var f = RandomTryFunction(r, m, "t" + i, tag, thrower);
            f.Exports.Add(f.Name);
            foreach (var a in new[] { 0, 1, 3, 4, r.Next(-100, 100), r.Next(-100, 100) })
            {
                int budget = 100000;
                string? got;
                try { got = Convert.ToString(Execute(f, [a], ref budget), CultureInfo.InvariantCulture); }
                catch (LowThrow) { got = "throw"; }
                catch (OutOfBudget) { got = null; }
                if (got != null) calls.Add((f.Name, new double[] { a }, got));
            }
        }
        return (m, calls);
    }

    static LowFunction RandomTryFunction(Random r, LowModule m, string name, LowTag tag, LowFunction thrower)
    {
        var f = m.AddFunction(name, new LowSig([VK.I32], [VK.I32]));
        var b = new LowBuilder(f);
        int acc = b.AddLocal(VK.I32), fuel = b.AddLocal(VK.I32);
        b.I32(r.Next(5, 40)); b.Set(fuel);
        b.Get(0); b.Set(acc);
        var labels = new List<Label>();
        void Cond() { b.Get(acc); b.I32(r.Next(1, 16)); b.Op(LOp.I32And); }
        void Seq(int depth) { for (int k = r.Next(1, 4); k > 0; k--) Stmt(depth); }
        void Stmt(int depth)
        {
            int pick = depth >= 4 ? r.Next(2) * 7 : r.Next(10);
            switch (pick)
            {
                case 0:
                    b.Get(acc); b.I32(r.Next(-9, 10)); b.Op(new[] { LOp.I32Add, LOp.I32Mul, LOp.I32Xor, LOp.I32Sub }[r.Next(4)]); b.Set(acc);
                    break;
                case 1:
                    Cond(); b.If(); labels.Add(null!); Seq(depth + 1);
                    if (r.Next(2) == 0) { b.Else(); Seq(depth + 1); }
                    labels.RemoveAt(labels.Count - 1); b.End();
                    break;
                case 2:
                {
                    var l = b.Block(); labels.Add(l); Seq(depth + 1); labels.RemoveAt(labels.Count - 1); b.End();
                    break;
                }
                case 3:
                {
                    var exit = b.Block(); var top = b.Loop();
                    labels.Add(exit); labels.Add(top);
                    b.Get(fuel); b.I32(1); b.Op(LOp.I32Sub); b.Set(fuel);
                    b.Get(fuel); b.I32(0); b.Op(LOp.I32LeS); b.BrIf(exit);
                    Seq(depth + 1);
                    Cond(); b.BrIf(top);
                    labels.RemoveRange(labels.Count - 2, 2);
                    b.End(); b.End();
                    break;
                }
                case 4:
                {
                    var targets = labels.Where(l => l != null).ToList();
                    if (targets.Count == 0) goto case 0;
                    var l = targets[r.Next(targets.Count)];
                    if (r.Next(3) == 0) b.Br(l); else { Cond(); b.BrIf(l); }
                    break;
                }
                case 5:
                {
                    var targets = labels.Where(l => l != null).ToList();
                    if (targets.Count == 0) goto case 0;
                    b.Get(acc); b.I32(3); b.Op(LOp.I32And);
                    b.BrTable(Enumerable.Range(0, r.Next(1, 4)).Select(_ => targets[r.Next(targets.Count)]).ToArray(), targets[r.Next(targets.Count)]);
                    break;
                }
                case 6:
                    Cond(); b.If(); b.Get(acc); b.Throw(tag); b.End();
                    break;
                case 7:
                    b.Get(acc); b.Call(thrower); b.Set(acc);
                    break;
                default:
                {
                    // a try: its catches' blocks around it (the first innermost), all inside the block after them
                    int n = r.Next(1, 3);
                    var kinds = Enumerable.Range(0, n).Select(_ => (byte)r.Next(4)).ToArray();
                    var done = b.Block();
                    var hb = new Label[n];
                    for (int i = n - 1; i >= 0; i--)
                        hb[i] = b.Block(kinds[i] switch { 0 => VK.I32, 1 => new[] { VK.I32, VK.Exn }, 2 => null, _ => VK.Exn });
                    b.TryTable(null, Enumerable.Range(0, n).Select(i => (kinds[i], kinds[i] < 2 ? tag : null, hb[i])).ToArray());
                    labels.Add(done);
                    Seq(depth + 1);
                    labels.RemoveAt(labels.Count - 1);
                    b.End();
                    b.Br(done);
                    for (int i = 0; i < n; i++)
                    {
                        b.End();
                        int e = -1;
                        if (kinds[i] is 1 or 3) { e = b.AddLocal(VK.Exn); b.Set(e); }
                        if (kinds[i] is 0 or 1) { b.Get(acc); b.Op(LOp.I32Add); b.Set(acc); }
                        else { b.Get(acc); b.I32(100); b.Op(LOp.I32Add); b.Set(acc); }
                        if (e >= 0) { Cond(); b.If(); b.Get(e); b.ThrowRef(); b.End(); }
                        b.Br(done);
                    }
                    b.End();
                    break;
                }
            }
        }
        Seq(0);
        b.Get(acc);
        b.Finish();
        return f;
    }

    sealed class LowThrow(LowTag tag, object[] values) : Exception
    {
        public readonly LowTag Tag = tag;
        public readonly object[] Values = values;
    }

    sealed class OutOfBudget : Exception;

    /// <summary>The low stage's meaning, for the random nested code's operations: the value returned, a LowThrow for an
    /// exception that leaves the function (a trap is one too), OutOfBudget when it runs more than so many blocks.</summary>
    static object Execute(LowFunction f, object[] args, ref int budget)
    {
        var body = f.Body!;
        var val = new Dictionary<Node, object>();
        for (int i = 0; i < args.Length; i++) val[body.Args[i]] = args[i];
        var vars = body.Vars.Select(v => v.Kind == VK.I32 ? (object)0 : null!).ToArray();
        Block b = body.Blocks[0];
        int predIndex = -1;
        LowThrow? caught = null;
        while (true)
        {
            if (--budget < 0) throw new OutOfBudget();
            if (predIndex >= 0)
            {
                var phiVals = b.Phis.Select(p => val[p.A[predIndex]]).ToList();
                for (int i = 0; i < b.Phis.Count; i++) val[b.Phis[i]] = phiVals[i];
            }
            int succ = -1;
            try
            {
                foreach (var n in b.Code)
                {
                    int A(int i) => (int)val[n.A[i]];
                    switch (n.Op)
                    {
                        case Opc.Const: val[n] = (int)n.I; break;
                        case Opc.CatchVal: val[n] = n.I < 0 ? caught! : caught!.Values[n.I]; break;
                        case Opc.VarLd: val[n] = vars[n.I]; break;
                        case Opc.VarSt: vars[n.I] = val[n.A[0]]; break;
                        case Opc.Select: val[n] = A(2) != 0 ? val[n.A[0]] : val[n.A[1]]; break;
                        case Opc.Call:
                        {
                            var g = (LowFunction)n.X!;
                            var res = Execute(g, n.A.Select(a => val[a]).ToArray(), ref budget);
                            if (n.HasValue) val[n] = res;
                            break;
                        }
                        case Opc.Lo:
                            val[n] = n.L switch
                            {
                                LOp.I32Eqz => A(0) == 0 ? 1 : 0,
                                LOp.I32Add => A(0) + A(1),
                                LOp.I32Sub => A(0) - A(1),
                                LOp.I32Mul => A(0) * A(1),
                                LOp.I32Xor => A(0) ^ A(1),
                                LOp.I32And => A(0) & A(1),
                                LOp.I32RemS => A(1) == 0 || A(0) == int.MinValue && A(1) == -1 ? throw new LowThrow(null!, []) : A(0) % A(1),
                                LOp.I32LeS => A(0) <= A(1) ? 1 : 0,
                                LOp.I32LtS => A(0) < A(1) ? 1 : 0,
                                LOp.I32Eq => A(0) == A(1) ? 1 : 0,
                                _ => throw new NotSupportedException(n.L.ToString()),
                            };
                            break;
                        case Opc.Ret: return n.A.Length == 0 ? 0 : val[n.A[0]];
                        case Opc.Throw: throw new LowThrow((LowTag)n.X!, n.A.Select(a => val[a]).ToArray());
                        case Opc.Rethrow: throw (LowThrow)val[n.A[0]];
                        case Opc.Unreachable: throw new LowThrow(null!, []);
                        case Opc.Br: succ = 0; break;
                        case Opc.BrIf: succ = A(0) != 0 ? 0 : 1; break;
                        case Opc.Switch: succ = (uint)A(0) < (uint)(b.Succs.Count - 1) ? A(0) : b.Succs.Count - 1; break;
                        default: throw new NotSupportedException(n.Op.ToString());
                    }
                }
            }
            catch (LowThrow e) when (e.Tag != null)
            {
                // (the first catch of the innermost try around that takes it; a catch's own code is outside its try)
                Region? to = null;
                for (var reg = b.Region; reg != null && to == null; reg = reg.Parent)
                    if (reg.Kind == RegionKind.Try) to = reg.Handlers.FirstOrDefault(h => h.Tag == null || h.Tag == e.Tag);
                if (to == null) throw;
                caught = e;
                b = to.Entry;
                predIndex = -1;
                continue;
            }
            var next = b.Succs[succ];
            int rank = b.Succs.Take(succ).Count(s => s == next);
            predIndex = -1;
            for (int i = 0, k = 0; i < next.Preds.Count; i++) if (next.Preds[i] == b && k++ == rank) { predIndex = i; break; }
            b = next;
        }
    }

    /// <summary>The low stage's meaning, for the random graphs' operations: the value returned, or null when the call
    /// runs more than so many blocks.</summary>
    static int? Interpret(LowFunction f, int a0, int a1, int maxBlocks)
    {
        var body = f.Body!;
        var val = new Dictionary<Node, int> { [body.Args[0]] = a0, [body.Args[1]] = a1 };
        var vars = new int[body.Vars.Count];
        Block b = body.Blocks[0];
        int predIndex = -1;
        for (int steps = 0; steps < maxBlocks; steps++)
        {
            if (predIndex >= 0)
            {
                var phiVals = b.Phis.Select(p => val[p.A[predIndex]]).ToList();
                for (int i = 0; i < b.Phis.Count; i++) val[b.Phis[i]] = phiVals[i];
            }
            int succ = -1;
            foreach (var n in b.Code)
            {
                int A(int i) => val[n.A[i]];
                switch (n.Op)
                {
                    case Opc.Const: val[n] = (int)n.I; break;
                    case Opc.VarLd: val[n] = vars[n.I]; break;
                    case Opc.VarSt: vars[n.I] = A(0); break;
                    case Opc.Select: val[n] = A(2) != 0 ? A(0) : A(1); break;
                    case Opc.Lo:
                        val[n] = n.L switch
                        {
                            LOp.I32Eqz => A(0) == 0 ? 1 : 0,
                            LOp.I32Add => A(0) + A(1),
                            LOp.I32Sub => A(0) - A(1),
                            LOp.I32Mul => A(0) * A(1),
                            LOp.I32Xor => A(0) ^ A(1),
                            LOp.I32And => A(0) & A(1),
                            LOp.I32LtS => A(0) < A(1) ? 1 : 0,
                            LOp.I32Eq => A(0) == A(1) ? 1 : 0,
                            _ => throw new NotSupportedException(n.L.ToString()),
                        };
                        break;
                    case Opc.Ret: return A(0);
                    case Opc.Br: succ = 0; break;
                    case Opc.BrIf: succ = A(0) != 0 ? 0 : 1; break;
                    case Opc.Switch: succ = (uint)A(0) < (uint)(b.Succs.Count - 1) ? A(0) : b.Succs.Count - 1; break;
                    default: throw new NotSupportedException(n.Op.ToString());
                }
            }
            var next = b.Succs[succ];
            int rank = b.Succs.Take(succ).Count(s => s == next);
            predIndex = -1;
            for (int i = 0, k = 0; i < next.Preds.Count; i++) if (next.Preds[i] == b && k++ == rank) { predIndex = i; break; }
            b = next;
        }
        return null;
    }

    /// <summary>A node script that validates the module, instantiates it with a shared memory and the imports, and runs
    /// each call: "ok" or "FAIL" with what it got. An expected "throw" is an exception out of the call.</summary>
    static string Runner(List<(string fn, double[] args, string expected)> calls)
    {
        var list = string.Join(",\n", calls.Select(x => $"  [{Quote(x.fn)}, [{string.Join(", ", x.args.Select(a => a.ToString("R", CultureInfo.InvariantCulture)))}], {Quote(x.expected)}]"));
        return $$"""
            import { readFileSync } from 'node:fs';
            const bytes = readFileSync(process.argv[2]);
            if (!WebAssembly.validate(bytes)) { console.log('invalid'); process.exit(1); }
            const memory = new WebAssembly.Memory({ initial: 256, maximum: 16384, shared: true });
            const { instance } = await WebAssembly.instantiate(bytes, { env: { memory, twice: (x) => 2 * x } });
            console.log('valid');
            const calls = [
            {{list}}
            ];
            for (const [fn, args, expected] of calls) {
              let got;
              try { got = String(instance.exports[fn](...args)); } catch (e) { got = 'throw'; }
              console.log((got === expected ? 'ok ' : 'FAIL ') + `${fn}(${args.join(', ')}) = ${got}` + (got === expected ? '' : `, expected ${expected}`));
            }
            """;
    }

    static string Quote(string s) => "'" + s.Replace("\\", "\\\\").Replace("'", "\\'") + "'";

    static LowFunction Text(LowModule m, string text, params string[] exports)
    {
        var f = LowText.Parse(text, m);
        f.Order = m.Functions.Count;
        m.Functions.Add(f);
        f.Exports.AddRange(exports.Length > 0 ? exports : [f.Name]);
        return f;
    }

    static (LowModule, List<(string, double[], string)>) Build()
    {
        var m = new LowModule();
        var calls = new List<(string fn, double[] args, string expected)>();
        void Expect(string fn, string expected, params double[] args) => calls.Add((fn, args, expected));

        Text(m, """
            func $add (i32 i32) -> (i32)
            b0 in r0:
              v0:i32 = arg 0
              v1:i32 = arg 1
              v2:i32 = lo I32Add v0 v1
              ret v2
            """);
        Expect("add", "5", 2, 3);
        Expect("add", "-1", 2, -3);

        // a tree of values: each used once, in order, or twice
        Text(m, """
            func $tree (i32 i32 i32) -> (i32)
            b0 in r0:
              v0:i32 = arg 0
              v1:i32 = arg 1
              v2:i32 = arg 2
              v3:i32 = lo I32Add v0 v1
              v4:i32 = lo I32Sub v0 v1
              v5:i32 = lo I32Mul v3 v4
              v6:i32 = const 3
              v7:i32 = lo I32Mul v2 v6
              v8:i32 = lo I32Sub v5 v7
              v9:i32 = lo I32Add v8 v8
              v10:i32 = lo I32Sub v2 v9
              ret v10
            """);
        static int Tree(int a, int b, int c) { int x = (a + b) * (a - b) - c * 3; return c - (x + x); }
        Expect("tree", Tree(5, 3, 10).ToString(CultureInfo.InvariantCulture), 5, 3, 10);
        Expect("tree", Tree(-4, 9, 2).ToString(CultureInfo.InvariantCulture), -4, 9, 2);

        // a loop with phis
        Text(m, """
            func $sum (i32) -> (i32)
            b0 in r0:
              v0:i32 = arg 0
              v1:i32 = const 0
              br b1
            b1 in r0 preds(b0,b2):
              v2:i32 = phi v1 v5
              v3:i32 = phi v1 v6
              v4:i32 = lo I32LtS v2 v0
              brif v4 b2 b3
            b2 in r0 preds(b1):
              v6:i32 = lo I32Add v3 v2
              v7:i32 = const 1
              v5:i32 = lo I32Add v2 v7
              br b1
            b3 in r0 preds(b1):
              ret v3
            """);
        Expect("sum", "0", 0);
        Expect("sum", "45", 10);

        // phis that swap (a, b) = (b, a), and that rotate (x, y, z) = (y, z, x)
        Text(m, """
            func $swapper (i32 i32 i32) -> (i32)
            b0 in r0:
              v0:i32 = arg 0
              v1:i32 = arg 1
              v2:i32 = arg 2
              v3:i32 = const 0
              v20:i32 = const 3
              br b1
            b1 in r0 preds(b0,b2):
              v4:i32 = phi v0 v5
              v5:i32 = phi v1 v4
              v6:i32 = phi v3 v8
              v13:i32 = phi v0 v14
              v14:i32 = phi v1 v15
              v15:i32 = phi v20 v13
              v7:i32 = lo I32LtS v6 v2
              brif v7 b2 b3
            b2 in r0 preds(b1):
              v9:i32 = const 1
              v8:i32 = lo I32Add v6 v9
              br b1
            b3 in r0 preds(b1):
              v10:i32 = const 100
              v11:i32 = lo I32Mul v4 v10
              v12:i32 = lo I32Add v11 v5
              v16:i32 = const 10000
              v17:i32 = lo I32Mul v13 v16
              v18:i32 = lo I32Add v12 v17
              v21:i32 = const 1000
              v22:i32 = lo I32Mul v14 v21
              v23:i32 = lo I32Add v18 v22
              ret v23
            """);
        static int Swapper(int a, int b, int n)
        {
            int x = a, y = b, z = 3;
            for (int i = 0; i < n; i++) { (a, b) = (b, a); (x, y, z) = (y, z, x); }
            return a * 100 + b + x * 10000 + y * 1000;
        }
        foreach (var n in new[] { 0, 1, 2, 3, 4, 5 }) Expect("swapper", Swapper(1, 2, n).ToString(CultureInfo.InvariantCulture), 1, 2, n);

        // fibonacci: (a, b) = (b, a + b)
        Text(m, """
            func $fib (i32) -> (i32)
            b0 in r0:
              v0:i32 = arg 0
              v1:i32 = const 0
              v2:i32 = const 1
              br b1
            b1 in r0 preds(b0,b2):
              v3:i32 = phi v1 v4
              v4:i32 = phi v2 v6
              v5:i32 = phi v0 v8
              brif v5 b2 b3
            b2 in r0 preds(b1):
              v6:i32 = lo I32Add v3 v4
              v7:i32 = const 1
              v8:i32 = lo I32Sub v5 v7
              br b1
            b3 in r0 preds(b1):
              ret v3
            """);
        Expect("fib", "0", 0);
        Expect("fib", "55", 10);
        Expect("fib", "6765", 20);

        // a switch: two edges to one target that set its phi apart, a target of its own, the default
        Text(m, """
            func $sw (i32) -> (i32)
            b0 in r0:
              v0:i32 = arg 0
              v1:i32 = const 100
              v2:i32 = const 200
              switch v0 b2 b2 b1 b3 b4
            b1 in r0 preds(b0):
              v3:i32 = const 300
              br b2
            b3 in r0 preds(b0):
              v4:i32 = const 7
              v5:i32 = lo I32Mul v0 v4
              br b2
            b4 in r0 preds(b0):
              v6:i32 = const -1
              ret v6
            b2 in r0 preds(b0,b0,b1,b3):
              v7:i32 = phi v1 v2 v3 v5
              v8:i32 = lo I32Add v7 v0
              ret v8
            """);
        Expect("sw", "100", 0);
        Expect("sw", "201", 1);
        Expect("sw", "302", 2);
        Expect("sw", "24", 3);
        Expect("sw", "-1", 4);
        Expect("sw", "-1", 99);
        Expect("sw", "-1", -5);

        // an irreducible loop: entered at either of its two blocks
        Text(m, """
            func $irr (i32 i32) -> (i32)
            b0 in r0:
              v0:i32 = arg 0
              v1:i32 = arg 1
              v2:i32 = const 0
              brif v0 b1 b2
            b1 in r0 preds(b0,b2):
              v3:i32 = phi v2 v8
              v4:i32 = phi v1 v9
              v5:i32 = const 1
              v6:i32 = lo I32Add v3 v5
              v7:i32 = lo I32Eqz v4
              brif v7 b3 b2
            b2 in r0 preds(b0,b1):
              v10:i32 = phi v2 v6
              v11:i32 = phi v1 v4
              v12:i32 = const 10
              v8:i32 = lo I32Add v10 v12
              v13:i32 = const 1
              v9:i32 = lo I32Sub v11 v13
              br b1
            b3 in r0 preds(b1):
              ret v6
            """);
        static int Irr(int start, int n)
        {
            int acc = 0;
            bool inA = start != 0;
            while (true)
            {
                if (inA) { acc += 1; if (n == 0) return acc; inA = false; }
                else { acc += 10; n -= 1; inA = true; }
            }
        }
        foreach (var (s, n) in new[] { (1, 0), (1, 2), (0, 1), (0, 3), (1, 5) }) Expect("irr", Irr(s, n).ToString(CultureInfo.InvariantCulture), s, n);

        // exceptions: a throw of a kind that carries a value, a catch that takes it and its handle and rethrows it, a
        // catch of every exception around that
        Text(m, """
            func $thrower (i32) -> (i32)
            b0 in r0:
              v0:i32 = arg 0
              v1:i32 = const 0
              v2:i32 = lo I32LtS v0 v1
              brif v2 b1 b2
            b1 in r0 preds(b0):
              throw $exc v0
            b2 in r0 preds(b0):
              ret v0
            """);
        Text(m, """
            func $catcher (i32) -> (i32)
              region r1 try in r0
              region r2 catch of r1 tag $exc ref in r0
            b0 in r0:
              v0:i32 = arg 0
              br b1
            b1 in r1 preds(b0):
              v1:i32 = call $thrower v0
              v2:i32 = const 2
              v3:i32 = lo I32Mul v1 v2
              br b4
            b2 in r2:
              v4:i32 = catch 0
              v5:exn = catch -1
              v6:i32 = const -42
              v7:i32 = lo I32Eq v4 v6
              brif v7 b3 b5
            b3 in r2 preds(b2):
              rethrow v5
            b5 in r2 preds(b2):
              v8:i32 = const 1000
              v9:i32 = lo I32Add v4 v8
              br b4
            b4 in r0 preds(b1,b5):
              v10:i32 = phi v3 v9
              ret v10
            """);
        Text(m, """
            func $outer (i32) -> (i32)
              region r1 try in r0
              region r2 catch of r1 in r0
            b0 in r0:
              v0:i32 = arg 0
              br b1
            b1 in r1 preds(b0):
              v1:i32 = call $catcher v0
              ret v1
            b2 in r2:
              v2:i32 = const -1
              ret v2
            """);
        Expect("catcher", "10", 5);
        Expect("catcher", "997", -3);
        Expect("catcher", "throw", -42);
        Expect("outer", "10", 5);
        Expect("outer", "997", -3);
        Expect("outer", "-1", -42);
        Expect("thrower", "throw", -1);

        // a value only the catch reads: live all through the try, its local shared with none set there
        Text(m, """
            func $exlive (i32) -> (i32)
              var i32
              region r1 try in r0
              region r2 catch of r1 tag $exc in r0
            b0 in r0:
              v0:i32 = arg 0
              varst 0 v0
              v1:i32 = const 1000
              v2:i32 = lo I32Add v0 v1
              br b1
            b1 in r1 preds(b0):
              v3:i32 = const 5
              v4:i32 = lo I32Mul v0 v3
              v5:i32 = lo I32Add v4 v4
              v6:i32 = call $thrower v5
              ret v6
            b2 in r2:
              v7:i32 = catch 0
              v8:i32 = lo I32Add v2 v7
              ret v8
            """);
        Expect("exlive", "20", 2);
        Expect("exlive", "967", -3);

        // a loop around a try whose catch goes back to the loop's head; a try inside a catch
        Text(m, """
            func $retry (i32) -> (i32)
              region r1 try in r0
              region r2 catch of r1 tag $exc in r0
              region r3 try in r2
              region r4 catch of r3 in r2
            b0 in r0:
              v0:i32 = arg 0
              v1:i32 = const 0
              br b1
            b1 in r0 preds(b0,b3,b6):
              v2:i32 = phi v0 v5 v11
              v3:i32 = phi v1 v6 v6
              br b2
            b2 in r1 preds(b1):
              v4:i32 = call $thrower v2
              v20:i32 = lo I32Add v4 v3
              ret v20
            b3 in r2:
              v12:i32 = catch 0
              v7:i32 = const 3
              v5:i32 = lo I32Add v12 v7
              v8:i32 = const 1
              v6:i32 = lo I32Add v3 v8
              v13:i32 = const -2
              v14:i32 = lo I32Eq v12 v13
              brif v14 b5 b1
            b5 in r3 preds(b3):
              v15:i32 = call $thrower v13
              ret v15
            b6 in r4:
              v11:i32 = const 50
              br b1
            """);
        // retry(-7): -7 throws, -4 throws, -1 throws, 2: 2 + 3 tries = 5
        Expect("retry", "5", -7);
        Expect("retry", "9", 9);
        // retry(-5): -5 throws -> -2 throws, and its catch's try throws again: 50 + 2 = 52
        Expect("retry", "52", -5);

        // a try around a loop around a try: the inner catch takes another kind, the outer one this; ways out of both
        // tries at once, out of the inner one only, and of the outer one from its loop's head
        Text(m, """
            func $multi (i32) -> (i32)
              region r1 try in r0
              region r2 try in r1
              region r3 catch of r2 tag $other in r1
              region r4 catch of r1 tag $exc in r0
            b0 in r0:
              v0:i32 = arg 0
              v1:i32 = const 0
              br b1
            b1 in r1 preds(b0,b4):
              v2:i32 = phi v1 v5
              v3:i32 = lo I32LtS v2 v0
              brif v3 b2 b6
            b2 in r2 preds(b1):
              v6:i32 = const 3
              v7:i32 = lo I32Sub v6 v2
              v8:i32 = call $thrower v7
              v9:i32 = const 10
              v10:i32 = lo I32Eq v0 v9
              brif v10 b7 b4
            b4 in r1 preds(b2,b3):
              v11:i32 = const 1
              v5:i32 = lo I32Add v2 v11
              br b1
            b3 in r3:
              v12:i32 = catch 0
              br b4
            b6 in r0 preds(b1):
              v13:i32 = const 10
              v14:i32 = lo I32Mul v2 v13
              ret v14
            b7 in r0 preds(b2):
              v15:i32 = const 77
              ret v15
            b5 in r4:
              v16:i32 = catch 0
              v17:i32 = const 500
              v18:i32 = lo I32Add v16 v17
              ret v18
            """);
        Expect("multi", "0", 0);
        Expect("multi", "30", 3);
        Expect("multi", "499", 6);
        Expect("multi", "77", 10);

        // the builder: blocks, loops, ifs with results, branches to labels, a branch table
        {
            var f = m.AddFunction("collatz", new LowSig([VK.I32], [VK.I32]));
            f.Exports.Add("collatz");
            var b = new LowBuilder(f);
            int s = b.AddLocal(VK.I32);
            var exit = b.Block();
            var top = b.Loop();
            b.Get(0); b.I32(1); b.Op(LOp.I32Eq); b.BrIf(exit);
            b.Get(0); b.I32(1); b.Op(LOp.I32And);
            b.If(VK.I32);
            b.Get(0); b.I32(3); b.Op(LOp.I32Mul); b.I32(1); b.Op(LOp.I32Add);
            b.Else();
            b.Get(0); b.I32(1); b.Op(LOp.I32ShrU);
            b.End();
            b.Set(0);
            b.Get(s); b.I32(1); b.Op(LOp.I32Add); b.Set(s);
            b.Br(top);
            b.End();
            b.End();
            b.Get(s);
            b.Finish();
        }
        Expect("collatz", "0", 1);
        Expect("collatz", "111", 27);
        {
            var f = m.AddFunction("classify", new LowSig([VK.I32], [VK.I32]));
            f.Exports.Add("classify");
            var b = new LowBuilder(f);
            var lc = b.Block(); var lb = b.Block(); var la = b.Block();
            b.Get(0); b.BrTable([la, lb, la], lc);
            b.End(); b.I32(10); b.Return();
            b.End(); b.I32(20); b.Return();
            b.End(); b.I32(30);
            b.Finish();
        }
        Expect("classify", "10", 0);
        Expect("classify", "20", 1);
        Expect("classify", "10", 2);
        Expect("classify", "30", 3);

        // the builder's try: a catch of the kind to a block whose result is the value carried
        var exc = m.Tags.First(t => t.Name == "exc");
        {
            var f = m.AddFunction("safediv", new LowSig([VK.I32, VK.I32], [VK.I32]));
            f.Exports.Add("safediv");
            var b = new LowBuilder(f);
            var caught = b.Block(VK.I32);
            b.TryTable(null, (0, exc, caught));
            b.Get(1); b.Op(LOp.I32Eqz); b.If(); b.Get(0); b.Throw(exc); b.End();
            b.Get(0); b.Get(1); b.Op(LOp.I32DivS); b.Return();
            b.End();
            b.I32(0);
            b.End();
            b.I32(-1000); b.Op(LOp.I32Add);
            b.Finish();
        }
        Expect("safediv", "3", 7, 2);
        Expect("safediv", "-993", 7, 0);

        // calls: imported, indirect through the table, a global, loads, stores and an atomic add
        var twice = m.AddImport("env", "twice", "twice", new LowSig([VK.I32], [VK.I32]));
        var counter = new LowGlobal("counter", VK.I32, true, 0);
        m.Globals.Add(counter);
        var addF = m.Functions.First(x => x.Name == "add");
        {
            var f = m.AddFunction("memory_ops", new LowSig([VK.I32, VK.I32], [VK.I32]));
            f.Exports.Add("memory_ops");
            var b = new LowBuilder(f);
            // (its lines: memory.cs 10 and 11; the import's call is in code inlined from a frame of its own)
            m.Files.Add("memory.cs");
            m.Positions.Add(new SourcePos(0, 10));
            m.Positions.Add(new SourcePos(0, 11));
            b.CurrentPos = 0;
            b.CurrentInl = m.InlineScope(0, new LowFunction("helper", new LowSig([], [])) { FrameName = "Program.Helper()", ProgramCode = true }, 0);
            // [a + 8] = twice(v); counter += [a + 8]; atomic [a + 12] += v; [a + 16]:i64 = v * 2^32
            b.Get(0); b.Get(1); b.Call(twice); b.Store(LOp.I32Store, 8);
            b.CurrentPos = 1; b.CurrentInl = 0;
            b.GGet(counter); b.Get(0); b.Load(LOp.I32Load, 8); b.Op(LOp.I32Add); b.GSet(counter);
            b.Get(0); b.Get(1); b.Emit(LOp.I32AtomicRmwAdd, 12); b.Drop();
            b.Get(0); b.Get(1); b.Op(LOp.I64ExtendI32S); b.I64(32); b.Op(LOp.I64Shl); b.Store(LOp.I64Store, 16);
            // counter + [a + 12] + ([a + 16]:i64 >> 32) + add(1, 2) through the table
            b.GGet(counter); b.Get(0); b.Load(LOp.I32Load, 12); b.Op(LOp.I32Add);
            b.Get(0); b.Load(LOp.I64Load, 16); b.I64(32); b.Op(LOp.I64ShrS); b.Op(LOp.I32WrapI64); b.Op(LOp.I32Add);
            b.I32(1); b.I32(2); b.I32Fn(m, addF); b.CallIndirect(addF.Sig); b.Op(LOp.I32Add);
            b.Finish();
        }
        // first call at 1024 with 5: counter 10, [1036] 5, i64 5 -> 10 + 5 + 5 + 3; second with 1: counter 12, [1036] 6
        Expect("memory_ops", "23", 1024, 5);
        Expect("memory_ops", "22", 1024, 1);

        // f64, and v128 (a square root through both lanes)
        {
            var f = m.AddFunction("hyp", new LowSig([VK.F64, VK.F64], [VK.F64]));
            f.Exports.Add("hyp");
            var b = new LowBuilder(f);
            b.Get(0); b.Get(0); b.Op(LOp.F64Mul); b.Get(1); b.Get(1); b.Op(LOp.F64Mul); b.Op(LOp.F64Add);
            b.Op(LOp.F64x2Splat); b.Op(LOp.F64x2Sqrt); b.Emit(LOp.F64x2ExtractLane, 0);
            b.F64(0.5); b.Op(LOp.F64Add);
            b.Finish();
        }
        Expect("hyp", "5.5", 3, 4);
        {
            // a v128 value used twice: in a local of its own
            var f = m.AddFunction("vtwice", new LowSig([VK.F64], [VK.F64]));
            f.Exports.Add("vtwice");
            var b = new LowBuilder(f);
            int v = b.AddLocal(VK.V128);
            b.Get(0); b.Op(LOp.F64x2Splat); b.Op(LOp.F64x2Sqrt); b.Tee(v); b.Emit(LOp.F64x2ExtractLane, 0);
            b.Get(v); b.Emit(LOp.F64x2ExtractLane, 1); b.Op(LOp.F64Mul);
            b.Finish();
        }
        Expect("vtwice", "9", 9);
        m.FinishBodies();
        return (m, calls);
    }
}
