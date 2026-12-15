#nullable enable
using Il2Native.IL.Ir;

namespace Il2Native.Wasm;

/// <summary>A node of one level's graph while a body is structured: a block of the level, or a try region at the level
/// with its catches (a compound, whose successors are the blocks its code leaves to and its catches' entries).</summary>
internal abstract class SNode
{
    public readonly List<SNode> Succs = [];
    public readonly List<SNode> Preds = [];
    public int Rpo = -1;
    public SNode? IDom;
    public readonly List<SNode> DomChildren = [];
    public bool LoopHeader, Merge;
}

internal sealed class BNode(Block b) : SNode { public readonly Block B = b; public override string ToString() => B.ToString(); }

internal sealed class TNode(Region t) : SNode
{
    public readonly Region Try = t;
    /// <summary>The blocks outside the try that its code (nested regions included) branches to, in the body's order.</summary>
    public readonly List<Block> Exits = [];
    public override string ToString() => "try " + Try.Entry;
}

/// <summary>A branch out of the level being structured (to a block of a level around it).</summary>
internal sealed class XNode(Block target) : SNode { public readonly Block Target = target; public override string ToString() => "exit " + Target; }

/// <summary>One level of a body: the code of the root or of a try region, without the tries inside it (each one a
/// compound node) and with the catches of the tries at the level (a catch's code runs where its try is, after it). Its
/// nodes in reverse postorder with their dominators, loop headers and merge nodes, as Ramsey's "Beyond Relooper"
/// structures them.</summary>
internal sealed class StructLevel
{
    public readonly Body Body;
    public readonly Region Region;
    public readonly SNode Entry;
    public readonly List<SNode> Nodes = [];
    readonly Dictionary<Block, BNode> _blocks = [];
    readonly Dictionary<Region, TNode> _tries = [];
    readonly Dictionary<Block, XNode> _exits = [];
    /// <summary>A loop of the level has more than one entry: it is structured as a dispatch loop.</summary>
    public bool Irreducible;

    /// <summary>The level a region's code is structured at: its own if it is the root or a try, its try's for a catch.</summary>
    public static Region LevelOf(Region r)
    {
        while (r.Kind == RegionKind.Catch) r = r.Parent!;
        return r;
    }

    /// <summary>The blocks inside each try (in its nested regions too), in the body's order.</summary>
    readonly Dictionary<Region, List<Block>> _inside;

    public static Dictionary<Region, List<Block>> BlocksInside(Body body)
    {
        var d = new Dictionary<Region, List<Block>>();
        foreach (var b in body.Blocks)
            for (var r = b.Region; r != null; r = r.Parent)
                if (r.Kind == RegionKind.Try) { if (!d.TryGetValue(r, out var l)) d[r] = l = []; l.Add(b); }
        return d;
    }

    public StructLevel(Body body, Region region, Block entry, Dictionary<Region, List<Block>> inside)
    {
        Body = body;
        _inside = inside;
        Region = region;
        Entry = Map(entry);
        if (Entry is XNode) throw new InvalidOperationException($"the entry {entry} of a level is outside it");
        var seen = new HashSet<SNode> { Entry };
        var work = new Stack<SNode>();
        work.Push(Entry);
        while (work.Count > 0)
        {
            var n = work.Pop();
            if (n is XNode) continue;
            IEnumerable<Block> targets = n switch
            {
                BNode b => b.B.Succs,
                TNode t => t.Exits.Concat(t.Try.Handlers.Select(h => h.Entry)),
                _ => [],
            };
            foreach (var tb in targets)
            {
                var s = Map(tb);
                if (!n.Succs.Contains(s)) { n.Succs.Add(s); s.Preds.Add(n); }
                if (seen.Add(s)) work.Push(s);
            }
        }
        Order();
        // (a target a block goes to on two edges, which may set its phis apart: each edge sets them and branches to its
        // label)
        foreach (var n in Nodes)
            if (n is BNode { B: var sb })
                foreach (var g in sb.Succs.GroupBy(s => s))
                    if (g.Count() > 1 && g.Key.Phis.Count > 0 && Map(g.Key) is var gs and not XNode && gs.Rpo > n.Rpo) gs.Merge = true;
        // (a block a try's code leaves to, which only the try reaches: it follows the try, the code inside branches to
        // its end)
        foreach (var n in Nodes)
            if (n is TNode t)
                foreach (var x in t.Exits)
                    if (Map(x) is var s and not XNode && s.IDom == t) s.Merge = true;
    }

