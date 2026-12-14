#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;

namespace Il2Native.IL.Ir;

/// <summary>A branch target of <see cref="LowBuilder"/>'s nested constructs: the end of a block, if or try, or the head
/// of a loop.</summary>
public sealed class Label
{
    public string Name = "";
    internal Block Target = null!;
    internal bool IsLoop;
    /// <summary>The variables that carry the construct's results to its end.</summary>
    internal int[] Results = [];
    /// <summary>A label of the graph itself (LowBuilder.FreeLabel), not of a construct: its block is wherever Place puts it.</summary>
    internal bool Free, Placed;
    public override string ToString() => Name;
}

/// <summary>Builds a body of the low stage (SPEC 2: the IR's final stage). Lowering writes each operation's code with
/// it as a sequence of operands and operations (a value is pushed, an operation takes its operands from the values
/// pushed last and pushes its own), and with nested blocks, loops, ifs and trys whose branches name their labels; what it
/// builds is the graph of blocks in SSA form: every operation a node whose operands are the nodes that made them,
/// every branch a terminator, every try a region with its catches. A construct's results and the function's locals are
/// the body's variables (VarLd, VarSt; parameters too, stored at entry). Nothing of the target is in it: a back end
/// finds its own structure, locals and encoding for the graph.
///
/// The body is complete when the function is finished (<see cref="Finish"/>, or <see cref="LowModule.FinishBodies"/>
/// for every function still open): a function that falls off its end returns the values pushed last, and the blocks no
/// path reaches are taken out.</summary>
public sealed class LowBuilder
{
    public readonly LowFunction Fn;
    public readonly Body Body;
    /// <summary>The source position (LowModule.Positions) and the inlined call (LowModule.InlineScopes) the nodes made now
    /// have.</summary>
    public int CurrentPos = -1;
    public int CurrentInl;
    /// <summary>IL2NATIVE_COUNT_RC: reference values pushed since the last operation (Node.Probes).</summary>
    public int PendingProbes;
    /// <summary>The call built last.</summary>
    public Node? LastCall;
    /// <summary>IL2NATIVE_COUNT_RC: the cause the next count call gets (0: its own).</summary>
    public ushort NextCountCause;

    enum Kind : byte { Func, Block, Loop, If, Try }

    sealed class Frame
    {
        public Kind Kind;
        public Label Label = null!;
        public int Height;
        public bool Dead;
        /// <summary>An if's false branch (null once Else has started it, or for no if).</summary>
        public Block? Else;
        public bool HadElse;
        /// <summary>A try's region, and the region around the construct.</summary>
        public Region? Region;
        public Region Outer = null!;
        public VK[] ResultKinds = [];
        /// <summary>A loop's end (made on demand: its code falls through to it).</summary>
        public Block? LoopEnd;
    }

    readonly List<Node> _stack = [];
    readonly List<Frame> _frames = [];
    Block _cur;
    Region _region;
    bool _finished;

    public LowBuilder(LowFunction fn)
    {
        Fn = fn;
        if (fn.Body != null && fn.Body.Stage == Stage.Low && fn.Body.Blocks.Count > 0)
            throw new InvalidOperationException($"{fn.Name}: a body is built once (append to it with the builder that made it)");
        Body = new Body { Stage = Stage.Low, Function = fn };
        Body.Root = new Region { Kind = RegionKind.Root };
        Body.Regions.Add(Body.Root);
        fn.Body = Body;
        _region = Body.Root;
        _cur = NewBlock();
        Body.Args = new Node[fn.Sig.Params.Length];
        for (int i = 0; i < Body.Args.Length; i++)
        {
            Body.Args[i] = new Node { Op = Opc.Arg, Kind = fn.Sig.Params[i], I = i, Id = Body.NextId(), Block = _cur };
            Body.Vars.Add(new Var { Kind = fn.Sig.Params[i] });
            Add(new Node { Op = Opc.VarSt, Kind = VK.Void, I = i, A = [Body.Args[i]] });
        }
        _frames.Add(new Frame { Kind = Kind.Func, Label = new Label { Name = "func", Results = [] }, Outer = Body.Root, ResultKinds = fn.Sig.Results });
        fn.Builder = this;
    }

    /// <summary>The builder of a function's body: its own, while it is open, or a new one.</summary>
    public static LowBuilder Of(LowFunction fn) => fn.Builder is { } b && !b._finished ? b : new LowBuilder(fn);

    // ---- the graph ----

    Block NewBlock()
    {
        if (_entryOnly) throw new InvalidOperationException($"{Fn.Name}: code put before a function's own is straight-line");
        var b = new Block { Id = Body.Blocks.Count, Region = _region };
        _trialNew?.Add(b);
        Body.Blocks.Add(b);
        _region.Blocks.Add(b);
        return b;
    }

    Frame Top => _frames[^1];

    Node Add(Node n)
    {
        n.Block = _cur;
        if (n.Id == 0 && n.Op != Opc.Arg) n.Id = Body.NextId();
        n.Pos = CurrentPos; n.Scope = CurrentInl;
        n.Probes = (ushort)PendingProbes; PendingProbes = 0;
        _cur.Code.Add(n);
        return n;
    }

    Node New(Opc op, VK kind, params Node[] a) => Add(new Node { Op = op, Kind = kind, A = a });

