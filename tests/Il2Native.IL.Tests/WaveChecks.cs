using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Text;
using Internal.TypeSystem;
using Il2Native.IL.Cache;
using Il2Native.IL.Ir;
using Il2Native.IL.Types;
using Il2Native.IL.Ir;

namespace Il2Native.IL.Tests;

/// <summary>Group `parallel`, tests 545-547: SymbolLog's buffering
/// (stand-ins, ApplyTo in request order, Patch failing loudly) and LoweringWaves (a wave's module state and bodies equal
/// the serial loop's; growth of a guarded set is reported and counted), on a fake compiler (Book) and a fake lowering that
/// makes every kind of request. Nothing here touches IlCompiler: the waves have no caller until one lowering.</summary>
static class WaveChecks
{
    public static void Run(Checks c, string fw)
    {
        var ctx = new IlContext(TestConfiguration.Browser32);
        ctx.AddAssemblies(Directory.GetFiles(fw, "*.dll"));
        ctx.SetCoreLib();
        var sys = ctx.SystemModule!;
        var types = new TypeDesc[] { ctx.GetWellKnownType(WellKnownType.String), ctx.GetWellKnownType(WellKnownType.Object),
            ctx.GetWellKnownType(WellKnownType.Int32), ctx.GetWellKnownType(WellKnownType.Array), ctx.GetWellKnownType(WellKnownType.Exception) };
        var methods = types.SelectMany(t => t.GetMethods().Take(6)).ToArray();
        var x = new Fake(types, methods);

        c.Section("parallel: SymbolLog stand-ins and Patch (545)");
        // (one method lowered against the real symbols, and buffered then applied: the same body, the same compiler state)
        var b1 = new Book(); var f1 = x.Lower(3, b1, b1.MethodFn(3));
        var b2 = new Book(); var log = new SymbolLog(b2, buffer: true); var f2 = x.Lower(3, log, b2.MethodFn(3));
        bool untouched = b2.Log.Count == 0;
        log.ApplyTo(b2); log.Patch(f2);
        c.True("545a a buffering log sends nothing to the compiler before ApplyTo", untouched);
        c.Eq("545b ApplyTo replays the requests in their order (the compiler's state is the serial one)", string.Join("\n", b2.Log), string.Join("\n", b1.Log));
        c.Eq("545c Patch turns the stand-ins into the real objects and numbers (the body and its own functions)", b2.Dump(f2), b1.Dump(f1));
        var b3 = new Book(); var rec = new SymbolLog(b3, buffer: false); var f3 = x.Lower(3, rec, b3.MethodFn(3));
        c.True("545d a recording log answers at once and keeps every request", b3.Dump(f3) == b1.Dump(f1) && rec.Count > 0 && string.Join("\n", b3.Log) == string.Join("\n", b1.Log));
        c.True("545e Patch before ApplyTo fails", Throws(() => { var b = new Book(); var l = new SymbolLog(b, true); var f = x.Lower(1, l, b.MethodFn(1)); l.Patch(f); }));
        c.True("545f a request after ApplyTo fails", Throws(() => { var b = new Book(); var l = new SymbolLog(b, true); x.Lower(1, l, b.MethodFn(1)); l.ApplyTo(b); l.TypeId(types[0]); }));
        c.True("545g Patch fails on a negative type id that is no stand-in of the log", Throws(() =>
        {
            var b = new Book(); var l = new SymbolLog(b, true); var f = x.Lower(1, l, b.MethodFn(1));
            new LowBuilder(f).Tid(-12345); l.ApplyTo(b); l.Patch(f);
        }));
        c.True("545h Patch fails on another method's stand-in address", Throws(() =>
        {
            var b = new Book(); var other = new SymbolLog(b, true); var a = other.Literal("theirs");
            var l = new SymbolLog(b, true); var f = x.Lower(1, l, b.MethodFn(1));
            new LowBuilder(f).I32Addr(a); l.ApplyTo(b); l.Patch(f);
        }));
        c.True("545i Patch fails on an unmarked position or inline scope", Throws(() =>
        {
            var b = new Book(); var l = new SymbolLog(b, true); var f = x.Lower(1, l, b.MethodFn(1));
            { var lb = new LowBuilder(f); lb.I32(0).Pos = -7; lb.Drop(); } l.ApplyTo(b); l.Patch(f);
        }) && Throws(() =>
        {
            var b = new Book(); var l = new SymbolLog(b, true); var f = x.Lower(1, l, b.MethodFn(1));
            { var lb = new LowBuilder(f); lb.I32(0).Scope = -3; lb.Drop(); } l.ApplyTo(b); l.Patch(f);
        }));
        c.True("545j Patch fails on a table slot stand-in of another log", Throws(() =>
        {
            var b = new Book(); var other = new SymbolLog(b, true); var g = b.Generated(new SymbolKey(SymbolKind.Part, null, null, "p0"));
            int slot = other.TableSlot(g);
            var l = new SymbolLog(b, true); var f = x.Lower(1, l, b.MethodFn(1));
            new LowBuilder(f).I32(slot).X = g; l.ApplyTo(b); l.Patch(f);
        }));

        c.Section("parallel: a lowering wave equals the serial loop (546)");
        using var ex = new ParallelImportExecutor(4) { ParallelFrom = 1 };
        int n = 48, runs = 5, same = 0;
        var queue = Enumerable.Range(0, n).ToArray();
        var serial = new Book();
        var serialFns = queue.Select(k => x.Lower(k, serial, serial.MethodFn(k))).ToArray();
        string serialDump = serial.State(serialFns);
        var stats = new LoweringWaves.Stats();
        for (int r = 0; r < runs; r++)
        {
            var book = new Book();
            var fns = new LowFunction[n];
            var res = LoweringWaves.Run(queue, _ => book, (k, s) => fns[k] = x.Lower(k, s, book.MethodFn(k)), ex, stats);
            if (res.Parallel && !res.Grew && book.State(fns) == serialDump) same++;
            else if (r == 0) c.Info("first difference: " + FirstDiff(book.State(fns), serialDump));
        }
        c.Info($"{n} methods, {serial.Log.Count} compiler events each run; {stats}");
        c.Eq($"546a every one of {runs} waves on 4 threads leaves the compiler and the bodies as the serial loop does", same, runs);
        var serialStats = new LoweringWaves.Stats();
        var sb = new Book(); var sfns = new LowFunction[n];
        LoweringWaves.Run(queue, _ => sb, (k, s) => sfns[k] = x.Lower(k, s, sb.MethodFn(k)), SerialImportExecutor.Instance, serialStats);
        c.True("546b with a serial executor the wave is today's loop (no log)", serialStats.SerialWaves == 1 && sb.State(sfns) == serialDump);

        c.Section("parallel: a guarded set that grows in a wave falls back (547)");
        var grown = new ConcurrentBag<int>();
        var guard = new LoweringWaves.Guard(() => [grown.Count]);
        var gstats = new LoweringWaves.Stats();
        var gb = new Book();
        var quiet = LoweringWaves.Run(queue, _ => gb, (k, s) => x.Lower(k, s, gb.MethodFn(k)), ex, gstats, guard);
        var gb2 = new Book();
        var loud = LoweringWaves.Run(queue, _ => gb2, (k, s) => { if (k == 17) grown.Add(k); return x.Lower(k, s, gb2.MethodFn(k)); }, ex, gstats, guard);
        c.True("547a a wave whose guarded counts do not change reports no growth", !quiet.Grew);
        c.True("547b a wave in which a guarded set grows says so, for the caller to lower that pass serially", loud.Grew);
        c.Eq("547c every fallback is counted (once here)", gstats.Fallbacks, 1);
    }