    /// <summary>The level's node a branch to this block goes to.</summary>
    public SNode Map(Block t)
    {
        if (!Region.Contains(t.Region)) return _exits.TryGetValue(t, out var x) ? x : _exits[t] = new XNode(t);
        if (LevelOf(t.Region) == Region) return _blocks.TryGetValue(t, out var bn) ? bn : _blocks[t] = new BNode(t);
        // the try at this level that holds the target
        Region? c = null;
        for (var r = t.Region; r != Region && r != null; r = r.Parent)
            if (r.Kind == RegionKind.Try && LevelOf(r.Parent!) == Region) { c = r; break; }
        if (c == null) throw new InvalidOperationException($"{t} is in no try of its level");
        if (c.Entry != t) throw new InvalidOperationException($"a branch into the try at {c.Entry} goes to {t}, not to its entry");
        if (_tries.TryGetValue(c, out var tn)) return tn;
        tn = new TNode(c);
        _tries[c] = tn;
        foreach (var h in c.Handlers)
            if (h.Parent != c.Parent) throw new InvalidOperationException($"the catch at {h.Entry} is not beside its try");
        foreach (var b in _inside.GetValueOrDefault(c) ?? [])
        {
            foreach (var s in b.Succs)
                if (!c.Contains(s.Region) && !tn.Exits.Contains(s)) tn.Exits.Add(s);
        }
        return tn;
    }

    void Order()
    {
        // reverse postorder (iterative: a body can have many blocks)
        var post = new List<SNode>();
        var seen = new HashSet<SNode> { Entry };
        var stack = new Stack<(SNode n, int i)>();
        stack.Push((Entry, 0));
        while (stack.Count > 0)
        {
            var (n, i) = stack.Pop();
            if (i < n.Succs.Count)
            {
                stack.Push((n, i + 1));
                var s = n.Succs[i];
                if (s is not XNode && seen.Add(s)) stack.Push((s, 0));
            }
            else post.Add(n);
        }
        post.Reverse();
        Nodes.AddRange(post);
        for (int i = 0; i < Nodes.Count; i++) Nodes[i].Rpo = i;
        // dominators (Cooper, Harvey and Kennedy)
        Entry.IDom = Entry;
        for (bool changed = true; changed;)
        {
            changed = false;
            foreach (var n in Nodes.Skip(1))
            {
                SNode? d = null;
                foreach (var p in n.Preds)
                {
                    if (p.IDom == null || p.Rpo < 0) continue;
                    d = d == null ? p : Intersect(p, d);
                }
                if (d != n.IDom) { n.IDom = d; changed = true; }
            }
        }
        foreach (var n in Nodes.Skip(1)) n.IDom!.DomChildren.Add(n);
        foreach (var n in Nodes)
        {
            int forward = 0;
            foreach (var p in n.Preds)
            {
                if (p.Rpo < 0) continue;
                if (p.Rpo >= n.Rpo) { n.LoopHeader = true; if (!Dominates(n, p)) Irreducible = true; }
                else forward++;
            }
            n.Merge = forward >= 2;
        }
        foreach (var n in Nodes) n.DomChildren.Sort((a, b) => b.Rpo.CompareTo(a.Rpo));
    }

    static SNode Intersect(SNode a, SNode b)
    {
        while (a != b)
        {
            while (a.Rpo > b.Rpo) a = a.IDom!;
            while (b.Rpo > a.Rpo) b = b.IDom!;
        }
        return a;
    }

    public static bool Dominates(SNode a, SNode b)
    {
        for (var x = b; ; x = x.IDom!)
        {
            if (x == a) return true;
            if (x.IDom == x || x.IDom == null) return false;
        }
    }
}

/// <summary>A body of the low stage as a WASM function body.
/// - Control flow: each level (the root, each try) structured as Ramsey's "Beyond Relooper" does: the dominator tree
///   walked in reverse postorder, a loop around each loop header, a block before each merge node (a node of two
///   forward predecessors or more, and a node a try leaves to), whose end the branches to it go to; a node reached from
///   one place only is written where it is reached. A level whose loops have several entries is one loop that
///   dispatches on a local naming the node to run.
/// - Exceptions: a try's code in a try_table whose catch clauses (catch, catch_ref, catch_all, catch_all_ref by the
///   catch's exception kind and whether it takes the handle, in the handlers' order) branch to the ends of blocks around
///   it, one per catch, whose results are the catch's values; after each such end the values go to the catch's caught
///   values and its code follows.
/// - Values: the body's variables are locals (a parameter's own variable, stored once at entry, the parameter itself);
///   a node's value is in a local, or left on the operand stack when its one use takes it there in order (constants are
///   written again where they are used). Variables and values whose lives do not overlap share a local
///   (LowStructure.Locals.cs). A phi is a local the end of each predecessor sets, on its edge, all its values read
///   before any is set.
/// - Operations: one instruction each, by name.</summary>
internal sealed partial class LowStructure
{
    readonly LowTranslation T;
    readonly LowFunction F;
    readonly WasmFunction W;
    readonly Body B;
    readonly int _nparams;
    readonly List<object> _ctl = [];
    readonly Dictionary<Node, int> _local = [];
    readonly Dictionary<Node, int> _uses = [];
    readonly Dictionary<Node, Node> _user = [];
    readonly HashSet<Node> _onStack = [];
    /// <summary>The operands pushed before a node's own code (in order): its own, and those of an operation around it
    /// whose operand stack starts with it.</summary>
    readonly Dictionary<Node, List<(Node value, Node user)>> _pre = [];
    readonly HashSet<Node> _skip = [];
    readonly int[] _varLocal;
    Dictionary<Region, List<Block>> _inside = [];