    void Link(Block from, Block to) { from.Succs.Add(to); to.Preds.Add(from); _linkLog?.Add((from, to)); }

    // ---- code built and taken back, to compare (Trial), and code put before a function's own (Prepend) ----

    List<(Block from, Block to)>? _linkLog;
    HashSet<Block>? _trialNew;
    readonly bool _entryOnly;

    LowBuilder(LowFunction fn, bool entryOnly)
    {
        Fn = fn;
        Body = fn.Body ?? throw new InvalidOperationException($"{fn.Name}: no body to put code before");
        _entryOnly = entryOnly;
        _region = Body.Root;
        _cur = new Block { Region = Body.Root };
        _frames.Add(new Frame { Kind = Kind.Func, Label = new Label { Name = "func" }, Outer = Body.Root, ResultKinds = [] });
    }

    /// <summary>Straight-line code put at the start of a function's body, after its parameters are stored (a counter, a
    /// check): what <paramref name="code"/> builds, which leaves nothing pushed.</summary>
    public static void Prepend(LowFunction f, Action<LowBuilder> code)
    {
        var b = new LowBuilder(f, true);
        code(b);
        if (b._stack.Count != 0 || b._frames.Count != 1) throw new InvalidOperationException($"{f.Name}: code put before the function's own left values or constructs");
        var entry = f.Body!.Blocks[0];
        int at = 0;
        while (at < entry.Code.Count && entry.Code[at].Op == Opc.VarSt && entry.Code[at].A.Length == 1 && entry.Code[at].A[0].Op == Opc.Arg) at++;
        foreach (var n in b._cur.Code) n.Block = entry;
        entry.Code.InsertRange(at, b._cur.Code);
    }

    /// <summary>What <paramref name="code"/> builds here, taken back (the body as it was before): its operations by their
    /// places, to compare with code built the same way. The code must close every construct it opens.</summary>
    public static long PCode, PNodes;
    public LowTrial Trial(Action code)
    {
        if (_linkLog != null) throw new InvalidOperationException("a trial inside a trial");
        var cur = _cur; int curCount = cur.Code.Count, blocks = Body.Blocks.Count, vars = Body.Vars.Count, next = Body.ValueCount, regions = Body.Regions.Count;
        var stack = _stack.ToList(); int frames = _frames.Count; bool dead = Top.Dead; var region = _region; int probes = PendingProbes;
        _linkLog = []; _trialNew = [];
        var t = new LowTrial();
        try
        {
            long pt0 = System.Diagnostics.Stopwatch.GetTimestamp();
            code();
            PCode += System.Diagnostics.Stopwatch.GetTimestamp() - pt0; PNodes += Body.ValueCount - next;
            if (_frames.Count != frames) throw new InvalidOperationException("a trial's code left constructs open");
            var order = new List<Node>();
            for (int i = curCount; i < cur.Code.Count; i++) order.Add(cur.Code[i]);
            var newBlocks = new List<Block>();
            for (int i = blocks; i < Body.Blocks.Count; i++) if (_trialNew.Contains(Body.Blocks[i])) newBlocks.Add(Body.Blocks[i]);
            var bix = new Dictionary<Block, int>();
            foreach (var nb in newBlocks) { bix[nb] = bix.Count; foreach (var n in nb.Code) order.Add(n); }
            // (the trial's operations by their places: by their ids, which the trial gave them from `next` on, each once;
            // a dictionary only when they are not so)
            int span = Body.ValueCount - next;
            Node[]? who = new Node[Math.Max(span, 0)];
            for (int i = 0; i < order.Count && who != null; i++)
            {
                int j = order[i].Id - next;
                if ((uint)j >= (uint)span || who[j] != null) who = null;
                else who[j] = order[i];
            }
            int[]? place = null;
            Dictionary<Node, int>? idx = null;
            if (who != null) { place = new int[span]; for (int i = 0; i < order.Count; i++) place[order[i].Id - next] = i; }
            else { idx = new Dictionary<Node, int>(); foreach (var n in order) idx[n] = idx.Count; }
            object Ref(Node a)
            {
                if (idx != null) return idx.TryGetValue(a, out int i) ? i : a;
                int j = a.Id - next;
                return (uint)j < (uint)span && who![j] == a ? place![j] : a;
            }
            foreach (var n in order)
            {
                var ops = new List<object>();
                foreach (var a in n.A) ops.Add(Ref(a));
                if (n.IsTerminator) foreach (var sb in n.Block.Succs) ops.Add(bix.TryGetValue(sb, out int bi) ? 1_000_000 + bi : sb);
                long ii = n.I;
                if (n.Op is Opc.VarLd or Opc.VarSt && n.I >= vars) ii = -1000 - (n.I - vars);
                t.Nodes.Add((n.Op, n.L, n.Kind, ii, BitConverter.DoubleToInt64Bits(n.D), n.Sub, n.Pos, n.Scope, n.X, ops.ToArray()));
            }
            for (int i = vars; i < Body.Vars.Count; i++) t.Vars.Add(Body.Vars[i].Kind);
            t.Seal();
        }
        finally
        {
            for (int i = _linkLog.Count - 1; i >= 0; i--)
            {
                var (from, to) = _linkLog[i];
                from.Succs.RemoveAt(from.Succs.LastIndexOf(to));
                to.Preds.RemoveAt(to.Preds.LastIndexOf(from));
            }
            for (int i = Body.Blocks.Count - 1; i >= blocks; i--) RemoveLast(Body.Blocks[i].Region.Blocks, Body.Blocks[i]);
            Body.Blocks.RemoveRange(blocks, Body.Blocks.Count - blocks);
            cur.Code.RemoveRange(curCount, cur.Code.Count - curCount);
            for (int i = Body.Regions.Count - 1; i >= regions; i--)
            {
                var r = Body.Regions[i];
                r.Parent?.Children.Remove(r);
                r.Try?.Handlers.Remove(r);
            }
            Body.Regions.RemoveRange(regions, Body.Regions.Count - regions);
            Body.Vars.RemoveRange(vars, Body.Vars.Count - vars);
            Body.SetNextId(next);
            _stack.Clear(); _stack.AddRange(stack);
            if (_frames.Count > frames) _frames.RemoveRange(frames, _frames.Count - frames);
            Top.Dead = dead; _cur = cur; _region = region; PendingProbes = probes;
            _linkLog = null; _trialNew = null;
        }
        return t;
    }