    static bool Throws(Action a) { try { a(); return false; } catch (InvalidOperationException) { return true; } }

    static string FirstDiff(string a, string b)
    {
        var la = a.Split('\n'); var lb = b.Split('\n');
        for (int i = 0; i < Math.Min(la.Length, lb.Length); i++) if (la[i] != lb[i]) return $"line {i}: '{la[i]}' vs '{lb[i]}'";
        return $"lengths {la.Length} vs {lb.Length}";
    }

    /// <summary>A fake lowering: for method k, a fixed pseudo-random sequence of every kind of request, emitted the way
    /// FunctionLowering emits each kind (type ids with Tid, table constants marked by the function, addresses with
    /// I32Addr, positions and scopes in Pos/Inl, OwnFunctions filled and referenced).</summary>
    sealed class Fake(TypeDesc[] types, MethodDesc[] methods)
    {
        static readonly LowSig s_ft = new([VK.I32], [VK.I32]);

        public LowFunction Lower(int k, ISymbols s, LowFunction fn)
        {
            var e = new LowBuilder(fn);
            var rnd = new Random(k * 7919 + 1);
            var me = methods[k % methods.Length];
            for (int j = 0; j < 40; j++)
            {
                switch (rnd.Next(12))
                {
                    case 0: e.Call(s.Function(methods[rnd.Next(methods.Length)])); break;
                    case 1: e.Tid(s.TypeId(types[rnd.Next(types.Length)])); break;
                    case 2: { var g = s.Generated(new SymbolKey(SymbolKind.Part, null, null, "p" + rnd.Next(6))); int slot = s.TableSlot(g); e.I32(slot).X = g; e.Drop(); break; }
                    case 3: e.I32Addr(s.Literal("lit" + rnd.Next(8))); break;
                    case 4: { int p = s.Position(me, rnd.Next(30)); int inl = s.InlineScope(new InlineFrame(methods[rnd.Next(methods.Length)], j, null), me); var ins = e.I32(0); ins.Pos = p; ins.Scope = inl; e.Drop(); break; }
                    case 5: e.GGet(s.Global(new SymbolKey(SymbolKind.Global, null, null, "g" + rnd.Next(3)))); break;
                    case 6:
                    {
                        var own = s.OwnFunction($"filter{k}_{j}", s_ft);
                        var oe = new LowBuilder(own);
                        oe.Call(s.Function(methods[rnd.Next(methods.Length)])); oe.Tid(s.TypeId(types[rnd.Next(types.Length)]));
                        own.FrameName = "frame " + k;
                        e.Call(own);
                        break;
                    }
                    case 7:
                    {
                        s.Note(NoteKind.IlLiteral, "text" + rnd.Next(5));
                        var target = s.Function(methods[rnd.Next(methods.Length)]);
                        s.Note(NoteKind.StableStatic, (target, (FieldDesc?)null, s.Literal("slot" + rnd.Next(3))));
                        break;
                    }
                    case 8: e.I32Addr(s.LinkSite("site" + rnd.Next(3))); break;
                    case 9: s.Constructed(types[rnd.Next(types.Length)]); s.Warn("w" + rnd.Next(2), "message", me, j); break;
                    case 10: e.I32Addr(s.EhSite([(types[rnd.Next(types.Length)], null, rnd.Next(2) == 0)])); break;
                    case 11: e.Call(s.Dispatch(methods[rnd.Next(methods.Length)])); e.Call(s.Variant(me, default)); break;
                }
            }
            return fn;
        }
    }