    LowStructure(LowTranslation t, LowFunction f, WasmFunction w)
    {
        T = t; F = f; W = w; B = f.Body!;
        _nparams = f.Sig.Params.Length;
        _varLocal = new int[B.Vars.Count];
    }

    public static void Translate(LowTranslation t, LowFunction f, WasmFunction w)
    {
        var s = new LowStructure(t, f, w);
        try { s.Run(); }
        catch (Exception e) when (e is InvalidOperationException or KeyNotFoundException or NotSupportedException)
        {
            throw new InvalidOperationException($"{f.Name}: {e.Message}", e);
        }
    }

    void Run()
    {
        if (B.Stage != Stage.Low) throw new InvalidOperationException("the body is not in the low stage");
        CountUses();
        AssignVars();
        _inside = StructLevel.BlocksInside(B);
        Stackify();
        AllocateLocals();
        // (the code is emitted into the pool worker's list, grown once to the largest body it emitted, and copied into the body's own
        // list at its size: the body's list grown by doublings was most of what the emission allocated)
        var own = W.Body;
        var into = s_emitScratch.Get();
        into.Clear();
        into.AddRange(System.Runtime.InteropServices.CollectionsMarshal.AsSpan(own));
        W.Body = into;
        try
        {
            var root = new StructLevel(B, B.Root, B.Blocks[0], _inside);
            EmitLevel(root, new Ctx { Level = root });
            // (the end of the body is reached by no path: every block ends in a branch, a return or a throw)
            if (!EndsUnreachable()) Emit(Op.Unreachable);
            // (a value copied to a variable that shares its local: nothing to copy)
            W.Body.RemoveAll(NoCopy());
            own.Clear();
            own.EnsureCapacity(into.Count);
            own.AddRange(System.Runtime.InteropServices.CollectionsMarshal.AsSpan(into));
        }
        finally { W.Body = own; into.Clear(); }
    }

    static readonly Work.PerWorker<List<Instr>> s_emitScratch = new(() => []);

    Predicate<Instr> NoCopy()
    {
        var body = W.Body;
        var drop = new HashSet<int>();
        for (int i = 0; i + 1 < body.Count; i++)
            if (body[i].Op == Op.LocalGet && body[i + 1].Op == Op.LocalSet && body[i].Imm == body[i + 1].Imm && !drop.Contains(i)) { drop.Add(i); drop.Add(i + 1); i++; }
        int at = 0;
        return _ => drop.Contains(at++);
    }

    // ------------------------------------------------------------------ values

    void CountUses()
    {
        // (sized once: at most one entry per operand)
        int operands = 0;
        foreach (var b in B.Blocks)
        {
            foreach (var n in b.Phis) operands += n.A.Length;
            foreach (var n in b.Code) operands += n.A.Length;
        }
        _uses.EnsureCapacity(operands); _user.EnsureCapacity(operands);
        foreach (var b in B.Blocks)
        {
            foreach (var n in b.Phis) foreach (var a in n.A) { _uses[a] = _uses.GetValueOrDefault(a) + 1; _user[a] = n; }
            foreach (var n in b.Code) foreach (var a in n.A) { _uses[a] = _uses.GetValueOrDefault(a) + 1; _user[a] = n; }
        }
    }

    int Uses(Node n) => _uses.GetValueOrDefault(n);

    int NewLocal(VK k)
    {
        W.Locals.Add(LowTranslation.Val(k));
        return _nparams + W.Locals.Count - 1;
    }

    int LocalOf(Node n)
    {
        if (n.Op == Opc.Arg) return (int)n.I;
        if (!_local.TryGetValue(n, out int l)) _local[n] = l = NewLocal(n.Kind);
        return l;
    }

    /// <summary>The variables' locals. A parameter's variable whose only store before any other access is the parameter's
    /// own value, at the entry (which nothing branches back to), is the parameter.</summary>
    void AssignVars()
    {
        Array.Fill(_varLocal, -1);
        var entry = B.Blocks[0];
        if (entry.Preds.Count == 0)
        {
            var touched = new HashSet<long>();
            foreach (var n in entry.Code)
            {
                if (n.Op == Opc.VarSt && n.A[0].Op == Opc.Arg && n.A[0].I == n.I && n.I < _nparams && !touched.Contains(n.I)
                    && Uses(n.A[0]) == 1 && B.Vars[(int)n.I].Kind == F.Sig.Params[n.I])
                {
                    _varLocal[n.I] = (int)n.I;
                    _skip.Add(n);
                }
                if (n.Op is Opc.VarLd or Opc.VarSt) touched.Add(n.I);
            }
        }
    }

    bool Remat(Node n) => n.Op == Opc.Const;

    /// <summary>A value its one use can take from the operand stack: used once, by an operation of its own block that
    /// takes its operands there (a switch's index is pushed inside the blocks of its targets).</summary>
    bool Candidate(Node n) =>
        n.HasValue && n.Op is not (Opc.Const or Opc.Arg or Opc.Phi or Opc.CatchVal) && Uses(n) == 1
        && Consumer(n) is { } u && u.Block == n.Block && u.Op != Opc.Switch && !_skip.Contains(u);