    /// <summary>The current block ends here; the code after it (until the construct ends) is reached by no path.</summary>
    void Terminate(Node t, params Block[] succs)
    {
        // (code no path reaches branches nowhere: its targets are reached only by the code that is)
        if (Top.Dead) Add(new Node { Op = Opc.Unreachable, Kind = VK.Void });
        else { Add(t); foreach (var s in succs) Link(_cur, s); }
        var f = Top;
        if (_stack.Count > f.Height) _stack.RemoveRange(f.Height, _stack.Count - f.Height);
        f.Dead = true;
        _cur = NewBlock();
    }

    void Jump(Block to) => Terminate(new Node { Op = Opc.Br, Kind = VK.Void }, to);

    void ContinueIn(Block b, Frame? reopen = null)
    {
        // (the block left without its terminator falls into b)
        if (_cur.Code.Count == 0 || !_cur.Code[^1].IsTerminator)
        {
            if (Top.Dead) Add(new Node { Op = Opc.Unreachable, Kind = VK.Void });
            else { Add(new Node { Op = Opc.Br, Kind = VK.Void }); Link(_cur, b); }
        }
        _cur = b;
        if (reopen != null) reopen.Dead = false;
    }

    // ---- the operands ----

    public void Push(Node n)
    {
        if (n.Kind == VK.Void) throw new InvalidOperationException("a push of no value: " + Body.Format(n));
        _stack.Add(n);
    }

    /// <summary>The value pushed last, of the kind the operation reads (in code no path reaches: a zero of it).</summary>
    public Node Pop(VK want = VK.Void)
    {
        var f = Top;
        if (_stack.Count > f.Height)
        {
            var v = _stack[^1];
            _stack.RemoveAt(_stack.Count - 1);
            if (want != VK.Void && v.Kind != want)
                throw new InvalidOperationException($"{Fn.Name}: an operand of kind {v.Kind} where {want} is read ({Body.Format(v)})");
            return v;
        }
        if (f.Dead) return New(Opc.Const, want == VK.Void ? VK.I32 : want is VK.V128 or VK.Exn ? VK.I32 : want);
        throw new InvalidOperationException($"{Fn.Name}: an operation reads more values than were pushed");
    }

    Node[] PopN(VK[] kinds)
    {
        var a = new Node[kinds.Length];
        for (int i = kinds.Length - 1; i >= 0; i--) a[i] = Pop(kinds[i]);
        return a;
    }

    /// <summary>Values pushed in the current construct and not yet read.</summary>
    public int Depth => _stack.Count - Top.Height;

    // ---- locals: the body's variables (the parameters first, by their index) ----

    public int AddLocal(VK k)
    {
        if (!LOps.IsLowKind(k) || k == VK.Void) throw new ArgumentException("a local of kind " + k);
        Body.Vars.Add(new Var { Kind = k });
        return Body.Vars.Count - 1;
    }

    public VK LocalKind(int l) => Body.Vars[l].Kind;
    public void Get(int l) => Push(Add(new Node { Op = Opc.VarLd, Kind = Body.Vars[l].Kind, I = l }));
    public void Set(int l) => Add(new Node { Op = Opc.VarSt, Kind = VK.Void, I = l, A = [Pop(Body.Vars[l].Kind)] });
    public void Tee(int l) { var v = Pop(Body.Vars[l].Kind); Add(new Node { Op = Opc.VarSt, Kind = VK.Void, I = l, A = [v] }); Push(v); }

    // ---- constants ----