    /// <summary>A fake compiler: makes each symbol on first request and numbers it in request order, as IlCompiler does;
    /// LinkSite, EhSite and Position hand out a new number on every call (the non-idempotent kinds). Every event goes to
    /// Log, so two Books are equal exactly when they saw the same calls in the same order.</summary>
    sealed class Book : ISymbols
    {
        public readonly List<string> Log = [];
        readonly Dictionary<string, LowFunction> _fns = [];
        readonly Dictionary<TypeDesc, int> _ids = [];
        readonly Dictionary<LowFunction, int> _slots = new(ReferenceEqualityComparer.Instance);
        readonly Dictionary<string, IAddress> _addrs = [];
        readonly Dictionary<string, LowGlobal> _globals = [];
        readonly Dictionary<string, int> _scopes = [];
        readonly Dictionary<int, LowFunction> _methodFns = [];
        public readonly List<LowFunction> Own = [];
        int _next;
        static readonly LowSig s_ft = new([VK.I32], [VK.I32]);

        public LowFunction MethodFn(int k)
        {
            lock (_methodFns)
            {
                if (!_methodFns.TryGetValue(k, out var f)) _methodFns[k] = f = new LowFunction("method " + k, s_ft);
                return f;
            }
        }

        LowFunction Fn(string key) { if (!_fns.TryGetValue(key, out var f)) { _fns[key] = f = new LowFunction(key, s_ft); Log.Add("make " + key); } return f; }
        public LowFunction Function(MethodDesc m) => Fn("fn " + m);
        public LowFunction Variant(MethodDesc m, Il2Native.IL.Memory.Variant v) => Fn("variant " + m + " " + v);
        public LowFunction Dispatch(MethodDesc slot) => Fn("dispatch " + slot);
        public LowFunction GuardFallback(MethodDesc slot, TypeDesc[] tested) => Fn("guard " + slot + " " + string.Join(",", tested.Select(t => t.ToString())));
        public LowFunction Generated(SymbolKey key) => Fn("gen " + key.Kind + " " + key.Extra);
        public LowFunction OwnFunction(string name, LowSig type) { var f = new LowFunction(name, type); Own.Add(f); Log.Add("own " + name); return f; }
        public int TypeId(TypeDesc t) { if (!_ids.TryGetValue(t, out int id)) { _ids[t] = id = 100 + _ids.Count; Log.Add($"type {t} = {id}"); } return id; }
        public void Constructed(TypeDesc t) => Log.Add("constructed " + t);
        IAddress Addr(string key) { if (!_addrs.TryGetValue(key, out var a)) { _addrs[key] = a = new FixedAddress(1000 + _addrs.Count); Log.Add($"{key} at {a.Address}"); } return a; }
        public IAddress Literal(string s) => Addr("literal " + s);
        public IAddress StaticAddress(TypeDesc owner, int block) => Addr("static " + owner + " " + block);
        public IAddress? Data(SymbolKey key) => null;
        public LowGlobal Global(SymbolKey key) { if (!_globals.TryGetValue(key.Extra!, out var g)) { _globals[key.Extra!] = g = new LowGlobal("global " + key.Extra, VK.I32, true, 0); Log.Add("make " + g.Name); } return g; }
        public int TableSlot(LowFunction f) { if (!_slots.TryGetValue(f, out int s)) { _slots[f] = s = _slots.Count; Log.Add($"slot {f.Name} = {s}"); } return s; }
        public IAddress LinkSite(string description) { var a = new FixedAddress(5000 + _next++); Log.Add($"link site {description} at {a.Address}"); return a; }
        public IAddress EhSite(IReadOnlyList<(TypeDesc? Type, LowFunction? Filter, bool OnePass)> clauses)
        { var a = new FixedAddress(7000 + _next++); Log.Add($"eh site {string.Join(",", clauses.Select(cl => $"{cl.Type}/{cl.Filter?.Name}/{cl.OnePass}"))} at {a.Address}"); return a; }
        public int Position(MethodDesc m, int ilOffset) { int p = _next++; Log.Add($"position {m}+{ilOffset} = {p}"); return p; }
        public int InlineScope(InlineFrame? frame, MethodDesc bodyMethod)
        { var key = frame + " in " + bodyMethod; if (!_scopes.TryGetValue(key, out int s)) { _scopes[key] = s = 1 + _scopes.Count; Log.Add($"scope {key} = {s}"); } return s; }
        public void Note(NoteKind kind, object? a = null, object? b = null, int i = 0) => Log.Add($"note {kind} {Show(a)} {Show(b)} {i}");
        public void Warn(string id, string message, MethodDesc? at, int ilOffset) => Log.Add($"warn {id} {message} {at}+{ilOffset}");