    /// <summary>The node whose code takes a value: its user, or for a phi's value from a block that ends in a branch to
    /// the phi's block, that branch (the phis are set there).</summary>
    Node? Consumer(Node n)
    {
        var u = _user[n];
        if (!u.IsPhi) return u;
        int i = Array.IndexOf(u.A, n);
        return u.Block.Preds[i] == n.Block && n.Block.Term is { Op: Opc.Br } br ? br : null;
    }

    /// <summary>The values an operation pushes, in order: its operands; for a branch, the values of the phis it sets.</summary>
    static IReadOnlyList<Node> OperandsOf(Node n) =>
        n.Op == Opc.Br ? EdgeCopies(n.Block.Succs[0], n.Block.Succs[0].Preds.IndexOf(n.Block)).Select(c => c.value).ToList() : n.A;

    /// <summary>Which values stay on the operand stack, and where the others are pushed. Each block is simulated in order
    /// with the values left on the stack (each with the node its code starts at): an operation takes from the top the
    /// operands that are there in its order; an operand that is not is pushed from its local (or written again, a
    /// constant) just before the code of the next operand that is, when its local is set by then; failing that, the
    /// operands it found on the stack are put in locals and every operand is pushed just before it.</summary>
    void Stackify()
    {
        // (each node's index in its block, for every block at once (a block reads only its own nodes'); the per-block and per-node
        // lists made once for the function, cleared where they were made new)
        var pos = new CodePositions(B);
        var pending = new List<(Node node, Node start)>();
        var demoted = new HashSet<Node>();
        var matched = new List<int>();
        var inserts = new List<(Node at, Node value)>();
        foreach (var b in B.Blocks)
        {
            pending.Clear();
            demoted.Clear();
            foreach (var n in b.Code)
            {
                if (_skip.Contains(n)) continue;
                var a = OperandsOf(n);
                if (n.Op == Opc.Switch)
                {
                    foreach (var x in a) Demote(pending, x);
                    continue;
                }
                Node start = n;
                while (true)
                {
                    matched.Clear();
                    inserts.Clear();
                    int p = pending.Count - 1;
                    Node at = n;
                    bool ok = true;
                    for (int j = a.Count - 1; j >= 0; j--)
                    {
                        var x = a[j];
                        if (p >= 0 && pending[p].node == x && !demoted.Contains(x) && Candidate(x) && Consumer(x) == n)
                        {
                            matched.Add(j);
                            at = pending[p].start;
                            p--;
                            continue;
                        }
                        // (pushed from its local before the code of the operand above it)
                        int pi = IndexOf(pending, x);
                        if (pi >= 0) { pending.RemoveAt(pi); if (pi <= p) p--; }
                        if (Gettable(x, b, pos, at)) { inserts.Add((at, x)); continue; }
                        ok = false;
                        break;
                    }
                    if (!ok)
                    {
                        // (what it found on the stack goes to locals; then every operand is pushed just before it)
                        foreach (var j in matched) demoted.Add(a[j]);
                        // (pending.RemoveAll of the matched operands, written out: no closure per node)
                        int w = 0;
                        for (int r = 0; r < pending.Count; r++)
                        {
                            bool hit = false;
                            foreach (var j in matched) if (a[j] == pending[r].node) { hit = true; break; }
                            if (!hit) pending[w++] = pending[r];
                        }
                        pending.RemoveRange(w, pending.Count - w);
                        continue;
                    }
                    pending.RemoveRange(pending.Count - matched.Count, matched.Count);
                    foreach (var j in matched) _onStack.Add(a[j]);
                    // (the inserts were found last operand first: each goes before what is already there)
                    foreach (var (iat, v) in inserts)
                    {
                        if (!_pre.TryGetValue(iat, out var list)) _pre[iat] = list = [];
                        list.Insert(0, (v, n));
                    }
                    start = matched.Count > 0 ? at : n;
                    break;
                }
                if (Candidate(n)) pending.Add((n, start));
            }
        }
    }

    static void Demote(List<(Node node, Node start)> pending, Node x)
    {
        int i = IndexOf(pending, x);
        if (i >= 0) pending.RemoveAt(i);
    }

    static int IndexOf(List<(Node node, Node start)> pending, Node x)
    {
        for (int i = 0; i < pending.Count; i++) if (pending[i].node == x) return i;
        return -1;
    }

    /// <summary>Whether a value can be pushed just before the code of a node: a constant, a parameter, a phi or a caught
    /// value (set before the block), or a value in a local set before it.</summary>
    bool Gettable(Node x, Block b, CodePositions pos, Node at)
    {
        if (Remat(x) || x.Op is Opc.Arg or Opc.Phi or Opc.CatchVal) return true;
        if (x.Block != b) return true;
        return pos[x] < pos[at];
    }