    public Node I32(int v) { var n = New(Opc.Const, VK.I32); n.I = v; Push(n); return n; }
    public Node I64(long v) { var n = New(Opc.Const, VK.I64); n.I = v; Push(n); return n; }
    public Node F32(float v) { var n = New(Opc.Const, VK.F32); n.D = v; Push(n); return n; }
    public Node F64(double v) { var n = New(Opc.Const, VK.F64); n.D = v; Push(n); return n; }
    /// <summary>A type id (by the compiler's internal numbering; a back end writes the module's).</summary>
    public Node Tid(int id) { var n = New(Opc.Const, VK.I32); n.I = id; n.X = TypeIdRef.Of(id); Push(n); return n; }
    /// <summary>A function's table index (a delegate's or filter's target): the function is live only while some live
    /// code loads it.</summary>
    /// <summary>A function's table slot (in a lowering job the slot is given at the join, in the job's order: IL/Lower/LowerJobs.cs).</summary>
    public Node I32Fn(LowModule m, LowFunction f) { var n = New(Opc.Const, VK.I32); n.I = LowModule.JobThread ? -1 : m.TableSlot(f); n.X = f; Push(n); return n; }
    /// <summary>An address fixed when the data is laid out, plus an offset.</summary>
    public Node I32Addr(IAddress a, int offset = 0) { var n = New(Opc.Const, VK.I32); n.I = offset; n.X = a; Push(n); return n; }

    // ---- globals ----

    public void GGet(LowGlobal g) { var n = New(Opc.Lo, g.Kind); n.L = LOp.GlobalGet; n.X = g; Push(n); }
    public void GSet(LowGlobal g) { var n = New(Opc.Lo, VK.Void, Pop(g.Kind)); n.L = LOp.GlobalSet; n.X = g; }

    // ---- operations ----

    /// <summary>A machine operation on the values pushed last: an access's offset and alignment's log2 in imm and imm2
    /// (the natural alignment when imm2 is -1), a lane's index in imm, a segment in r.</summary>
    public Node Emit(LOp op, long imm = 0, long imm2 = -1, object? r = null)
    {
        var info = LOps.Info(op);
        if (op is LOp.GlobalGet or LOp.GlobalSet) { var g = (LowGlobal)r!; if (op == LOp.GlobalGet) GGet(g); else GSet(g); return _cur.Code[^1]; }
        var a = PopN(info.Operands);
        var n = New(Opc.Lo, info.Result, a);
        n.L = op; n.X = r;
        if (LOps.HasOffset(op)) { n.I = imm; n.Sub = (byte)(imm2 < 0 ? LOps.NaturalAlign(op) : imm2); }
        else n.I = imm;
        if (info.Result != VK.Void) Push(n);
        return n;
    }

    public Node Op(LOp op) => Emit(op);
    public Node Load(LOp op, int offset = 0) => Emit(op, offset);
    public Node Store(LOp op, int offset = 0) => Emit(op, offset);
    public void Drop() => Pop();

    public void Select()
    {
        var c = Pop(VK.I32);
        var b = Pop();
        var a = Pop(b.Kind);
        Push(New(Opc.Select, a.Kind, a, b, c));
    }

    public Node Call(LowFunction f)
    {
        var a = PopN(f.Sig.Params);
        if (f.Sig.Results.Length > 1) throw new InvalidOperationException($"{f.Name}: a call of a function of several results");
        var n = New(Opc.Call, f.Sig.Result, a);
        n.X = f;
        if (CountRc.On || CountRc.Sites != null) CountRc.Note(n, f);
        if (NextCountCause != 0 && CountRc.IsCountFn(f.Name)) { n.Cause = NextCountCause; NextCountCause = 0; }
        LastCall = n;
        if (n.Kind != VK.Void) Push(n);
        return n;
    }

    /// <summary>A call through the function table: the arguments, then the index, pushed.</summary>
    public Node CallIndirect(LowSig sig)
    {
        var idx = Pop(VK.I32);
        var a = PopN(sig.Params);
        var n = New(Opc.CallI, sig.Result, [.. a, idx]);
        n.X = sig;
        if (n.Kind != VK.Void) Push(n);
        return n;
    }

    // ---- what ends a block ----

    public void Return() => Terminate(new Node { Op = Opc.Ret, Kind = VK.Void, A = PopN(Fn.Sig.Results) });
    public void Unreachable() => Terminate(new Node { Op = Opc.Unreachable, Kind = VK.Void });
    public void Throw(LowTag tag) => Terminate(new Node { Op = Opc.Throw, Kind = VK.Void, X = tag, A = PopN(tag.Sig.Params) });
    /// <summary>The exception a catch's handle names, thrown again unchanged.</summary>
    public void ThrowRef() => Terminate(new Node { Op = Opc.Rethrow, Kind = VK.Void, A = [Pop(VK.Exn)] });

    // ---- nested constructs ----

    static VK[] KindsOf(object? bt) => bt switch
    {
        null => [],
        VK k => k == VK.Void ? [] : [k],
        LowSig s => s.Params.Length > 0 ? throw new NotSupportedException("a construct with parameters") : s.Results,
        VK[] ks => ks,
        _ => throw new ArgumentException("a construct's results: " + bt),
    };

    Label NewLabel(string name, VK[] results, Block target, bool loop)
    {
        var l = new Label { Name = name, Target = target, IsLoop = loop };
        if (!loop) l.Results = results.Select(AddLocal).ToArray();
        return l;
    }

    Frame Open(Kind kind, Label l, VK[] results, Region? region = null)
    {
        var f = new Frame { Kind = kind, Label = l, Height = _stack.Count, Outer = _region, Region = region, ResultKinds = results, Dead = Top.Dead };
        _frames.Add(f);
        return f;
    }