        static string Show(object? o) => o switch
        {
            null => "-",
            LowFunction f => "fn:" + f.Name,
            IAddress a => "@" + a.Address,
            ITuple t => "(" + string.Join(", ", Enumerable.Range(0, t.Length).Select(i => Show(t[i]))) + ")",
            _ => o.ToString()!,
        };

        public string Dump(LowFunction f)
        {
            var sb = new StringBuilder();
            void One(LowFunction g)
            {
                sb.Append("function ").Append(g.Name).Append(" frame ").Append(g.FrameName).Append('\n');
                g.Builder?.Finish();
                if (g.Body != null)
                foreach (var ins in g.Body.Nodes())
                    sb.Append("  ").Append(ins.Op == Opc.Lo ? ins.L.ToString() : ins.Op.ToString()).Append(' ').Append(ins.I).Append(' ').Append(Show(ins.X switch { TypeIdRef tr => "type#" + tr.Id, LowGlobal gl => gl.Name, var r => r }))
                      .Append(" pos ").Append(ins.Pos).Append(" inl ").Append(ins.Scope).Append('\n');
            }
            One(f);
            if (f.Body != null) foreach (var ins in f.Body.Nodes()) if (ins.X is LowFunction w && Own.Contains(w)) One(w);
            return sb.ToString();
        }

        public string State(IEnumerable<LowFunction> fns) => string.Join("\n", Log) + "\n----\n" + string.Concat(fns.Select(Dump));
    }
}