    /// <summary>Each code node's index in its block: by the nodes' ids in the thread's arrays (cleared after each function's use is
    /// over: the next rent clears what the last one set), a table when two code nodes share an id or one is past the body's; a node
    /// in neither throws, as the table's lookup did.</summary>
    sealed class CodePositions
    {
        [ThreadStatic] static Node?[]? t_who;
        [ThreadStatic] static int[]? t_at;
        [ThreadStatic] static int t_used;
        readonly Node?[]? _who;
        readonly int[]? _at;
        readonly Dictionary<Node, int>? _dict;
        public CodePositions(Body body)
        {
            int ids = body.ValueCount;
            var who = t_who; var at = t_at;
            if (who != null) Array.Clear(who, 0, Math.Min(t_used, who.Length));
            if (who == null || who.Length < ids) { t_who = who = new Node?[Math.Max(ids, 256)]; t_at = at = new int[who.Length]; }
            t_used = ids;
            foreach (var b in body.Blocks)
                for (int i = 0; i < b.Code.Count; i++)
                {
                    var n = b.Code[i];
                    if ((uint)n.Id < (uint)ids && who[n.Id] == null) { who[n.Id] = n; at![n.Id] = i; continue; }
                    if ((uint)n.Id < (uint)ids && who[n.Id] == n) { at![n.Id] = i; continue; }
                    // (a shared or out-of-range id: the table for the whole body)
                    _dict = new Dictionary<Node, int>();
                    foreach (var b2 in body.Blocks) for (int k = 0; k < b2.Code.Count; k++) _dict[b2.Code[k]] = k;
                    return;
                }
            _who = who; _at = at;
        }
        public int this[Node n]
        {
            get
            {
                if (_dict != null) return _dict[n];
                if ((uint)n.Id < (uint)_who!.Length && _who[n.Id] == n) return _at![n.Id];
                throw new KeyNotFoundException($"The given key '{n}' was not present in the dictionary.");
            }
        }
    }

    // ------------------------------------------------------------------ instructions

    void Emit(Op op, long imm = 0, long imm2 = 0, object? r = null, Node? at = null)
    {
        W.Body.Add(new Instr { Op = op, Imm = imm, Imm2 = imm2, Ref = r, Pos = at?.Pos ?? -1, Inl = at?.Scope ?? 0 });
    }

    object Open(Op op, object? bt = null, Node? at = null)
    {
        var l = new object();
        Emit(op, 0, 0, bt, at);
        _ctl.Add(l);
        return l;
    }

    void End()
    {
        Emit(Op.End);
        _ctl.RemoveAt(_ctl.Count - 1);
    }

    int Depth(object l)
    {
        for (int i = _ctl.Count - 1; i >= 0; i--) if (ReferenceEquals(_ctl[i], l)) return _ctl.Count - 1 - i;
        throw new InvalidOperationException("a label not in scope");
    }

    bool EndsUnreachable() =>
        W.Body.Count > 0 && W.Body[^1].Op is Op.Br or Op.BrTable or Op.Return or Op.Unreachable or Op.Throw or Op.ThrowRef;

    void EmitConst(Node n, Node at)
    {
        switch (n.Kind)
        {
            case VK.I32:
                object? r = n.X switch
                {
                    null => null,
                    IAddress a => a,
                    TypeIdRef tr => tr,
                    LowFunction g => T.Fn(g),
                    _ => throw new InvalidOperationException("a constant's symbol " + n.X),
                };
                Emit(Op.I32Const, n.I, 0, r, at);
                break;
            case VK.I64: Emit(Op.I64Const, n.I, 0, null, at); break;
            case VK.F32: Emit(Op.F32Const, BitConverter.SingleToInt32Bits((float)n.D), 0, null, at); break;
            case VK.F64: Emit(Op.F64Const, BitConverter.DoubleToInt64Bits(n.D), 0, null, at); break;
            default: throw new InvalidOperationException("a constant of kind " + n.Kind);
        }
    }

    /// <summary>A value pushed: written again (a constant), or from its local.</summary>
    void Get(Node v, Node at)
    {
        if (Remat(v)) EmitConst(v, at);
        else Emit(Op.LocalGet, LocalOf(v), 0, null, at);
    }

    static readonly Op[] s_ops = BuildOps();

    static Op[] BuildOps()
    {
        var t = new Op[Enum.GetValues<LOp>().Max(o => (int)o) + 1];
        foreach (var o in Enum.GetValues<LOp>())
        {
            if (o == LOp.None) continue;
            var name = o switch
            {
                LOp.AtomicNotify => nameof(Op.MemoryAtomicNotify),
                LOp.AtomicWait32 => nameof(Op.MemoryAtomicWait32),
                LOp.AtomicWait64 => nameof(Op.MemoryAtomicWait64),
                _ => o.ToString(),
            };
            if (!Enum.TryParse<Op>(name, out var op)) throw new InvalidOperationException("no WASM instruction for the low operation " + o);
            t[(int)o] = op;
        }
        return t;
    }