    /// <summary>A block: a branch to its label goes to its end.</summary>
    public Label Block(object? bt = null, string name = "")
    {
        var rk = KindsOf(bt);
        var end = new Block { Region = _region }; // (placed in the body when the construct ends)
        var l = NewLabel(name, rk, end, false);
        Open(Kind.Block, l, rk);
        return l;
    }

    /// <summary>A loop: a branch to its label goes to its head; its end falls through.</summary>
    public Label Loop(object? bt = null, string name = "")
    {
        var rk = KindsOf(bt);
        var head = NewBlock();
        ContinueIn(head);
        var l = NewLabel(name, rk, head, true);
        var f = Open(Kind.Loop, l, rk);
        // (a loop's results reach its end by falling through: the end's variables)
        f.Label.Results = rk.Select(AddLocal).ToArray();
        return l;
    }

    /// <summary>An if on the value pushed last: its code runs when it is not zero, its Else part when it is.</summary>
    public Label If(object? bt = null)
    {
        var rk = KindsOf(bt);
        var c = Pop(VK.I32);
        var end = new Block { Region = _region };
        var l = NewLabel("", rk, end, false);
        var then = NewBlock();
        var els = NewBlock();
        var f = Open(Kind.If, l, rk);
        if (f.Dead) Add(new Node { Op = Opc.Unreachable, Kind = VK.Void });
        else { Add(new Node { Op = Opc.BrIf, Kind = VK.Void, A = [c] }); Link(_cur, then); Link(_cur, els); }
        _cur = then;
        f.Else = els;
        return l;
    }

    public void Else()
    {
        var f = Top;
        if (f.Kind != Kind.If || f.HadElse) throw new InvalidOperationException("an else outside an if");
        FallToEnd(f);
        _cur = f.Else!;
        f.Else = null; f.HadElse = true;
        f.Dead = _frames[^2].Dead;
    }

    /// <summary>The construct's results (the values pushed last) to its end, and a branch there.</summary>
    void FallToEnd(Frame f)
    {
        if (!f.Dead)
        {
            var v = PopN(f.ResultKinds);
            for (int i = 0; i < v.Length; i++) Add(new Node { Op = Opc.VarSt, Kind = VK.Void, I = f.Label.Results[i], A = [v[i]] });
        }
        var end = EndBlock(f);
        if (!f.Dead) Jump(end);
        else
        {
            if (_stack.Count > f.Height) _stack.RemoveRange(f.Height, _stack.Count - f.Height);
            // (the dead block left open: it ends where nothing reaches it)
            if (_cur.Code.Count == 0 || !_cur.Code[^1].IsTerminator) Add(new Node { Op = Opc.Unreachable, Kind = VK.Void });
            _cur = NewBlock();
        }
    }

    Block EndBlock(Frame f)
    {
        if (f.Kind == Kind.Loop) return f.LoopEnd ??= Place(new Block { Region = f.Outer });
        return Place(f.Label.Target, f.Outer);
    }

    Block Place(Block b, Region? r = null)
    {
        if (!InBody(b))
        {
            b.Region = r ?? b.Region;
            b.Id = Body.Blocks.Count;
            (_placedAt ??= new())[b] = Body.Blocks.Count;
            Body.Blocks.Add(b);
            b.Region.Blocks.Add(b);
        }
        return b;
    }

    /// <summary>Where Place put each construct's end (only Place puts one in the body): whether it is still there is read
    /// at that index, and searched for (from the end) only when blocks before it were taken out since. A search of the
    /// whole list each time made large generated functions quadratic.</summary>
    Dictionary<Block, int>? _placedAt;

    bool InBody(Block b)
    {
        if (_placedAt == null || !_placedAt.TryGetValue(b, out int at)) return false;
        var blocks = Body.Blocks;
        if (at < blocks.Count && blocks[at] == b) return true;
        int i = blocks.LastIndexOf(b);
        if (i >= 0) _placedAt[b] = i;
        return i >= 0;
    }

    public void End()
    {
        var f = Top;
        if (f.Kind == Kind.Func) throw new InvalidOperationException("an end of no construct");
        if (f.Kind == Kind.If && f.Else != null)
        {
            // (an if without an else: its false branch goes to the end)
            if (f.ResultKinds.Length > 0) throw new InvalidOperationException("an if with results and no else");
            var els = f.Else; f.Else = null;
            FallToEnd(f);
            _cur = els;
            if (_frames[^2].Dead) Add(new Node { Op = Opc.Unreachable, Kind = VK.Void });
            else { Add(new Node { Op = Opc.Br, Kind = VK.Void }); Link(els, EndBlock(f)); }
        }
        else FallToEnd(f);
        var end = EndBlock(f);
        _frames.RemoveAt(_frames.Count - 1);
        _region = f.Outer;
        // (the dead block FallToEnd left is not needed: the code goes on at the end)
        if (_cur.Code.Count == 0 && _cur.Preds.Count == 0) { RemoveLast(Body.Blocks, _cur); RemoveLast(_cur.Region.Blocks, _cur); }
        _cur = end;
        // (nothing branches to the end: the code after it is reached by no path)
        Top.Dead = end.Preds.Count == 0;
        foreach (var r in f.Label.Results) Push(Add(new Node { Op = Opc.VarLd, Kind = Body.Vars[r].Kind, I = r }));
    }

    /// <summary>A try: an exception that leaves the code inside goes to the first catch that takes its kind (a catch of a
    /// LowTag; null: every exception), whose values (the tag's, then the exception's handle when the catch has its
    /// reference) go to the catch's target as that construct's results. The targets are constructs around the try.</summary>
    public Label TryTable(object? bt, params (byte kind, LowTag? tag, Label target)[] catches)
    {
        var rk = KindsOf(bt);
        var outer = _region;
        var tr = new Region { Kind = RegionKind.Try, Parent = outer };
        outer.Children.Add(tr);
        Body.Regions.Add(tr);
        var end = new Block { Region = outer };
        var l = NewLabel("try", rk, end, false);
        // the catches, each a region of its own beside the try: its values to its target
        var saved = _cur;
        foreach (var (kind, tag, target) in catches)
        {
            var h = new Region { Kind = RegionKind.Catch, Parent = outer, Try = tr, Tag = kind is 0 or 1 ? tag : null, CatchRef = kind is 1 or 3 };
            outer.Children.Add(h);
            Body.Regions.Add(h);
            tr.Handlers.Add(h);
            _region = h;
            var entry = NewBlock();
            h.Entry = entry;
            _cur = entry;
            var vals = new List<Node>();
            if (h.Tag != null) for (int i = 0; i < h.Tag.Sig.Params.Length; i++) vals.Add(Add(new Node { Op = Opc.CatchVal, Kind = h.Tag.Sig.Params[i], I = i }));
            if (h.CatchRef) vals.Add(Add(new Node { Op = Opc.CatchVal, Kind = VK.Exn, I = -1 }));
            if (target.IsLoop) throw new NotSupportedException("a catch whose target is a loop");
            if (vals.Count != target.Results.Length) throw new InvalidOperationException($"a catch of {vals.Count} values to a target of {target.Results.Length}");
            for (int i = 0; i < vals.Count; i++) Add(new Node { Op = Opc.VarSt, Kind = VK.Void, I = target.Results[i], A = [vals[i]] });
            // (a try in code no path reaches catches nothing)
            if (Top.Dead) Add(new Node { Op = Opc.Unreachable, Kind = VK.Void });
            else { Add(new Node { Op = Opc.Br, Kind = VK.Void }); Link(entry, TargetOf(target)); }
        }
        _region = outer;
        _cur = saved;
        // the code inside
        var f = Open(Kind.Try, l, rk, tr);
        _region = tr;
        var first = NewBlock();
        tr.Entry = first;
        ContinueIn(first);
        return l;
    }

    // ---- the graph's own labels ----

    /// <summary>A label of the graph rather than of a construct: a branch to it from anywhere in the function (in its
    /// region, or a region inside it) goes to the block <see cref="Place"/> starts. Code lowered from a graph uses one
    /// per block of its own and leaves the structure to the back end.</summary>
    public Label FreeLabel(string name = "") => new() { Name = name, Target = new Block(), Free = true };

    /// <summary>The label's block starts here, in the current region: the code before falls into it (unless no path
    /// reaches that code), and the code after is reached as the branches to the label are.</summary>
    static void RemoveLast(List<Block> list, Block b)
    {
        int i = list.LastIndexOf(b);
        if (i >= 0) list.RemoveAt(i);
    }

    public void Place(Label l)
    {
        if (!l.Free) throw new InvalidOperationException("Place of a construct's label: " + l.Name);
        if (l.Placed) throw new InvalidOperationException("a label placed twice: " + l.Name);
        l.Placed = true;
        var f = Top;
        if (!f.Dead && _stack.Count > f.Height) throw new InvalidOperationException($"{Fn.Name}: values left pushed at label {l.Name}");
        if (_stack.Count > f.Height) _stack.RemoveRange(f.Height, _stack.Count - f.Height);
        var b = l.Target;
        b.Region = _region; b.Id = Body.Blocks.Count; Body.Blocks.Add(b); _region.Blocks.Add(b);
        // (the dead block is near the lists' ends: looked for from there, as a method of 65k labels made a search from the start quadratic)
        if (f.Dead && _cur.Code.Count == 0 && _cur.Preds.Count == 0) { RemoveLast(Body.Blocks, _cur); RemoveLast(_cur.Region.Blocks, _cur); _cur = b; }
        else ContinueIn(b);
        f.Dead = _frames.Count > 1 && _frames[^2].Dead;
    }

    Frame FrameOf(Label l)
    {
        for (int i = _frames.Count - 1; i >= 0; i--) if (_frames[i].Label == l) return _frames[i];
        throw new InvalidOperationException("label not in scope: " + l.Name);
    }

    /// <summary>How many constructs are open inside the label's.</summary>
    public int DepthOf(Label l)
    {
        for (int i = _frames.Count - 1; i >= 0; i--) if (_frames[i].Label == l) return _frames.Count - 1 - i;
        throw new InvalidOperationException("label not in scope: " + l.Name);
    }

    Block TargetOf(Label l) { if (l.Free) return l.Target; var f = FrameOf(l); return l.IsLoop ? l.Target : EndBlock(f); }