    void EmitOp(Node n)
    {
        switch (n.Op)
        {
            case Opc.Const: EmitConst(n, n); break;
            case Opc.VarLd: Emit(Op.LocalGet, _varLocal[n.I], 0, null, n); break;
            case Opc.VarSt: Emit(Op.LocalSet, _varLocal[n.I], 0, null, n); break;
            case Opc.Select:
                // (an untyped select takes numbers and vectors; an exception handle needs the typed one)
                if (n.Kind == VK.Exn) throw new NotSupportedException("a select of exception handles");
                Emit(Op.Select, 0, 0, null, n);
                break;
            case Opc.Call:
                W.Body.Add(new Instr { Op = Op.Call, Ref = T.Fn((LowFunction)n.X!), Pos = n.Pos, Inl = n.Scope, Cause = n.Cause, Probes = n.Probes });
                break;
            case Opc.CallI:
                W.Body.Add(new Instr { Op = Op.CallIndirect, Ref = T.Type((LowSig)n.X!), Pos = n.Pos, Inl = n.Scope, Cause = n.Cause, Probes = n.Probes });
                break;
            case Opc.Lo:
            {
                var op = s_ops[(int)n.L];
                if (n.L is LOp.GlobalGet or LOp.GlobalSet) Emit(op, 0, 0, T.Global((LowGlobal)n.X!), n);
                else if (n.L is LOp.MemoryInit or LOp.DataDrop) Emit(op, 0, 0, T.Segment((LowData)n.X!), n);
                else if (LOps.HasOffset(n.L)) Emit(op, n.I, n.Sub, null, n);
                else if (n.L == LOp.F64x2ExtractLane) Emit(op, n.I, 0, null, n);
                else Emit(op, 0, 0, null, n);
                break;
            }
            default: throw new NotSupportedException($"{n.Op} is not an operation of the low stage");
        }
    }

    /// <summary>A node's value after its code: left on the stack, set to its local, or dropped.</summary>
    void Define(Node n)
    {
        if (!n.HasValue || _onStack.Contains(n)) return;
        if (Uses(n) == 0) Emit(Op.Drop, 0, 0, null, n);
        else Emit(Op.LocalSet, LocalOf(n), 0, null, n);
    }

    // ------------------------------------------------------------------ structure

    /// <summary>What a branch can go to while a level is written: a loop header's loop, a merge node's block, or the
    /// dispatch loop's top; a branch out of the level is the level around's (from the try node it is in).</summary>
    sealed class Ctx
    {
        public required StructLevel Level;
        public Ctx? Parent;
        public SNode? Owner;
        public readonly Dictionary<SNode, object> Loops = [], Follows = [];
        public (int local, object top, Dictionary<SNode, int> index)? Dispatch;
    }

    void EmitLevel(StructLevel lv, Ctx ctx)
    {
        if (lv.Irreducible) EmitDispatch(lv, ctx);
        else DoTree(lv.Entry, ctx);
    }

    void DoTree(SNode x, Ctx ctx)
    {
        var merges = x.DomChildren.Where(c => c.Merge).ToList(); // highest reverse postorder first
        if (x.LoopHeader)
        {
            var l = Open(Op.Loop);
            ctx.Loops[x] = l;
            NodeWithin(x, merges, 0, ctx);
            ctx.Loops.Remove(x);
            End();
        }
        else NodeWithin(x, merges, 0, ctx);
    }

    void NodeWithin(SNode x, List<SNode> ys, int i, Ctx ctx)
    {
        if (i == ys.Count) { EmitNode(x, ctx); return; }
        var y = ys[i];
        var b = Open(Op.Block);
        ctx.Follows[y] = b;
        NodeWithin(x, ys, i + 1, ctx);
        ctx.Follows.Remove(y);
        End();
        DoTree(y, ctx);
    }

    /// <summary>To the code of a block (its phis already set).</summary>
    void Goto(Ctx ctx, SNode from, Block target, Node at)
    {
        var to = ctx.Level.Map(target);
        if (to is XNode)
        {
            if (ctx.Parent == null) throw new InvalidOperationException($"a branch to {target}, outside the body");
            Goto(ctx.Parent, ctx.Owner!, target, at);
            return;
        }
        if (ctx.Dispatch is { } d) { Emit(Op.I32Const, d.index[to], 0, null, at); Emit(Op.LocalSet, d.local, 0, null, at); Emit(Op.Br, Depth(d.top), 0, null, at); return; }
        if (to.Rpo <= from.Rpo) { Emit(Op.Br, Depth(ctx.Loops[to]), 0, null, at); return; }
        if (to.Merge) { Emit(Op.Br, Depth(ctx.Follows[to]), 0, null, at); return; }
        DoTree(to, ctx);
    }

    /// <summary>The label a branch to the block can go to directly (a loop's or a merge node's), or null when the block's
    /// code is written where it is reached or the level dispatches.</summary>
    object? DirectLabel(Ctx ctx, SNode from, Block target)
    {
        var to = ctx.Level.Map(target);
        if (to is XNode) return ctx.Parent == null ? null : DirectLabel(ctx.Parent, ctx.Owner!, target);
        if (ctx.Dispatch != null) return null;
        if (to.Rpo <= from.Rpo) return ctx.Loops[to];
        if (to.Merge) return ctx.Follows[to];
        return null;
    }

    /// <summary>The phis' values on an edge, without those that are the phi itself.</summary>
    static List<(Node phi, Node value)> EdgeCopies(Block target, int predIndex)
    {
        var r = new List<(Node, Node)>();
        foreach (var p in target.Phis) if (p.A[predIndex] != p) r.Add((p, p.A[predIndex]));
        return r;
    }

    /// <summary>The phis set on an edge: every value read, then every phi set.</summary>
    void Copies(List<(Node phi, Node value)> copies, Node at)
    {
        foreach (var (_, v) in copies) Get(v, at);
        for (int i = copies.Count - 1; i >= 0; i--) Emit(Op.LocalSet, LocalOf(copies[i].phi), 0, null, at);
    }

    void Branch(Ctx ctx, SNode from, Block src, Block target, Node at, int rank = 0)
    {
        Copies(EdgeCopies(target, PredIndex(src, target, rank)), at);
        Goto(ctx, from, target, at);
    }

    /// <summary>The predecessor entry of an edge: the rank-th of the source's edges to the target.</summary>
    static int PredIndex(Block src, Block target, int rank)
    {
        for (int i = 0, r = 0; i < target.Preds.Count; i++) if (target.Preds[i] == src && r++ == rank) return i;
        throw new InvalidOperationException($"{src} has no edge {rank} to {target}");
    }

    /// <summary>The fallback for a level whose loops have several entries: every node of the level in a loop that
    /// dispatches on a local naming the node to run.</summary>
    void EmitDispatch(StructLevel lv, Ctx ctx)
    {
        int lbl = NewLocal(VK.I32);
        var index = new Dictionary<SNode, int>();
        for (int i = 0; i < lv.Nodes.Count; i++) index[lv.Nodes[i]] = i;
        Emit(Op.I32Const, 0); Emit(Op.LocalSet, lbl);
        var top = Open(Op.Loop);
        ctx.Dispatch = (lbl, top, index);
        var blocks = new object[lv.Nodes.Count];
        for (int i = lv.Nodes.Count - 1; i >= 0; i--) blocks[i] = Open(Op.Block);
        Emit(Op.LocalGet, lbl);
        Emit(Op.BrTable, Depth(blocks[^1]), 0, blocks.Take(blocks.Length - 1).Select(Depth).ToArray());
        for (int i = 0; i < lv.Nodes.Count; i++)
        {
            End();
            EmitNode(lv.Nodes[i], ctx);
            if (!EndsUnreachable()) Emit(Op.Unreachable);
        }
        End();
        ctx.Dispatch = null;
    }

    void EmitNode(SNode x, Ctx ctx)
    {
        if (x is TNode t) { EmitTry(t, ctx); return; }
        var b = ((BNode)x).B;
        foreach (var n in b.Code)
        {
            if (_skip.Contains(n)) continue;
            // (a catch's values were set where the catch took the exception)
            if (n.Op == Opc.CatchVal) continue;
            if (Remat(n)) continue;
            if (_pre.TryGetValue(n, out var pre)) foreach (var (v, u) in pre) Get(v, u);
            if (n.IsTerminator) { EmitTerminator(ctx, x, b, n); return; }
            EmitOp(n);
            Define(n);
        }
        throw new InvalidOperationException($"{b} has no terminator");
    }

    void EmitTerminator(Ctx ctx, SNode x, Block b, Node n)
    {
        switch (n.Op)
        {
            case Opc.Br:
            {
                // (the phis' values were pushed as the branch's operands)
                var copies = EdgeCopies(b.Succs[0], b.Succs[0].Preds.IndexOf(b));
                for (int i = copies.Count - 1; i >= 0; i--) Emit(Op.LocalSet, LocalOf(copies[i].phi), 0, null, n);
                Goto(ctx, x, b.Succs[0], n);
                return;
            }
            case Opc.BrIf:
            {
                Block s0 = b.Succs[0], s1 = b.Succs[1];
                // (the false edge to a block the true edge goes to as well is its second)
                int r1 = s0 == s1 ? 1 : 0;
                var c0 = EdgeCopies(s0, PredIndex(b, s0, 0));
                var c1 = EdgeCopies(s1, PredIndex(b, s1, r1));
                if (s0 == s1 && c0.Count == c1.Count && c0.Zip(c1).All(z => z.First == z.Second))
                {
                    Emit(Op.Drop, 0, 0, null, n);
                    Branch(ctx, x, b, s0, n);
                    return;
                }
                if (c0.Count == 0 && DirectLabel(ctx, x, s0) is { } l0)
                {
                    Emit(Op.BrIf, Depth(l0), 0, null, n);
                    Branch(ctx, x, b, s1, n, r1);
                    return;
                }
                if (c1.Count == 0 && DirectLabel(ctx, x, s1) is { } l1)
                {
                    Emit(Op.I32Eqz, 0, 0, null, n);
                    Emit(Op.BrIf, Depth(l1), 0, null, n);
                    Branch(ctx, x, b, s0, n);
                    return;
                }
                Open(Op.If, null, n);
                Branch(ctx, x, b, s0, n);
                Emit(Op.Else);
                Branch(ctx, x, b, s1, n, r1);
                End();
                return;
            }
            case Opc.Switch:
                EmitSwitch(ctx, x, b, n);
                return;
            case Opc.Ret: Emit(Op.Return, 0, 0, null, n); return;
            case Opc.Throw: Emit(Op.Throw, 0, 0, T.Tag((LowTag)n.X!), n); return;
            case Opc.Rethrow: Emit(Op.ThrowRef, 0, 0, null, n); return;
            case Opc.Unreachable: Emit(Op.Unreachable, 0, 0, null, n); return;
        }
        throw new NotSupportedException($"{n.Op} is not a terminator of the low stage");
    }