    public void Br(Label l)
    {
        if (l.Free) { Jump(l.Target); return; }
        var f = FrameOf(l);
        if (!l.IsLoop && !Top.Dead)
        {
            var v = PopN(f.ResultKinds);
            for (int i = 0; i < v.Length; i++) Add(new Node { Op = Opc.VarSt, Kind = VK.Void, I = l.Results[i], A = [v[i]] });
        }
        Jump(TargetOf(l));
    }

    public void BrIf(Label l)
    {
        var c = Pop(VK.I32);
        if (!l.Free && FrameOf(l) is var f && !l.IsLoop && f.ResultKinds.Length > 0)
        {
            // (the results stay pushed for the code after; the branch carries them too)
            for (int i = f.ResultKinds.Length - 1, at = _stack.Count - 1; i >= 0; i--, at--)
                Add(new Node { Op = Opc.VarSt, Kind = VK.Void, I = l.Results[i], A = [_stack[at]] });
        }
        var next = NewBlock();
        if (Top.Dead) Add(new Node { Op = Opc.Unreachable, Kind = VK.Void });
        else { Add(new Node { Op = Opc.BrIf, Kind = VK.Void, A = [c] }); Link(_cur, TargetOf(l)); Link(_cur, next); }
        _cur = next;
    }

    /// <summary>A branch to the label the value pushed last picks (one past the last: the default).</summary>
    public void BrTable(Label[] targets, Label dflt)
    {
        var c = Pop(VK.I32);
        foreach (var t in targets.Append(dflt)) if (!t.IsLoop && !t.Free && FrameOf(t).ResultKinds.Length > 0) throw new NotSupportedException("a table branch to a construct with results");
        Terminate(new Node { Op = Opc.Switch, Kind = VK.Void, A = [c] }, [.. targets.Select(TargetOf), TargetOf(dflt)]);
    }

    public int OpenBlocks => _frames.Count - 1;

    /// <summary>The code reached so far is reached by no path (after a branch, a return, a throw).</summary>
    public bool Unreachable_ => Top.Dead;

    // ---- the end ----

    /// <summary>The function's body done: the values pushed last returned, the blocks no path reaches taken out.</summary>
    public void Finish()
    {
        if (_finished) return;
        FinishCode();
        Prune(Body);
    }

    /// <summary>Finish without the prune: the body closed and checked, its unreachable blocks still in it (Module.FinishBodies prunes
    /// the bodies after, each alone on the pool). Returns whether it finished the body now.</summary>
    internal bool FinishCode()
    {
        if (_finished) return false;
        if (_frames.Count != 1) throw new InvalidOperationException($"{Fn.Name}: {_frames.Count - 1} constructs left open");
        if (!Top.Dead) Return();
        else if (_cur.Code.Count == 0 || !_cur.Code[^1].IsTerminator) Add(new Node { Op = Opc.Unreachable, Kind = VK.Void });
        // (a branch to a graph label that was never placed: the body would branch nowhere. The set is the worker's, reused)
        var placed = s_placed.Get();
        try
        {
            placed.UnionWith(Body.Blocks);
            foreach (var blk in Body.Blocks)
                foreach (var t in blk.Succs)
                    if (!placed.Contains(t)) throw new InvalidOperationException($"{Fn.Name}: a branch to a label never placed");
        }
        finally { placed.Clear(); }
        _finished = true;
        Fn.Builder = null;
        return true;
    }

    /// <summary>The blocks no path from the entry reaches (exceptions included) taken out, with their edges.</summary>
    public static void Prune(Body body)
    {
        // (the live set and the work list are the worker's, reused from one function to the next: Work.PerWorker)
        var live = s_live.Get();
        try { Prune(body, live, s_work.Get()); }
        finally { live.Clear(); }
    }

    static readonly Work.PerWorker<HashSet<Block>> s_placed = new(() => new HashSet<Block>()), s_live = new(() => new HashSet<Block>());
    static readonly Work.PerWorker<Stack<Block>> s_work = new(() => new Stack<Block>());

    static void Prune(Body body, HashSet<Block> live, Stack<Block> work)
    {
        work.Clear();
        live.Add(body.Blocks[0]); work.Push(body.Blocks[0]);
        while (work.Count > 0)
        {
            var b = work.Pop();
            foreach (var s in b.Succs) if (live.Add(s)) work.Push(s);
            for (var r = b.Region; r != null; r = r.Parent)
                if (r.Kind == RegionKind.Try) foreach (var h in r.Handlers) if (live.Add(h.Entry)) work.Push(h.Entry);
        }
        if (live.Count == body.Blocks.Count) return;
        // (each region's unreached blocks taken out in one pass: one Remove per block was quadratic in a region's length)
        var dead = new HashSet<Block>();
        var touched = new List<Region>();
        var seenRegion = new HashSet<Region>();
        foreach (var b in body.Blocks)
        {
            if (live.Contains(b)) continue;
            foreach (var s in b.Succs)
                if (live.Contains(s))
                {
                    int pi = s.Preds.IndexOf(b);
                    s.Preds.RemoveAt(pi);
                    foreach (var p in s.Phis) p.A = [.. p.A.Take(pi), .. p.A.Skip(pi + 1)];
                }
            dead.Add(b);
            if (seenRegion.Add(b.Region)) touched.Add(b.Region);
        }
        foreach (var r in touched) r.Blocks.RemoveAll(x => x.Region == r && dead.Contains(x));
        body.Blocks.RemoveAll(b => !live.Contains(b));
        // (regions left without blocks: a try no live code is in, its catches with it)
        foreach (var r in body.Regions.ToList())
        {
            if (r.Kind == RegionKind.Root || r.Blocks.Count > 0 || r.Children.Any(c => c.Blocks.Count > 0)) continue;
            if (r.Kind == RegionKind.Catch && r.Try!.Blocks.Count > 0) continue;
            if (r.Kind == RegionKind.Try && r.Handlers.Any(h => h.Blocks.Count > 0)) continue;
            body.Regions.Remove(r);
            r.Parent?.Children.Remove(r);
            if (r.Kind == RegionKind.Catch) r.Try!.Handlers.Remove(r);
        }
        // (a catch no try code can reach: its try's live code is gone)
        foreach (var r in body.Regions.Where(r => r.Kind == RegionKind.Try && r.Blocks.Count == 0 && r.Children.All(c => c.Blocks.Count == 0)).ToList())
        {
            body.Regions.Remove(r);
            r.Parent?.Children.Remove(r);
            foreach (var h in r.Handlers) { body.Regions.Remove(h); h.Parent?.Children.Remove(h); }
        }
        for (int i = 0; i < body.Blocks.Count; i++) body.Blocks[i].Id = i;
    }
}

/// <summary>IL2NATIVE_COUNT_RC and IL2NATIVE_STATS: which compiler code asked for each count operation (the causes a
/// run's counts are reported by).</summary>
public static class CountRc
{
    public static readonly bool On = Environment.GetEnvironmentVariable("IL2NATIVE_COUNT_RC") == "1";
    /// <summary>IL2NATIVE_STATS: the compiler methods that made each retain and release.</summary>
    public static readonly Dictionary<string, int>? Sites = Environment.GetEnvironmentVariable("IL2NATIVE_STATS") == "1" ? new() : null;
    /// <summary>The cause the next count calls get instead of their builder's callers.</summary>
    [ThreadStatic] public static string? CauseOverride;
    public static readonly List<string> Causes = [];
    static readonly Dictionary<string, int> s_ids = [];

    /// <summary>A count operation's function: rt.retain, rt.release, a struct's.</summary>
    public static bool IsCountFn(string n) => n is "rt.retain" or "rt.release" || n.StartsWith("rt.retain_struct ", StringComparison.Ordinal) || n.StartsWith("rt.release_struct ", StringComparison.Ordinal);

    public static string? CauseHere(int depth = 4) => On ? string.Join(" <- ", CallerNames().Take(depth)) : null;

    internal static void Note(Node n, LowFunction f)
    {
        if (Sites != null && f.Name is "rt.retain" or "rt.release")
        {
            var key = f.Name[3..] + " <- " + string.Join(" <- ", CallerNames().Take(2));
            lock (Sites) Sites[key] = Sites.GetValueOrDefault(key) + 1;
        }
        if (!On) return;
        if (f.Name is "rt.retain" or "rt.release" || f.Name.StartsWith("rt.retain_struct") || f.Name.StartsWith("rt.release_struct") || f.Name.StartsWith("rt.copy_") || f.Name.StartsWith("rt.move_"))
            n.Cause = CauseOf(CauseOverride ?? string.Join(" <- ", CallerNames().Take(4)));
        else if (f.Name.StartsWith("borrow? ") || f.Name.StartsWith("unborrow? "))
            n.Cause = CauseOf("unproven borrow: " + (CauseOverride ?? string.Join(" <- ", CallerNames().Take(4))));
    }

    /// <summary>A count call of an inlined body that had none gets the function's name as its cause.</summary>
    public static void StampInlined(Node n, LowFunction g)
    {
        if (On && n.Op == Opc.Call && n.Cause == 0 && n.X is LowFunction c && c.Name.StartsWith("rt.re")) n.Cause = CauseOf("inlined " + g.Name);
    }

    public static ushort CauseOf(string key)
    {
        lock (s_ids)
        {
            if (!s_ids.TryGetValue(key, out int id)) { if (Causes.Count >= ushort.MaxValue - 1) return 0; s_ids[key] = id = Causes.Count + 1; Causes.Add(key); }
            return (ushort)id;
        }
    }

    /// <summary>The names of the methods that called into the builder, innermost first (from the trace's text: asking
    /// frames for their methods would give every method of the program a reflection record in the self-hosted compiler).</summary>
    static List<string> CallerNames()
    {
        var r = new List<string>();
        foreach (var line in new System.Diagnostics.StackTrace(1, false).ToString().Split('\n'))
        {
            var t = line.Trim();
            if (!t.StartsWith("at ")) continue;
            int paren = t.IndexOf('(');
            var full = paren > 0 ? t[3..paren] : t[3..];
            if (full.EndsWith(']') && full.LastIndexOf('[') is int gb and > 0) full = full[..gb];
            int dot = full.LastIndexOf('.');
            if (dot <= 0) continue;
            var type = full[..dot];
            type = type[(Math.Max(type.LastIndexOf('.'), type.LastIndexOf('+')) + 1)..];
            if (type is "LowBuilder" or "CountRc") continue;
            r.Add(full[(dot + 1)..]);
        }
        return r;
    }
}