    /// <summary>A switch: a br_table to a block per distinct way out (its target and the phi values its edge sets), at
    /// whose end the phis are set and the target is gone to; a way out that sets no phi and whose target has a label of
    /// its own goes there directly.</summary>
    void EmitSwitch(Ctx ctx, SNode x, Block b, Node n)
    {
        var groups = new List<(Block target, List<(Node phi, Node value)> copies)>();
        var caseGroup = new int[b.Succs.Count];
        var seenOf = new Dictionary<Block, int>();
        // (the groups of each target, in the groups' order: the first that matches is the first of the list that does)
        var groupsOf = new Dictionary<Block, List<int>>();
        for (int k = 0; k < b.Succs.Count; k++)
        {
            var s = b.Succs[k];
            // (the k-th edge to s is s's predecessor entry of the same rank)
            int rank = seenOf.GetValueOrDefault(s);
            seenOf[s] = rank + 1;
            var copies = EdgeCopies(s, PredIndex(b, s, rank));
            if (!groupsOf.TryGetValue(s, out var of)) groupsOf[s] = of = [];
            int g = -1;
            foreach (int c in of)
                if (groups[c].copies.Count == copies.Count && groups[c].copies.Zip(copies).All(z => z.First == z.Second)) { g = c; break; }
            if (g < 0) { g = groups.Count; groups.Add((s, copies)); of.Add(g); }
            caseGroup[k] = g;
        }
        var direct = groups.Select(g => g.copies.Count == 0 ? DirectLabel(ctx, x, g.target) : null).ToArray();
        var labels = new object?[groups.Count];
        for (int g = groups.Count - 1; g >= 0; g--) if (direct[g] == null) labels[g] = Open(Op.Block, null, n);
        object LabelOf(int g) => direct[g] ?? labels[g]!;
        Get(n.A[0], n);
        var table = new int[b.Succs.Count - 1];
        for (int k = 0; k < table.Length; k++) table[k] = Depth(LabelOf(caseGroup[k]));
        Emit(Op.BrTable, Depth(LabelOf(caseGroup[^1])), 0, table, n);
        for (int g = 0; g < groups.Count; g++)
        {
            if (direct[g] != null) continue;
            End();
            Copies(groups[g].copies, n);
            Goto(ctx, x, groups[g].target, n);
        }
    }

    /// <summary>A try and its catches: a block per catch around the try_table (the first catch innermost), whose result
    /// is what the catch takes; the try's own level inside, every way out of it a branch to the label of its target;
    /// after each catch's block, its values to its caught values and its code.</summary>
    void EmitTry(TNode t, Ctx ctx)
    {
        var tr = t.Try;
        var hs = tr.Handlers;
        var landing = new object[hs.Count];
        for (int i = hs.Count - 1; i >= 0; i--)
        {
            var kinds = CaughtKinds(hs[i]);
            object? bt = kinds.Length switch
            {
                0 => null,
                1 => LowTranslation.Val(kinds[0]),
                _ => new FuncType([], kinds.Select(LowTranslation.Val).ToArray()),
            };
            landing[i] = Open(Op.Block, bt);
        }
        var info = new TryTableInfo();
        for (int i = 0; i < hs.Count; i++)
        {
            var h = hs[i];
            byte kind = h.Tag != null ? (byte)(h.CatchRef ? 1 : 0) : (byte)(h.CatchRef ? 3 : 2);
            info.Catches.Add(new CatchClause { Kind = kind, Tag = h.Tag == null ? null : T.Tag(h.Tag), Label = Depth(landing[i]) });
        }
        Open(Op.TryTable, info);
        var inner = new StructLevel(B, tr, tr.Entry, _inside);
        EmitLevel(inner, new Ctx { Level = inner, Parent = ctx, Owner = t });
        End();
        Emit(Op.Unreachable);
        for (int i = 0; i < hs.Count; i++)
        {
            End();
            var h = hs[i];
            var kinds = CaughtKinds(h);
            var vals = new Node?[kinds.Length];
            foreach (var n in h.Entry.Code)
                if (n.Op == Opc.CatchVal)
                {
                    int at = n.I >= 0 ? (int)n.I : kinds.Length - 1;
                    vals[at] = n;
                }
            for (int k = kinds.Length - 1; k >= 0; k--)
            {
                if (vals[k] is { } v && Uses(v) > 0) Emit(Op.LocalSet, LocalOf(v), 0, null, v);
                else Emit(Op.Drop);
            }
            Goto(ctx, t, h.Entry, h.Entry.Code[0]);
            if (!EndsUnreachable()) Emit(Op.Unreachable);
        }
    }

    /// <summary>What a catch takes: its exception kind's values, then the exception's handle when it takes that.</summary>
    static VK[] CaughtKinds(Region h)
    {
        var k = new List<VK>();
        if (h.Tag != null) k.AddRange(h.Tag.Sig.Params);
        if (h.CatchRef) k.Add(VK.Exn);
        return [.. k];
    }
}
