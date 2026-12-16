#nullable enable
using System;
using System.Collections.Generic;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Threading;
using Internal.TypeSystem;

// The flat IR (docs/MIDDLE-END-REARCH.md 3.1, stage 1): a body is arrays. Nodes, blocks, regions and variables are rows addressed by
// dense int indices that never change while the body lives (index = identity: a node removed is only out of its block's list); the
// lists of a body (a node's operands, a block's phis, code, successors and predecessors, a region's handlers, children and blocks,
// the body's blocks, regions and arguments) are segments of one int pool; the members a node names (its type, method, field,
// string, inlined frame) go through the body's operand table, so a later stage can put the holes of a template there. No node or
// block is an object, so nothing hashes one: side tables are arrays indexed by node or block. A body built is in a reentrant
// arena of the thread (Work.Rent); Freeze copies what is kept into exact arrays once, Release hands the arena back.
//
// Two versions say which analyses still hold: ShapeVersion moves on an edit of the control flow (a successor or predecessor list,
// the body's block list), ValueVersion on any other edit (a node's fields or operands, a block's phis or code). The analyses
// (uses, dominators) are cached against them and published once (a frozen body's are shared by every reader on every core).
namespace Il2Native.IL.Ir;

/// <summary>A list in a body's int pool: its first slot, its length and its room.</summary>
public struct FSeg { public int Start, Count, Cap; }

[Flags]
public enum FFlags : byte
{
    None = 0, Ovf = 1, Unsigned = 2, Volatile = 4, NonNullThis = 8,
    /// <summary>A node a plan inserted besides its Retain and Release (the keeper calls: Memory/Plan.cs), taken out when the body is planned again.</summary>
    Inserted = 16,
}

/// <summary>A node's row: as <see cref="Node"/>'s fields, the members by operand-table index (0: none), the operands a segment.</summary>
public struct FNodeRow
{
    public Opc Op;
    public VK Kind;
    public StackType SType;
    public byte Sub, Small;
    public FFlags Flags;
    /// <summary>The low stage's machine operation (Op == Opc.Lo): LOp, in the row's padding.</summary>
    public LOp L;
    /// <summary>In a low body (FBody.Stage == Stage.Low) three fields hold the low stage's own (no high field is read there): Inl the
    /// inlined call's scope (an index into LowModule.InlineScopes, 0 none: FNode.Scope), ILOffset the source position (an index into
    /// LowModule.Positions, -1 none: FNode.Pos), Type the IL2NATIVE_COUNT_RC cause (high 16 bits) and probes (low 16: FNode.Cause, Probes).</summary>
    public int Type, X, Inl;
    public long I;
    public double D;
    public int Args, Block, Id, ILOffset, Birth;
    /// <summary>Ownership: operand i's count moves into this operation (bit i) (Node.Moves; no part of the versions).</summary>
    public uint Moves;
}

public struct FBlockRow
{
    public int Id, ILStart, Region, Birth;
    public bool NoBranchFact;
    public int Phis, Code, Succs, Preds;
}

public struct FRegionRow
{
    public RegionKind Kind;
    /// <summary>The low stage's catch: whether its entry also gets the exception's handle (Region.CatchRef).</summary>
    public bool CatchRef;
    /// <summary>The low stage's catch's exception kind (a LowTag, by operand index; 0: every exception).</summary>
    public int Tag;
    public int Parent, Entry, Try, Filter, CatchType, Start, End;
    public int Handlers, Children, Blocks;
}

public struct FVarRow
{
    public VK Kind;
    public bool InFrame;
    public int Type, ArgIndex, Offset;
}

/// <summary>A handle of a flat list's element kind (a node, a block, a region): made from the body and the index, -1 the null one.</summary>
public interface IFHandle<T> where T : struct, IFHandle<T>
{
    static abstract T Make(FBody body, int ix);
    int Ix { get; }
    /// <summary>The body the handle is of (null: the null handle).</summary>
    FBody? Owner { get; }
}

/// <summary>The arrays a body is built in, rented from the thread's pool and handed back when the body is frozen or released
/// (nested imports rent one each: the pool is a stack per thread).</summary>
public sealed class FArena
{
    internal FNodeRow[] Nodes = new FNodeRow[256];
    internal FBlockRow[] Blocks = new FBlockRow[32];
    internal FRegionRow[] Regions = new FRegionRow[8];
    internal FVarRow[] Vars = new FVarRow[8];
    internal FSeg[] Segs = new FSeg[512];
    internal int[] Pool = new int[2048];
    internal object?[] Ops = new object?[64];
    internal int[] OpHash = new int[128];

    [ThreadStatic] static Stack<FArena>? t_free;

    public static FArena Rent() => t_free is { Count: > 0 } s ? s.Pop() : new FArena();

    public static void Return(FArena a, int opsUsed)
    {
        Array.Clear(a.Ops, 0, Math.Min(opsUsed, a.Ops.Length));
        Array.Clear(a.OpHash);
        (t_free ??= new Stack<FArena>()).Push(a);
    }
}

/// <summary>A method's body in the flat form.</summary>
public sealed class FBody : IIrVars
{
    public MethodDesc Method = null!;
    FArena? _arena;
    FNodeRow[] _nodes;
    FBlockRow[] _blocks;
    FRegionRow[] _regions;
    FVarRow[] _vars;
    FSeg[] _segs;
    int[] _pool;
    object?[] _ops;
    int[] _opHash;
    int _nodeCount, _blockCount, _regionCount, _varCount, _segCount, _poolLen, _opCount;
    readonly int _blockList, _regionList, _argList;
    int _root = -1;
    int _nextId, _edits, _births;
    int _shape, _value;
    bool _frozen;

    /// <summary>The method allocates on the shadow stack (localloc).</summary>
    public bool UsesLocAlloc;
    /// <summary>A filter reads a struct argument: the method's filters run in one pass (Body.FiltersOnePass).</summary>
    public bool FiltersOnePass;
    /// <summary>(temporary, stages 3-4) the thread's hash sequence when the body was begun: the adapter gives each node and block the hash
    /// the Node form had (HashSeq), so what is keyed by them downstream iterates as before.</summary>
    public readonly int HashBase;

    /// <summary>The low stage: the function the body is (its signature, name and facts); null for a high body.</summary>
    public LowFunction? Function;
    /// <summary>The stage the body is in: High (the importer's operations over .NET types) or Low (machine operations: Low/Verifier.cs).</summary>
    public Stage Stage;

    /// <summary>A body of the low stage for a function (ME-S2): its own arrays, small at first and grown as it is built (a low body
    /// lives from lowering to the back end, beside every other function's: no thread's arena is held that long).</summary>
    /// <summary>(like: a body the new one is made the size of, a copy's source: its arrays made once, not grown to it.)</summary>
    /// <summary>(arena: the body is built in an arena of the thread's, as a high body is (a lowering job's function), and moved into arrays of
    /// its own by <see cref="Settle"/> once the job has built it: its arrays grow in the arena, which keeps the largest it grew to, so a
    /// body's growth costs nothing past the first jobs and the body keeps only what it holds.)</summary>
    public FBody(LowFunction fn, FBody? like = null, bool arena = false)
    {
        Function = fn; Stage = Stage.Low; Method = null!;
        HashBase = 0;
        if (arena)
        {
            var a = _arena = FArena.Rent();
            _nodes = a.Nodes; _blocks = a.Blocks; _regions = a.Regions; _vars = a.Vars; _segs = a.Segs; _pool = a.Pool; _ops = a.Ops; _opHash = a.OpHash;
        }
        else if (like == null)
        {
            _nodes = new FNodeRow[16]; _blocks = new FBlockRow[4]; _regions = new FRegionRow[2]; _vars = new FVarRow[4];
            _segs = new FSeg[32]; _pool = new int[128];
        }
        else
        {
            // (a body's lists: three of its own, one per node (its operands) and four per block and three per region)
            int segs = 3 + like.NodeCount + 4 * like.BlockCount + 3 * like.RegionCount;
            _nodes = new FNodeRow[Math.Max(16, like.NodeCount)]; _blocks = new FBlockRow[Math.Max(4, like.BlockCount)];
            _regions = new FRegionRow[Math.Max(2, like.RegionCount)]; _vars = new FVarRow[Math.Max(4, like.VarCount)];
            _segs = new FSeg[Math.Max(32, segs)]; _pool = new int[Math.Max(128, 2 * like.LiveListLength + 2 * segs)];
        }
        if (!arena) { _ops = new object?[8]; _opHash = new int[16]; }
        _opCount = 1;
        _blockList = NewSeg(4); _regionList = NewSeg(2); _argList = NewSeg(fn.Sig.Params.Length);
    }

    public FBody(MethodDesc method)
    {
        Method = method;
        HashBase = HashSeq.Peek();
        var a = _arena = FArena.Rent();
        _nodes = a.Nodes; _blocks = a.Blocks; _regions = a.Regions; _vars = a.Vars; _segs = a.Segs; _pool = a.Pool; _ops = a.Ops; _opHash = a.OpHash;
        _opCount = 1;
        _blockList = NewSeg(8); _regionList = NewSeg(4); _argList = NewSeg(4);
    }

    // ---- counts, versions, identity

    public int NodeCount => _nodeCount;
    /// <summary>The elements of every list the body has, in all (not the pool's garbage).</summary>
    public int LiveListLength { get { int t = 0; for (int s = 0; s < _segCount; s++) t += _segs[s].Count; return t; } }
    public int BlockCount => _blockCount;
    public int RegionCount => _regionCount;
    public int VarCount => _varCount;
    /// <summary>Nodes and blocks made (the hash sequence's advance).</summary>
    public int Births => _births;
    public bool Frozen => _frozen;
    public int ShapeVersion => _shape;
    public int ValueVersion => _value;
    public int NextId() => _nextId++;
    /// <summary>(LowBuilder.Trial) the ids given back: the next id is this one again.</summary>
    public void SetNextId(int next) => _nextId = next;
    public int ValueCount => _nextId;
    /// <summary>Body.Version's count: a pass that changed the body says so.</summary>
    public int Version => _edits;
    public void Edited() => _edits++;

    internal void Shape() { if (_frozen) Thawed(); _shape++; }
    internal void Value() { if (_frozen) Thawed(); _value++; }
    static void Thawed() => throw new InvalidOperationException("a frozen flat body is edited");

    internal ref FNodeRow N(int ix) => ref _nodes[ix];
    internal ref FBlockRow B(int ix) => ref _blocks[ix];
    internal ref FRegionRow R(int ix) => ref _regions[ix];
    internal ref FVarRow V(int ix) => ref _vars[ix];

    // ---- the operand table

    /// <summary>The operand index of a member (0: null), one per object by reference.</summary>
    public int Op(object? o)
    {
        if (o == null) return 0;
        if (_opCount * 2 >= _opHash.Length) GrowOps();
        int mask = _opHash.Length - 1;
        int h = RuntimeHelpers.GetHashCode(o) & mask;
        for (; ; h = (h + 1) & mask)
        {
            int k = _opHash[h];
            if (k == 0) break;
            if (ReferenceEquals(_ops[k], o)) return k;
        }
        if (_frozen) Thawed();
        if (_opCount == _ops.Length) Array.Resize(ref _ops, _ops.Length * 2);
        _ops[_opCount] = o;
        _opHash[h] = _opCount;
        return _opCount++;
    }

    void GrowOps()
    {
        var t = new int[_opHash.Length * 2];
        int mask = t.Length - 1;
        for (int k = 1; k < _opCount; k++)
        {
            int h = RuntimeHelpers.GetHashCode(_ops[k]!) & mask;
            while (t[h] != 0) h = (h + 1) & mask;
            t[h] = k;
        }
        _opHash = t;
    }

    public object? Operand(int k) => _ops[k];
    public int OperandCount => _opCount;

    // ---- segments

    internal int NewSeg(int cap)
    {
        if (_segCount == _segs.Length) Array.Resize(ref _segs, _segs.Length * 2);
        if (_poolLen + cap > _pool.Length) Array.Resize(ref _pool, Math.Max(_pool.Length * 2, _poolLen + cap));
        _segs[_segCount] = new FSeg { Start = _poolLen, Count = 0, Cap = cap };
        _poolLen += cap;
        return _segCount++;
    }

    internal ref FSeg Seg(int s) => ref _segs[s];
    internal int[] PoolArray => _pool;

    /// <summary>Room for <paramref name="need"/> in the segment: moved to the pool's end, twice as long, when full.</summary>
    internal void Reserve(int s, int need)
    {
        ref var g = ref _segs[s];
        if (need <= g.Cap) return;
        int cap = Math.Max(4, Math.Max(g.Cap * 2, need));
        if (_poolLen + cap > _pool.Length) Array.Resize(ref _pool, Math.Max(_pool.Length * 2, _poolLen + cap));
        g = ref _segs[s];
        Array.Copy(_pool, g.Start, _pool, _poolLen, g.Count);
        g.Start = _poolLen; g.Cap = cap;
        _poolLen += cap;
    }

    // ---- making rows

    public FNode NewNode(Opc op, VK kind, StackType st, TypeDesc? type = null, object? x = null, int argCap = 0)
    {
        Value();
        if (_nodeCount == _nodes.Length) Array.Resize(ref _nodes, _nodes.Length * 2);
        int ix = _nodeCount++;
        _nodes[ix] = new FNodeRow { Op = op, Kind = kind, SType = st, Type = Op(type), X = Op(x), Args = NewSeg(argCap), Block = -1, ILOffset = -1, Birth = _births++ };
        return new FNode(this, ix);
    }

    public FBlock NewBlock(int id, int ilStart, FRegion region)
    {
        Value();
        if (_blockCount == _blocks.Length) Array.Resize(ref _blocks, _blocks.Length * 2);
        int ix = _blockCount++;
        _blocks[ix] = new FBlockRow { Id = id, ILStart = ilStart, Region = region.IsNull ? -1 : region.Ix, Birth = _births++, Phis = NewSeg(0), Code = NewSeg(4), Succs = NewSeg(2), Preds = NewSeg(2) };
        return new FBlock(this, ix);
    }

    public FRegion NewRegion(RegionKind kind)
    {
        Value();
        if (_regionCount == _regions.Length) Array.Resize(ref _regions, _regions.Length * 2);
        int ix = _regionCount++;
        _regions[ix] = new FRegionRow { Kind = kind, Parent = -1, Entry = -1, Try = -1, Filter = -1, Handlers = NewSeg(0), Children = NewSeg(0), Blocks = NewSeg(0) };
        return new FRegion(this, ix);
    }

    /// <summary>A node of a block (not put in its lists), its id the body's next, as the Node form's passes made one with an initializer:
    /// the operation, its kind, its operands, its block, its IL offset and inlined frame.</summary>
    public FNode Make(Opc op, VK kind, FBlock block, ReadOnlySpan<FNode> args = default, int ilOffset = -1, InlineFrame? inl = null,
        StackType st = StackType.None, TypeDesc? type = null, object? x = null)
    {
        var n = NewNode(op, kind, st, type, x, args.Length);
        var a = n.A;
        foreach (var v in args) a.Add(v);
        if (!block.IsNull) n.Block = block;
        n.Id = NextId();
        if (ilOffset != -1) n.ILOffset = ilOffset;
        if (inl != null) n.Inl = inl;
        return n;
    }

    /// <summary>A node of the low stage (the Node form's initializer, its fields named as there and set in the order given: a pass
    /// writes `body.Low(Opc.Br, VK.Void, block: b, id: body.NextId())` for `new Node { Op = Opc.Br, Kind = VK.Void, Block = b, Id = .. }`).
    /// Not in a block's lists: the pass puts it there.</summary>
    public FNode Low(Opc op, VK kind, ReadOnlySpan<FNode> a = default, object? x = null, long i = 0, double d = 0, LOp l = LOp.None, byte sub = 0,
        FBlock block = default, int id = 0, int pos = -1, int scope = 0, bool ovf = false, bool unsigned = false, byte small = 0, bool @volatile = false,
        bool nonNullThis = false, ushort cause = 0, ushort probes = 0, uint moves = 0)
    {
        var n = NewNode(op, kind, StackType.None, null, x, a.Length);
        if (a.Length > 0) n.A.AddRange(a);
        ref var r = ref _nodes[n.Ix];
        r.I = i; r.D = d; r.L = l; r.Sub = sub; r.Block = block.IsNull ? -1 : block.Ix; r.Id = id; r.ILOffset = pos; r.Inl = scope;
        r.Small = small; r.Type = (int)(((uint)cause << 16) | probes); r.Moves = moves;
        if (ovf) r.Flags |= FFlags.Ovf;
        if (unsigned) r.Flags |= FFlags.Unsigned;
        if (@volatile) r.Flags |= FFlags.Volatile;
        if (nonNullThis) r.Flags |= FFlags.NonNullThis;
        if (!block.IsNull && block.Body != this) throw new InvalidOperationException("a node put in another body's block");
        return n;
    }

    /// <summary>A block of the low stage, in none of the body's lists (Graph.NewBlock puts one in them).</summary>
    public FBlock LowBlock(int id = 0, FRegion region = default, int ilStart = 0, bool noBranchFact = false)
    {
        var b = NewBlock(id, ilStart, region);
        if (noBranchFact) b.NoBranchFact = true;
        return b;
    }

    /// <summary>A region of the low stage, in none of the lists.</summary>
    public FRegion LowRegion(RegionKind kind, FRegion parent = default, FBlock entry = default, FRegion @try = default, LowTag? tag = null, bool catchRef = false)
    {
        var r = NewRegion(kind);
        if (!parent.IsNull) r.Parent = parent;
        if (!entry.IsNull) r.Entry = entry;
        if (!@try.IsNull) r.Try = @try;
        if (tag != null) r.Tag = tag;
        if (catchRef) r.CatchRef = true;
        return r;
    }

    /// <summary>The variables from index n on taken out (LowBuilder.Trial: those its code added).</summary>
    public void TruncateVars(int n)
    {
        if (n >= _varCount) return;
        Value();
        _varCount = n;
    }

    /// <summary>The variables keep[i] says to keep, in order, renumbered from 0 (Graph.CompactVars); map[i] the new index, -1 gone.</summary>
    public void KeepVars(bool[] keep, int[] map)
    {
        Value();
        int w = 0;
        for (int i = 0; i < _varCount; i++)
        {
            if (!keep[i]) { map[i] = -1; continue; }
            map[i] = w;
            if (w != i) _vars[w] = _vars[i];
            w++;
        }
        _varCount = w;
    }

    /// <summary>A variable of the low stage (its kind, no type).</summary>
    public FVar NewVar(VK kind)
    {
        Value();
        if (_varCount == _vars.Length) Array.Resize(ref _vars, _vars.Length * 2);
        int ix = _varCount++;
        _vars[ix] = new FVarRow { Kind = kind, ArgIndex = -1 };
        return new FVar(this, ix);
    }

    public FVar NewVar(VK kind, TypeDesc type)
    {
        Value();
        if (_varCount == _vars.Length) Array.Resize(ref _vars, _vars.Length * 2);
        int ix = _varCount++;
        _vars[ix] = new FVarRow { Kind = kind, Type = Op(type), ArgIndex = -1 };
        return new FVar(this, ix);
    }

    // ---- the body's lists

    public FList<FBlock> Blocks => new(this, _blockList, true);
    internal int BlockListSeg => _blockList;
    public FList<FRegion> Regions => new(this, _regionList, true);
    public FList<FNode> Args => new(this, _argList, false);
    public FRegion Root { get => FRegion.Make(this, _root); set { Shape(); _root = value.IsNull ? -1 : value.Ix; } }
    public FVar Var(int ix) => new(this, ix);
    /// <summary>The variables as a list by index (Var).</summary>
    public FVarList Vars => new(this);
    public TypeDesc? VarType(int ix) => (TypeDesc?)_ops[_vars[ix].Type];
    public FNode Node(int ix) => new(this, ix);
    public FBlock Block(int ix) => new(this, ix);

    /// <summary>Every node in the blocks, each block's phis then its code (Body.Nodes' order): a foreach over it allocates nothing
    /// (FNodeWalk), a LINQ call or an IEnumerable gets the iterator below, as before.</summary>
    public FNodeWalk Nodes() => new(this);

    internal IEnumerable<FNode> NodesIterator()
    {
        foreach (var b in Blocks)
        {
            foreach (var n in b.Phis) yield return n;
            foreach (var n in b.Code) yield return n;
        }
    }

    /// <summary>The blocks of the body's list that lie on a cycle of its flow (a successor path back to themselves), by block index.</summary>
    public bool[] OnCycle()
    {
        var r = new bool[_blockCount];
        var seen = new bool[_blockCount];
        var work = new Stack<int>();
        foreach (var b in Blocks)
        {
            Array.Clear(seen);
            work.Clear();
            foreach (int s in b.Succs.Ixs) work.Push(s);
            while (work.Count > 0)
            {
                int x = work.Pop();
                if (x == b.Ix) { r[x] = true; break; }
                if (seen[x]) continue;
                seen[x] = true;
                foreach (int s in Block(x).Succs.Ixs) work.Push(s);
            }
        }
        return r;
    }

    // ---- life

    /// <summary>The frozen body this one is an editable copy of (<see cref="Thaw"/> with held: a lowering job's copy of the solve's body, the
    /// same nodes by index and id), or null.</summary>
    public FBody? HeldFrom { get; private set; }

    FBody(FBody src, bool held)
    {
        Method = src.Method;
        HashBase = src.HashBase;
        UsesLocAlloc = src.UsesLocAlloc; FiltersOnePass = src.FiltersOnePass;
        var a = _arena = FArena.Rent();
        _nodes = Fit(a.Nodes, src._nodeCount); Array.Copy(src._nodes, _nodes, src._nodeCount);
        _blocks = Fit(a.Blocks, src._blockCount); Array.Copy(src._blocks, _blocks, src._blockCount);
        _regions = Fit(a.Regions, src._regionCount); Array.Copy(src._regions, _regions, src._regionCount);
        _vars = Fit(a.Vars, src._varCount); Array.Copy(src._vars, _vars, src._varCount);
        _segs = Fit(a.Segs, src._segCount); Array.Copy(src._segs, _segs, src._segCount);
        _pool = Fit(a.Pool, src._poolLen); Array.Copy(src._pool, _pool, src._poolLen);
        _ops = Fit(a.Ops, src._opCount); Array.Copy(src._ops, _ops, src._opCount);
        _opHash = a.OpHash;
        int need = (int)BitOperations.RoundUpToPowerOf2((uint)(src._opCount * 2 + 2));
        if (_opHash.Length < need) _opHash = new int[need]; else Array.Clear(_opHash);
        int mask = _opHash.Length - 1;
        for (int k = 1; k < src._opCount; k++)
        {
            int h = RuntimeHelpers.GetHashCode(_ops[k]!) & mask;
            while (_opHash[h] != 0) h = (h + 1) & mask;
            _opHash[h] = k;
        }
        _nodeCount = src._nodeCount; _blockCount = src._blockCount; _regionCount = src._regionCount; _varCount = src._varCount;
        _segCount = src._segCount; _poolLen = src._poolLen; _opCount = src._opCount;
        _blockList = src._blockList; _regionList = src._regionList; _argList = src._argList;
        _root = src._root; _nextId = src._nextId; _edits = src._edits; _births = src._births;
        if (held) HeldFrom = src;
    }

    static T[] Fit<T>(T[] a, int n) => a.Length >= n ? a : new T[Math.Max(n, a.Length * 2)];

    // ---- text (Body.Dump and Body.Format's)

    public string Dump()
    {
        var sb = new System.Text.StringBuilder();
        foreach (var b in Blocks)
        {
            sb.Append($"{b} [{b.Region}] preds({string.Join(",", b.Preds)}) succs({string.Join(",", b.Succs)})").Append('\n');
            foreach (var n in b.Phis) sb.Append("  ").Append(Format(n)).Append('\n');
            foreach (var n in b.Code) sb.Append("  ").Append(Format(n)).Append('\n');
        }
        return sb.ToString();
    }

    public static string Format(FNode n)
    {
        var sb = new System.Text.StringBuilder();
        if (n.HasValue) sb.Append($"v{n.Id}:{n.Kind} = ");
        sb.Append(n.Op);
        switch (n.Op)
        {
            case Opc.Bin: sb.Append('.').Append((BinOp)n.Sub); break;
            case Opc.Cmp: sb.Append('.').Append((CmpOp)n.Sub); break;
            case Opc.Un: sb.Append('.').Append((UnOp)n.Sub); break;
            case Opc.Conv: sb.Append('.').Append((VK)n.Sub); break;
            case Opc.Call: sb.Append('.').Append((CallKind)n.Sub); break;
        }
        if (n.Ovf) sb.Append(".ovf");
        if (n.Unsigned) sb.Append(".un");
        if (n.Op == Opc.Const) sb.Append(' ').Append(n.Kind is VK.F32 or VK.F64 ? n.D.ToString(System.Globalization.CultureInfo.InvariantCulture) : n.I.ToString());
        if (n.Op is Opc.Arg or Opc.VarLd or Opc.VarSt) sb.Append(' ').Append(n.I);
        if (n.X != null) sb.Append(" <").Append(n.X).Append('>');
        foreach (var a in n.A) sb.Append(' ').Append(a);
        if (n.Moves != 0) sb.Append(" moves=").Append(n.Moves);
        return sb.ToString();
    }

    // ---- the passes' tables of this body (one per type: the plan's keeps, the extra bases, the inliner's source facts, ...): the body's
    // own, made and read by the one job that edits it, so no table keyed by bodies (and no lock) is shared between jobs. A copy has none.
    (Type Key, object Value)[]? _side;

    /// <summary>This body's table of type T (null: none made).</summary>
    public T? Side<T>() where T : class
    {
        if (_side != null) foreach (var (k, v) in _side) if (k == typeof(T)) return (T)v;
        return null;
    }

    /// <summary>This body's table of type T, made when it has none. Refused on a frozen body (it is read by every job).</summary>
    public T SideOrNew<T>() where T : class, new()
    {
        if (Side<T>() is { } t) return t;
        SetSide(new T());
        return Side<T>()!;
    }

    /// <summary>Sets (null: removes) this body's table of type T. Refused on a frozen body.</summary>
    public void SetSide<T>(T? value) where T : class
    {
        if (_frozen) throw new InvalidOperationException("a frozen body has no tables of its own");
        var l = _side == null ? new List<(Type, object)>() : new List<(Type, object)>(_side);
        l.RemoveAll(e => e.Item1 == typeof(T));
        if (value != null) l.Add((typeof(T), value));
        _side = l.Count == 0 ? null : l.ToArray();
    }

    /// <summary>An editable copy of a frozen body in an arena of this thread's (the same rows at the same indices: every node, block, region
    /// and variable keeps its index and id): a lowering job's or a prototype's body, released (Release) once it is lowered.
    /// <paramref name="held"/>: the copy is the frozen body's for the facts by node id (HeldFrom).</summary>
    public FBody Thaw(bool held = true)
    {
        if (!_frozen) throw new InvalidOperationException("only a frozen flat body is thawed");
        return new FBody(this, held);
    }

    /// <summary>The body kept: its rows and lists copied once into exact arrays (each list compacted to its length, in the pool's order
    /// of the lists), the arena handed back; edits are refused from here on.</summary>
    public void Freeze()
    {
        if (_frozen) return;
        int total = 0;
        for (int s = 0; s < _segCount; s++) total += _segs[s].Count;
        var pool = new int[total];
        var segs = new FSeg[_segCount];
        int at = 0;
        for (int s = 0; s < _segCount; s++)
        {
            var g = _segs[s];
            Array.Copy(_pool, g.Start, pool, at, g.Count);
            segs[s] = new FSeg { Start = at, Count = g.Count, Cap = g.Count };
            at += g.Count;
        }
        var nodes = _nodes.AsSpan(0, _nodeCount).ToArray();
        var blocks = _blocks.AsSpan(0, _blockCount).ToArray();
        var regions = _regions.AsSpan(0, _regionCount).ToArray();
        var vars = _vars.AsSpan(0, _varCount).ToArray();
        var ops = _ops.AsSpan(0, _opCount).ToArray();
        var hash = new int[Math.Max(4, (int)BitOperations.RoundUpToPowerOf2((uint)(_opCount * 2 + 1)))];
        int mask = hash.Length - 1;
        for (int k = 1; k < _opCount; k++)
        {
            int h = RuntimeHelpers.GetHashCode(ops[k]!) & mask;
            while (hash[h] != 0) h = (h + 1) & mask;
            hash[h] = k;
        }
        GiveBack();
        _nodes = nodes; _blocks = blocks; _regions = regions; _vars = vars;
        _segs = segs; _pool = pool; _poolLen = total;
        _ops = ops; _opHash = hash;
        _frozen = true;
    }

    /// <summary>A low body built in a thread's arena (the arena constructor) moved into arrays of its own, the arena handed back: each list
    /// compacted to its length in the pool's order of the lists (a list taken out of use leaves nothing), the rows and lists with a little
    /// room for what is added after (the function's end, FinishBodies; the passes' edits grow them as before). Nothing else changes: every
    /// row keeps its index, every list its segment number, the operand table its indices. No effect on a body with no arena.</summary>
    public void Settle()
    {
        if (_arena == null || _frozen) return;
        int total = 0;
        for (int s = 0; s < _segCount; s++) total += _segs[s].Count;
        var pool = new int[total + Math.Max(64, total / 4)];
        var segs = new FSeg[_segCount + Math.Max(16, _segCount / 16)];
        int at = 0;
        for (int s = 0; s < _segCount; s++)
        {
            var g = _segs[s];
            Array.Copy(_pool, g.Start, pool, at, g.Count);
            segs[s] = new FSeg { Start = at, Count = g.Count, Cap = g.Count };
            at += g.Count;
        }
        var nodes = Room(_nodes, _nodeCount, Math.Max(4, _nodeCount / 4));
        var blocks = Room(_blocks, _blockCount, 2);
        var regions = Room(_regions, _regionCount, 1);
        var vars = Room(_vars, _varCount, 2);
        var ops = Room(_ops, _opCount, 4);
        // (the operand table's hash made again at the size Op keeps it: more than twice the operands)
        var hash = new int[Math.Max(16, (int)BitOperations.RoundUpToPowerOf2((uint)(_opCount * 2 + 2)))];
        int mask = hash.Length - 1;
        for (int k = 1; k < _opCount; k++)
        {
            int h = RuntimeHelpers.GetHashCode(ops[k]!) & mask;
            while (hash[h] != 0) h = (h + 1) & mask;
            hash[h] = k;
        }
        GiveBack();
        _nodes = nodes; _blocks = blocks; _regions = regions; _vars = vars;
        _segs = segs; _pool = pool; _poolLen = total;
        _ops = ops; _opHash = hash;
    }

    static T[] Room<T>(T[] a, int n, int room) { var r = new T[n + room]; Array.Copy(a, r, n); return r; }

    /// <summary>The body is no longer needed (a lowering job's copy once lowered, a specialised import once its Node form is made): the arena goes back.</summary>
    public void Release()
    {
        if (_frozen || _arena == null) return;
        GiveBack();
        _nodes = []; _blocks = []; _regions = []; _vars = []; _segs = []; _pool = []; _ops = []; _opHash = [];
        _nodeCount = _blockCount = _regionCount = _varCount = _segCount = _opCount = 0;
        _frozen = true;
    }

    void GiveBack()
    {
        if (_arena is not { } a) return;
        // (the arena keeps the largest arrays the body grew to)
        a.Nodes = Bigger(a.Nodes, _nodes); a.Blocks = Bigger(a.Blocks, _blocks); a.Regions = Bigger(a.Regions, _regions);
        a.Vars = Bigger(a.Vars, _vars); a.Segs = Bigger(a.Segs, _segs); a.Pool = Bigger(a.Pool, _pool);
        a.Ops = Bigger(a.Ops, _ops); a.OpHash = Bigger(a.OpHash, _opHash);
        FArena.Return(a, a.Ops.Length);
        _arena = null;
    }

    static T[] Bigger<T>(T[] a, T[] b) => b.Length > a.Length ? b : a;

    // ---- analyses, cached against the versions

    sealed class Cached(long key, object value) { public readonly long Key = key; public readonly object Value = value; }
    Cached? _uses, _dom, _index, _lowDom, _lowLoops, _lowCensus;

    /// <summary>The low stage's loops (Graph.Loops), made once per shape version: what they are made of (the blocks, their edges, the
    /// dominators) is the body's shape. The value is read only: a pass that needs a set of its own copies it.</summary>
    public T LowLoops<T>(Func<FBody, T> make) where T : class => Get(ref _lowLoops, (long)_shape << 32, make);

    /// <summary>The low stage's census of what the body holds (Graph.Census), made once per version (shape and value: any edit of a node,
    /// a list or the flow moves one).</summary>
    public T LowCensus<T>(Func<FBody, T> make) where T : class => Get(ref _lowCensus, Key, make);

    /// <summary>The census kept for the body's version now, or null when none is (nothing is made).</summary>
    public T? KeptLowCensus<T>() where T : class => Volatile.Read(ref _lowCensus) is { } c && c.Key == Key ? (T)c.Value : null;

    /// <summary>The low stage's dominators (exception edges included: LowVerifier's rule), made once per shape version: what they are
    /// made of (the block list, each block's successors and region, the regions' kinds, parents, tries, handlers and entries) is the
    /// body's shape (FBlock.Region, FRegion's setters and lists, the successor lists move it).</summary>
    public Dominance LowDominance => Get(ref _lowDom, (long)_shape << 32, static b => Dominance.Of(b));

    long Key => ((long)_shape << 32) | (uint)_value;

    T Get<T>(ref Cached? slot, long key, Func<FBody, T> make) where T : class
    {
        var c = Volatile.Read(ref slot);
        if (c != null && c.Key == key) return (T)c.Value;
        var v = make(this);
        Volatile.Write(ref slot, new Cached(key, v));
        return v;
    }

    /// <summary>Each node's users (the nodes of the blocks that take it as an operand, once per operand slot, in Nodes' order).</summary>
    public FUses Uses => Get(ref _uses, Key, static b => new FUses(b));

    /// <summary>Reverse post order along the successors from the first block, and the immediate dominators (Cooper, Harvey, Kennedy).</summary>
    public FDominators Dominators => Get(ref _dom, (long)_shape << 32, static b => new FDominators(b));

    /// <summary>Each node's block, each predecessor slot's place, each variable's loads and stores, the regions' entries and each try
    /// entry's handler entries (<see cref="FIndex"/>).</summary>
    public FIndex Index => Get(ref _index, Key, static b => new FIndex(b));
}

/// <summary>What a body's lists give by index, made once per version (a frozen body's once, for every solve of it on every core):
/// <list type="bullet">
/// <item>each node's block: the block whose phis or code hold it (the last in the body's block order; -1: none);</item>
/// <item>a place for each predecessor slot of every block (<see cref="PredBase"/>: a block's first, its slots after it);</item>
/// <item>each variable's loads (VarLd) and stores (VarSt), by slot, in Nodes' order;</item>
/// <item>the entries of the regions of the body's list, and the entries of each try's handlers and filters, by the try's entry
/// (in the region list's order).</item>
/// </list></summary>
public sealed class FIndex
{
    /// <summary>The block that holds each node, by node index (-1: in no block of the body's list).</summary>
    public readonly int[] BlockOf;
    /// <summary>Each block's first predecessor slot, by block index (its slots are the next Preds.Count); <see cref="PredSlots"/> in all.</summary>
    public readonly int[] PredBase;
    public readonly int PredSlots;
    /// <summary>The entry of a region of the body's list, by block index.</summary>
    public readonly bool[] RegionEntry;
    readonly int[] _ldStart, _ld, _stStart, _st, _hStart, _h;

    internal FIndex(FBody b)
    {
        int nn = b.NodeCount, nb = b.BlockCount, nv = b.VarCount;
        BlockOf = new int[nn];
        Array.Fill(BlockOf, -1);
        _ldStart = new int[nv + 1]; _stStart = new int[nv + 1];
        foreach (var bk in b.Blocks)
        {
            foreach (int x in bk.Phis.Ixs) { BlockOf[x] = bk.Ix; Count(b, x); }
            foreach (int x in bk.Code.Ixs) { BlockOf[x] = bk.Ix; Count(b, x); }
        }
        for (int i = 0; i < nv; i++) { _ldStart[i + 1] += _ldStart[i]; _stStart[i + 1] += _stStart[i]; }
        _ld = new int[_ldStart[nv]]; _st = new int[_stStart[nv]];
        var lf = (int[])_ldStart.Clone(); var sf = (int[])_stStart.Clone();
        foreach (var bk in b.Blocks)
        {
            foreach (int x in bk.Phis.Ixs) Fill(b, x, lf, sf);
            foreach (int x in bk.Code.Ixs) Fill(b, x, lf, sf);
        }
        PredBase = new int[nb];
        int slots = 0;
        for (int i = 0; i < nb; i++) { PredBase[i] = slots; slots += b.Block(i).Preds.Count; }
        PredSlots = slots;
        RegionEntry = new bool[nb];
        _hStart = new int[nb + 1];
        foreach (var r in b.Regions)
        {
            if (!r.Entry.IsNull) RegionEntry[r.Entry.Ix] = true;
            if (IsHandlerOf(r) is int t) _hStart[t + 1]++;
        }
        for (int i = 0; i < nb; i++) _hStart[i + 1] += _hStart[i];
        _h = new int[_hStart[nb]];
        var hf = (int[])_hStart.Clone();
        foreach (var r in b.Regions) if (IsHandlerOf(r) is int t) _h[hf[t]++] = r.Entry.Ix;

        void Count(FBody body, int x)
        {
            ref var row = ref body.N(x);
            if (row.Op == Opc.VarLd && (ulong)row.I < (ulong)nv) _ldStart[row.I + 1]++;
            else if (row.Op == Opc.VarSt && (ulong)row.I < (ulong)nv) _stStart[row.I + 1]++;
        }
        void Fill(FBody body, int x, int[] lf, int[] sf)
        {
            ref var row = ref body.N(x);
            if (row.Op == Opc.VarLd && (ulong)row.I < (ulong)nv) _ld[lf[row.I]++] = x;
            else if (row.Op == Opc.VarSt && (ulong)row.I < (ulong)nv) _st[sf[row.I]++] = x;
        }
    }

    /// <summary>A handler's or a filter's try entry (the block its own entry is run with), or null.</summary>
    static int? IsHandlerOf(FRegion r) => (r.IsHandler || r.Kind == RegionKind.Filter) && !r.Try.IsNull && !r.Try.Entry.IsNull && !r.Entry.IsNull ? r.Try.Entry.Ix : null;

    /// <summary>A variable's loads, node indices in Nodes' order (none for a slot out of the body's variables).</summary>
    public ReadOnlySpan<int> Loads(long slot) => (ulong)slot < (ulong)(_ldStart.Length - 1) ? _ld.AsSpan(_ldStart[slot], _ldStart[slot + 1] - _ldStart[slot]) : default;
    /// <summary>A variable's stores, node indices in Nodes' order.</summary>
    public ReadOnlySpan<int> Stores(long slot) => (ulong)slot < (ulong)(_stStart.Length - 1) ? _st.AsSpan(_stStart[slot], _stStart[slot + 1] - _stStart[slot]) : default;
    /// <summary>The entries of the handlers and filters of the try whose entry is this block.</summary>
    public ReadOnlySpan<int> HandlersOf(int block) => _h.AsSpan(_hStart[block], _hStart[block + 1] - _hStart[block]);
}

/// <summary>A node of a flat body: the body and the index; the fields read and written in the body's row.</summary>
public readonly struct FNode : IFHandle<FNode>, IEquatable<FNode>, IIrNode<FNode>
{
    public readonly FBody Body;
    public readonly int Ix;
    public FNode(FBody body, int ix) { Body = body; Ix = ix; }
    public static FNode Make(FBody body, int ix) => ix < 0 ? default : new FNode(body, ix);
    int IFHandle<FNode>.Ix => Body == null ? -1 : Ix;
    FBody? IFHandle<FNode>.Owner => Body;
    public bool IsNull => Body == null;

    ref FNodeRow R => ref Body.N(Ix);
    public Opc Op { get => R.Op; set { Body.Value(); R.Op = value; } }
    public VK Kind { get => R.Kind; set { Body.Value(); R.Kind = value; } }
    public StackType SType { get => R.SType; set { Body.Value(); R.SType = value; } }
    public TypeDesc? Type { get => (TypeDesc?)Body.Operand(R.Type); set { int k = Body.Op(value); Body.Value(); R.Type = k; } }
    public object? X { get => Body.Operand(R.X); set { int k = Body.Op(value); Body.Value(); R.X = k; } }
    public InlineFrame? Inl { get => (InlineFrame?)Body.Operand(R.Inl); set { int k = Body.Op(value); Body.Value(); R.Inl = k; } }
    /// <summary>The operand-table indices of the type and the member.</summary>
    public int TypeRef => R.Type;
    public int XRef => R.X;
    public long I { get => R.I; set { Body.Value(); R.I = value; } }
    public double D { get => R.D; set { Body.Value(); R.D = value; } }
    public byte Sub { get => R.Sub; set { Body.Value(); R.Sub = value; } }
    public byte Small { get => R.Small; set { Body.Value(); R.Small = value; } }
    public bool Ovf { get => (R.Flags & FFlags.Ovf) != 0; set => Flag(FFlags.Ovf, value); }
    public bool Unsigned { get => (R.Flags & FFlags.Unsigned) != 0; set => Flag(FFlags.Unsigned, value); }
    public bool Volatile { get => (R.Flags & FFlags.Volatile) != 0; set => Flag(FFlags.Volatile, value); }
    public bool NonNullThis { get => (R.Flags & FFlags.NonNullThis) != 0; set => Flag(FFlags.NonNullThis, value); }
    /// <summary>A node a plan inserted besides its Retain and Release (Memory/Plan.cs MarkInserted).</summary>
    public bool Inserted { get => (R.Flags & FFlags.Inserted) != 0; set => Flag(FFlags.Inserted, value); }
    /// <summary>Ownership: operand i's count moves into this operation (bit i). No part of the versions: no analysis reads it (a plan's
    /// strip clears it, Memory/Owners.cs FlowLocal), so setting it moves neither version.</summary>
    public uint Moves { get => R.Moves; set { if (Body.Frozen) throw new InvalidOperationException("a frozen flat body is edited"); R.Moves = value; } }
    void Flag(FFlags f, bool on) { Body.Value(); ref var r = ref R; r.Flags = on ? r.Flags | f : r.Flags & ~f; }
    public int Id { get => R.Id; set { Body.Value(); R.Id = value; } }
    public int ILOffset { get => R.ILOffset; set { Body.Value(); R.ILOffset = value; } }
    public int Birth => R.Birth;
    /// <summary>The low stage's machine operation (Op == Opc.Lo).</summary>
    public LOp L { get => R.L; set { Body.Value(); R.L = value; } }
    /// <summary>The low stage: the source position the node's code has (an index into LowModule.Positions; -1 none), in the row's
    /// ILOffset (FNodeRow.Type's note).</summary>
    public int Pos { get => R.ILOffset; set { Body.Value(); R.ILOffset = value; } }
    /// <summary>The low stage: the inlined call the node came with (an index into LowModule.InlineScopes; 0 none), in the row's Inl.</summary>
    public int Scope { get => R.Inl; set { Body.Value(); R.Inl = value; } }
    /// <summary>The low stage, IL2NATIVE_COUNT_RC: a count call's cause, and the reference values the source pushed before it (the
    /// row's Type: cause high, probes low).</summary>
    public ushort Cause { get => (ushort)((uint)R.Type >> 16); set { Body.Value(); R.Type = (int)(((uint)value << 16) | ((uint)R.Type & 0xFFFF)); } }
    public ushort Probes { get => (ushort)R.Type; set { Body.Value(); R.Type = (int)(((uint)R.Type & 0xFFFF0000u) | value); } }
    public FBlock Block { get => FBlock.Make(Body, R.Block); set { if (!value.IsNull && !ReferenceEquals(value.Body, Body)) Foreign(); Body.Value(); R.Block = value.IsNull ? -1 : value.Ix; } }
    static void Foreign() => throw new InvalidOperationException("a node put in another body's block");
    public bool HasBlock => R.Block >= 0;

    /// <summary>The operands (a phi's null one: the default node).</summary>
    public FList<FNode> A => new(Body, R.Args, false);
    public int ArgCount => Body.Seg(R.Args).Count;
    public FNode Arg(int i) => A[i];
    public static bool Nil(FNode n) => n.Body == null;
    public void SetArgs(params ReadOnlySpan<FNode> args)
    {
        var a = A;
        a.Clear();
        foreach (var x in args) a.Add(x);
    }

    public bool IsPhi => Op == Opc.Phi;
    public bool IsTerminator => Op >= Opc.Br;
    public bool HasValue => Kind != VK.Void;

    public bool Equals(FNode o) => Ix == o.Ix && ReferenceEquals(Body, o.Body);
    public override bool Equals(object? o) => o is FNode n && Equals(n);
    public override int GetHashCode() => Body == null ? -1 : Ix;
    public static bool operator ==(FNode a, FNode b) => a.Equals(b);
    public static bool operator !=(FNode a, FNode b) => !a.Equals(b);
    public override string ToString() => IsNull ? "null" : "v" + Id;
}

public readonly struct FBlock : IFHandle<FBlock>, IEquatable<FBlock>
{
    public readonly FBody Body;
    public readonly int Ix;
    public FBlock(FBody body, int ix) { Body = body; Ix = ix; }
    public static FBlock Make(FBody body, int ix) => ix < 0 ? default : new FBlock(body, ix);
    int IFHandle<FBlock>.Ix => Body == null ? -1 : Ix;
    FBody? IFHandle<FBlock>.Owner => Body;
    public bool IsNull => Body == null;

    ref FBlockRow R => ref Body.B(Ix);
    public int Id { get => R.Id; set { Body.Value(); R.Id = value; } }
    public int ILStart { get => R.ILStart; set { Body.Value(); R.ILStart = value; } }
    public bool NoBranchFact { get => R.NoBranchFact; set { Body.Value(); R.NoBranchFact = value; } }
    public FRegion Region { get => FRegion.Make(Body, R.Region); set { Body.Shape(); R.Region = value.IsNull ? -1 : value.Ix; } }
    public int Birth => R.Birth;
    public FList<FNode> Phis => new(Body, R.Phis, false);
    public FList<FNode> Code => new(Body, R.Code, false);
    public FList<FBlock> Succs => new(Body, R.Succs, true);
    public FList<FBlock> Preds => new(Body, R.Preds, true);
    /// <summary>The phis, then the code: Phis.Concat(Code) as a value (no box of either list, no iterator object).</summary>
    public FBlockNodes PhisThenCode() => new(this);
    /// <summary>The last node of the code when it is a terminator (default: none).</summary>
    public FNode Term { get { var c = Code; return c.Count > 0 && c[^1].IsTerminator ? c[^1] : default; } }
    /// <summary>Term as Node.Term gives it: null when the code ends in no terminator.</summary>
    public FNode? TermOrNull { get { var t = Term; return t.IsNull ? null : t; } }

    public bool Equals(FBlock o) => Ix == o.Ix && ReferenceEquals(Body, o.Body);
    public override bool Equals(object? o) => o is FBlock n && Equals(n);
    public override int GetHashCode() => Body == null ? -1 : Ix;
    public static bool operator ==(FBlock a, FBlock b) => a.Equals(b);
    public static bool operator !=(FBlock a, FBlock b) => !a.Equals(b);
    public override string ToString() => "b" + Id;
}

public readonly struct FRegion : IFHandle<FRegion>, IEquatable<FRegion>
{
    public readonly FBody Body;
    public readonly int Ix;
    public FRegion(FBody body, int ix) { Body = body; Ix = ix; }
    public static FRegion Make(FBody body, int ix) => ix < 0 ? default : new FRegion(body, ix);
    int IFHandle<FRegion>.Ix => Body == null ? -1 : Ix;
    FBody? IFHandle<FRegion>.Owner => Body;
    public bool IsNull => Body == null;

    ref FRegionRow R => ref Body.R(Ix);
    // (a region's kind, parent, entry, try and lists are the body's shape: the low stage's dominators read them, FBody.LowDominance)
    public RegionKind Kind { get => R.Kind; set { Body.Shape(); R.Kind = value; } }
    public FRegion Parent { get => Make(Body, R.Parent); set { Body.Shape(); R.Parent = value.IsNull ? -1 : value.Ix; } }
    public FBlock Entry { get => FBlock.Make(Body, R.Entry); set { Body.Shape(); R.Entry = value.IsNull ? -1 : value.Ix; } }
    public FRegion Try { get => Make(Body, R.Try); set { Body.Shape(); R.Try = value.IsNull ? -1 : value.Ix; } }
    public FRegion Filter { get => Make(Body, R.Filter); set { Body.Value(); R.Filter = value.IsNull ? -1 : value.Ix; } }
    public TypeDesc? CatchType { get => (TypeDesc?)Body.Operand(R.CatchType); set { int k = Body.Op(value); Body.Value(); R.CatchType = k; } }
    public int Start { get => R.Start; set { Body.Value(); R.Start = value; } }
    public int End { get => R.End; set { Body.Value(); R.End = value; } }
    public FList<FRegion> Handlers => new(Body, R.Handlers, true);
    public FList<FRegion> Children => new(Body, R.Children, true);
    public FList<FBlock> Blocks => new(Body, R.Blocks, true);
    /// <summary>The low stage's catch: the exception kind it takes (null: every exception) and whether its entry also gets the
    /// exception's handle (CatchVal I = -1) for a Rethrow.</summary>
    public LowTag? Tag { get => (LowTag?)Body.Operand(R.Tag); set { int k = Body.Op(value); Body.Shape(); R.Tag = k; } }
    public bool CatchRef { get => R.CatchRef; set { Body.Shape(); R.CatchRef = value; } }
    public bool IsHandler => Kind is RegionKind.Catch or RegionKind.Filter or RegionKind.Finally or RegionKind.Fault;
    public bool Contains(FRegion r) { for (var x = r; !x.IsNull; x = x.Parent) if (x == this) return true; return false; }

    public bool Equals(FRegion o) => Ix == o.Ix && ReferenceEquals(Body, o.Body);
    public override bool Equals(object? o) => o is FRegion n && Equals(n);
    public override int GetHashCode() => Body == null ? -1 : Ix;
    public static bool operator ==(FRegion a, FRegion b) => a.Equals(b);
    public static bool operator !=(FRegion a, FRegion b) => !a.Equals(b);
    public override string ToString() => $"{Kind}@{Start:x}";
}

public readonly struct FVar
{
    public readonly FBody Body;
    public readonly int Ix;
    public FVar(FBody body, int ix) { Body = body; Ix = ix; }
    ref FVarRow R => ref Body.V(Ix);
    public VK Kind { get => R.Kind; set { Body.Value(); R.Kind = value; } }
    public TypeDesc Type { get => (TypeDesc)Body.Operand(R.Type)!; set { int k = Body.Op(value); Body.Value(); R.Type = k; } }
    public bool InFrame { get => R.InFrame; set { Body.Value(); R.InFrame = value; } }
    public int ArgIndex { get => R.ArgIndex; set { Body.Value(); R.ArgIndex = value; } }
    public int Offset { get => R.Offset; set { Body.Value(); R.Offset = value; } }
}

/// <summary>A body's variables by index.</summary>
public readonly struct FVarList : IEnumerable<FVar>
{
    readonly FBody _body;
    internal FVarList(FBody body) { _body = body; }
    public int Count => _body.VarCount;
    public FVar this[int i] => _body.Var(i);
    public Enumerator GetEnumerator() => new(_body);
    IEnumerator<FVar> IEnumerable<FVar>.GetEnumerator() { for (int i = 0; i < Count; i++) yield return this[i]; }
    System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => ((IEnumerable<FVar>)this).GetEnumerator();

    public struct Enumerator
    {
        readonly FBody _b;
        int _i;
        internal Enumerator(FBody b) { _b = b; _i = -1; }
        public bool MoveNext() => ++_i < _b.VarCount;
        public FVar Current => _b.Var(_i);
    }
}

/// <summary>A list of a flat body (operands, phis, code, edges, a region's lists, the body's): a view over its segment, read again
/// at each access (a list that grows moves). An edit of a successor or predecessor list, or of the body's block list, is a shape edit.</summary>
public readonly struct FList<T> : IReadOnlyList<T>, ICollection<T> where T : struct, IFHandle<T>
{
    readonly FBody _body;
    readonly int _seg;
    readonly bool _shape;
    internal FList(FBody body, int seg, bool shape) { _body = body; _seg = seg; _shape = shape; }

    void Edit() { if (_shape) _body.Shape(); else _body.Value(); }

    /// <summary>An element of another body is refused: its index names a row of that body (a null element is any list's).</summary>
    void Own(T x) { if (x.Owner is { } o && !ReferenceEquals(o, _body)) throw new InvalidOperationException("an element of another body put in a list"); }

    public int Count => _body.Seg(_seg).Count;
    public bool Any => Count > 0;

    public T this[int i]
    {
        get
        {
            ref var g = ref _body.Seg(_seg);
            if ((uint)i >= (uint)g.Count) throw new ArgumentOutOfRangeException(nameof(i));
            return T.Make(_body, _body.PoolArray[g.Start + i]);
        }
        set
        {
            Own(value);
            Edit();
            ref var g = ref _body.Seg(_seg);
            if ((uint)i >= (uint)g.Count) throw new ArgumentOutOfRangeException(nameof(i));
            _body.PoolArray[g.Start + i] = value.Ix;
        }
    }

    /// <summary>this[i] = x, callable on the list a property gives (x.A.Set(i, v) where x.A[i] = v is no variable).</summary>
    public void Set(int i, T x) => this[i] = x;

    /// <summary>The raw indices (-1: a null element), valid until the list or another list of the body grows.</summary>
    public ReadOnlySpan<int> Ixs { get { var g = _body.Seg(_seg); return new ReadOnlySpan<int>(_body.PoolArray, g.Start, g.Count); } }

    public void Add(T x)
    {
        Own(x);
        Edit();
        int c = _body.Seg(_seg).Count;
        _body.Reserve(_seg, c + 1);
        ref var g = ref _body.Seg(_seg);
        _body.PoolArray[g.Start + c] = x.Ix;
        g.Count = c + 1;
    }

    public void Insert(int at, T x)
    {
        Own(x);
        Edit();
        int c = _body.Seg(_seg).Count;
        if ((uint)at > (uint)c) throw new ArgumentOutOfRangeException(nameof(at));
        _body.Reserve(_seg, c + 1);
        ref var g = ref _body.Seg(_seg);
        var p = _body.PoolArray;
        Array.Copy(p, g.Start + at, p, g.Start + at + 1, c - at);
        p[g.Start + at] = x.Ix;
        g.Count = c + 1;
    }

    public void InsertRange(int at, ReadOnlySpan<T> xs)
    {
        if (xs.Length == 0) return;
        foreach (var x in xs) Own(x);
        Edit();
        int c = _body.Seg(_seg).Count;
        if ((uint)at > (uint)c) throw new ArgumentOutOfRangeException(nameof(at));
        _body.Reserve(_seg, c + xs.Length);
        ref var g = ref _body.Seg(_seg);
        var p = _body.PoolArray;
        Array.Copy(p, g.Start + at, p, g.Start + at + xs.Length, c - at);
        for (int i = 0; i < xs.Length; i++) p[g.Start + at + i] = xs[i].Ix;
        g.Count = c + xs.Length;
    }

    public void AddRange(ReadOnlySpan<T> xs) => InsertRange(Count, xs);

    public void RemoveAt(int at)
    {
        Edit();
        ref var g = ref _body.Seg(_seg);
        if ((uint)at >= (uint)g.Count) throw new ArgumentOutOfRangeException(nameof(at));
        var p = _body.PoolArray;
        Array.Copy(p, g.Start + at + 1, p, g.Start + at, g.Count - at - 1);
        g.Count--;
    }

    public void RemoveRange(int at, int count)
    {
        if (count == 0) return;
        Edit();
        ref var g = ref _body.Seg(_seg);
        if (at < 0 || count < 0 || at + count > g.Count) throw new ArgumentOutOfRangeException(nameof(at));
        var p = _body.PoolArray;
        Array.Copy(p, g.Start + at + count, p, g.Start + at, g.Count - at - count);
        g.Count -= count;
    }

    public bool Remove(T x)
    {
        int i = IndexOf(x);
        if (i < 0) return false;
        RemoveAt(i);
        return true;
    }

    public int IndexOf(T x)
    {
        var g = _body.Seg(_seg);
        int ix = x.Ix;
        var p = _body.PoolArray;
        for (int i = 0; i < g.Count; i++) if (p[g.Start + i] == ix) return i;
        return -1;
    }

    public int LastIndexOf(T x)
    {
        var g = _body.Seg(_seg);
        int ix = x.Ix;
        var p = _body.PoolArray;
        for (int i = g.Count - 1; i >= 0; i--) if (p[g.Start + i] == ix) return i;
        return -1;
    }

    public bool Contains(T x) => IndexOf(x) >= 0;

    public int FindIndex(Func<T, bool> f) { for (int i = 0, c = Count; i < c; i++) if (f(this[i])) return i; return -1; }
    public bool TrueForAll(Predicate<T> f) { for (int i = 0, c = Count; i < c; i++) if (!f(this[i])) return false; return true; }
    public int FindLastIndex(Func<T, bool> f) { for (int i = Count - 1; i >= 0; i--) if (f(this[i])) return i; return -1; }

    public int RemoveAll(Func<T, bool> f)
    {
        int c = Count, w = 0;
        bool any = false;
        for (int r = 0; r < c; r++)
        {
            var x = this[r];
            if (f(x)) { any = true; continue; }
            if (w != r) _body.PoolArray[_body.Seg(_seg).Start + w] = x.Ix;
            w++;
        }
        if (!any) return 0;
        Edit();
        _body.Seg(_seg).Count = w;
        return c - w;
    }

    public void Clear() { if (Count == 0) return; Edit(); _body.Seg(_seg).Count = 0; }

    public T[] ToArray() { var r = new T[Count]; for (int i = 0; i < r.Length; i++) r[i] = this[i]; return r; }
    /// <summary>(ICollection: a List made of the list, AddRange, ToList and ToArray copy it in one step, with no enumerator.)</summary>
    public void CopyTo(T[] to, int at) { for (int i = 0, c = Count; i < c; i++) to[at + i] = this[i]; }
    bool ICollection<T>.IsReadOnly => false;
    public List<T> GetRange(int at, int count) { var r = new List<T>(count); for (int i = 0; i < count; i++) r.Add(this[at + i]); return r; }

    public Enumerator GetEnumerator() { if (WalkCount.On && _seg == _body.BlockListSeg && _body.Stage == Stage.Low) WalkCount.Hit(_body); return new(this); }
    IEnumerator<T> IEnumerable<T>.GetEnumerator() { if (WalkCount.On && _seg == _body.BlockListSeg && _body.Stage == Stage.Low) WalkCount.Hit(_body); for (int i = 0; i < Count; i++) yield return this[i]; }
    System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => ((IEnumerable<T>)this).GetEnumerator();

    /// <summary>Walks the list as it is at each step (as List's index loop: an element added during the walk is reached).</summary>
    public struct Enumerator
    {
        readonly FList<T> _l;
        int _i;
        internal Enumerator(FList<T> l) { _l = l; _i = -1; }
        public bool MoveNext() => ++_i < _l.Count;
        public T Current => _l[_i];
    }
}

/// <summary>A block's phis, then its code (FBlock.PhisThenCode): each list's enumerator taken when the walk reaches it, as Concat's.</summary>
public readonly struct FBlockNodes
{
    readonly FBlock _b;
    internal FBlockNodes(FBlock b) => _b = b;
    public Enumerator GetEnumerator() => new(_b);

    public struct Enumerator
    {
        readonly FBlock _b;
        FList<FNode>.Enumerator _inner;
        int _phase; // (0: not started; 1: the phis; 2: the code)
        internal Enumerator(FBlock b) { _b = b; _inner = default; _phase = 0; }
        public FNode Current => _inner.Current;
        public bool MoveNext()
        {
            if (_phase == 0) { _inner = _b.Phis.GetEnumerator(); _phase = 1; }
            if (_phase == 1)
            {
                if (_inner.MoveNext()) return true;
                _inner = _b.Code.GetEnumerator(); _phase = 2;
            }
            return _inner.MoveNext();
        }
    }
}

/// <summary>FBody.Nodes as a value: the nested foreach of NodesIterator written out as a struct enumerator (the same lists' enumerators,
/// taken at the same points: each reads its list as it is at each step).</summary>
public readonly struct FNodeWalk : IEnumerable<FNode>
{
    readonly FBody _b;
    internal FNodeWalk(FBody b) => _b = b;
    public Enumerator GetEnumerator() => new(_b);
    IEnumerator<FNode> IEnumerable<FNode>.GetEnumerator() => _b.NodesIterator().GetEnumerator();
    System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => _b.NodesIterator().GetEnumerator();

    public struct Enumerator
    {
        FList<FBlock>.Enumerator _blocks;
        FList<FNode>.Enumerator _inner;
        FBlock _block;
        int _phase; // (0: the next block; 1: its phis; 2: its code)
        internal Enumerator(FBody b) { _blocks = b.Blocks.GetEnumerator(); _inner = default; _block = default; _phase = 0; }
        public FNode Current => _inner.Current;
        public bool MoveNext()
        {
            for (; ; )
            {
                if (_phase == 0)
                {
                    if (!_blocks.MoveNext()) return false;
                    _block = _blocks.Current; _inner = _block.Phis.GetEnumerator(); _phase = 1;
                }
                if (_inner.MoveNext()) return true;
                if (_phase == 1) { _inner = _block.Code.GetEnumerator(); _phase = 2; continue; }
                _phase = 0;
            }
        }
    }
}

/// <summary>The users of each node of a body (compressed rows: node ix → its users, once per operand slot, in Nodes' order).</summary>
public sealed class FUses
{
    readonly int[] _start, _users;
    readonly FBody _body;

    internal FUses(FBody b)
    {
        _body = b;
        var start = new int[b.NodeCount + 1];
        foreach (var n in b.Nodes()) foreach (int a in n.A.Ixs) if (a >= 0) start[a + 1]++;
        for (int i = 0; i < b.NodeCount; i++) start[i + 1] += start[i];
        var users = new int[start[b.NodeCount]];
        var fill = (int[])start.Clone();
        foreach (var n in b.Nodes()) foreach (int a in n.A.Ixs) if (a >= 0) users[fill[a]++] = n.Ix;
        _start = start; _users = users;
    }

    public int Count(FNode n) => _start[n.Ix + 1] - _start[n.Ix];
    public ReadOnlySpan<int> Of(FNode n) => new(_users, _start[n.Ix], _start[n.Ix + 1] - _start[n.Ix]);
    public FNode User(int ix) => new(_body, ix);
}

/// <summary>Reverse post order along the successors from the body's first block (blocks not reached are not in it, their order -1) and
/// each reached block's immediate dominator (the entry's own: itself).</summary>
public sealed class FDominators
{
    /// <summary>Block indices in reverse post order.</summary>
    public readonly int[] Rpo;
    /// <summary>Each block's position in Rpo, by block index (-1: not reached).</summary>
    public readonly int[] Order;
    /// <summary>Each block's immediate dominator, by block index (-1: not reached).</summary>
    public readonly int[] Idom;

    internal FDominators(FBody b)
    {
        int nb = b.BlockCount;
        Order = new int[nb]; Idom = new int[nb];
        Array.Fill(Order, -1); Array.Fill(Idom, -1);
        var post = new List<int>(nb);
        if (b.Blocks.Count > 0)
        {
            var seen = new bool[nb];
            var stack = new Stack<(int Block, int Next)>();
            int entry = b.Blocks[0].Ix;
            seen[entry] = true; stack.Push((entry, 0));
            while (stack.Count > 0)
            {
                var (x, k) = stack.Pop();
                var succs = new FBlock(b, x).Succs;
                if (k < succs.Count)
                {
                    stack.Push((x, k + 1));
                    int s = succs[k].Ix;
                    if (!seen[s]) { seen[s] = true; stack.Push((s, 0)); }
                }
                else post.Add(x);
            }
        }
        post.Reverse();
        Rpo = post.ToArray();
        for (int i = 0; i < Rpo.Length; i++) Order[Rpo[i]] = i;
        if (Rpo.Length == 0) return;
        Idom[Rpo[0]] = Rpo[0];
        for (bool changed = true; changed;)
        {
            changed = false;
            for (int i = 1; i < Rpo.Length; i++)
            {
                int x = Rpo[i], nd = -1;
                foreach (int p in new FBlock(b, x).Preds.Ixs)
                {
                    if (Idom[p] < 0) continue;
                    nd = nd < 0 ? p : Intersect(p, nd);
                }
                if (nd >= 0 && Idom[x] != nd) { Idom[x] = nd; changed = true; }
            }
        }
    }

    int Intersect(int a, int c)
    {
        while (a != c)
        {
            while (Order[a] > Order[c]) a = Idom[a];
            while (Order[c] > Order[a]) c = Idom[c];
        }
        return a;
    }

    /// <summary>a dominates c (both reached).</summary>
    public bool Dominates(FBlock a, FBlock c)
    {
        int x = c.Ix;
        if (Order[x] < 0 || Order[a.Ix] < 0) return false;
        for (; ; )
        {
            if (x == a.Ix) return true;
            int d = Idom[x];
            if (d == x) return false;
            x = d;
        }
    }
}

/// <summary>A set's members added to another one by one. HashSet.UnionWith into an empty set copies the other's arrays whole
/// (ConstructFrom: new arrays, the set's own dropped), so a working set cleared and refilled that way is made again each time.</summary>
public static class SetFill
{
    public static void AddAll<T>(this HashSet<T> into, HashSet<T> from) { foreach (var x in from) into.Add(x); }
}

/// <summary>The Node form's LINQ idioms over flat nodes that gave null for none (a handle's default is not null: FirstOrDefault of FNodes
/// gives a node whatever the list holds).</summary>
public static class FNodeSeq
{
    public static FNode? FirstOrNull(this IEnumerable<FNode> xs, Func<FNode, bool> f) { foreach (var x in xs) if (f(x)) return x; return null; }
    public static FNode? FirstOrNull(this IEnumerable<FNode> xs) { foreach (var x in xs) return x; return null; }
    // (the same over a block's list, walked by its own enumerator: no box)
    public static FNode? FirstOrNull(this FList<FNode> xs, Func<FNode, bool> f) { foreach (var x in xs) if (f(x)) return x; return null; }
    public static FNode? LastOrNull(this FList<FNode> xs, Func<FNode, bool> f) { FNode? r = null; foreach (var x in xs) if (f(x)) r = x; return r; }
    public static FNode? LastOrNull(this IEnumerable<FNode> xs, Func<FNode, bool> f) { FNode? r = null; foreach (var x in xs) if (f(x)) r = x; return r; }
    public static FNode? ElementAtOrNull(this FList<FNode> xs, int i) => i >= 0 && i < xs.Count ? xs[i] : null;
    /// <summary>GetValueOrDefault of a table of nodes, null for none (the default handle is no null).</summary>
    public static FNode? GetOrNull<K>(this IReadOnlyDictionary<K, FNode> d, K k) => d.TryGetValue(k, out var n) ? n : null;
}

/// <summary>A table from one body's nodes to nodes of it, by row (FNode.Ix; ME-S2b): what a pass replaces (a node's uses go to another) or
/// pairs, in arrays the thread keeps and clears when the table is given back (Dispose), not a dictionary of 16-byte handles per pass and
/// body. Its entries are in the order they were first set, as a dictionary's with no removal; a key of another body is in no table and
/// refused as one. Rent one per use (a nested use rents another).</summary>
public sealed class FNodeMap : IDisposable
{
    FBody _body = null!;
    int[] _at = new int[256];          // row -> entry + 1 (0: none)
    int[] _keys = new int[64], _vals = new int[64];
    int _n;
    [ThreadStatic] static Stack<FNodeMap>? t_free;

    public static FNodeMap Rent(FBody body)
    {
        var m = t_free is { Count: > 0 } s ? s.Pop() : new FNodeMap();
        m._body = body;
        return m;
    }

    public void Dispose()
    {
        if (_body == null) return;
        for (int i = 0; i < _n; i++) _at[_keys[i]] = 0;
        _n = 0; _body = null!;
        if (_at.Length > 1 << 16) _at = new int[256];
        (t_free ??= new Stack<FNodeMap>()).Push(this);
    }

    public FBody Body => _body;
    public int Count => _n;

    int Entry(FNode k) => ReferenceEquals(k.Body, _body) && (uint)k.Ix < (uint)_at.Length ? _at[k.Ix] - 1 : -1;

    public bool ContainsKey(FNode k) => Entry(k) >= 0;

    public bool TryGetValue(FNode k, out FNode v)
    {
        int e = Entry(k);
        if (e < 0) { v = default; return false; }
        v = new FNode(_body, _vals[e]);
        return true;
    }

    public FNode this[FNode k]
    {
        get => TryGetValue(k, out var v) ? v : throw new KeyNotFoundException();
        set
        {
            if (!ReferenceEquals(k.Body, _body) || !ReferenceEquals(value.Body, _body)) throw new InvalidOperationException("a node of another body in a body's node table");
            int ix = k.Ix;
            if (ix >= _at.Length) Array.Resize(ref _at, Math.Max(_at.Length * 2, ix + 1));
            int e = _at[ix] - 1;
            if (e >= 0) { _vals[e] = value.Ix; return; }
            if (_n == _keys.Length) { Array.Resize(ref _keys, _n * 2); Array.Resize(ref _vals, _n * 2); }
            _keys[_n] = ix; _vals[_n] = value.Ix; _at[ix] = ++_n;
        }
    }

    /// <summary>The i-th entry set (in the order first set).</summary>
    public FNode KeyAt(int i) => new(_body, _keys[i]);
    public FNode ValueAt(int i) => new(_body, _vals[i]);
}

/// <summary>A set of one body's nodes or blocks by row (ME-S2b): a bit array the thread keeps, cleared when given back (Dispose), with the
/// rows in it listed in the order they were added (Count, At). A handle of another body is in no set and refused as one.</summary>
public sealed class FRowSet : IDisposable
{
    FBody _body = null!;
    bool[] _in = new bool[256];
    int[] _rows = new int[64];
    int _n;
    [ThreadStatic] static Stack<FRowSet>? t_free;

    public static FRowSet Rent(FBody body)
    {
        var s = t_free is { Count: > 0 } f ? f.Pop() : new FRowSet();
        s._body = body;
        return s;
    }

    public void Dispose()
    {
        if (_body == null) return;
        Clear();
        _body = null!;
        if (_in.Length > 1 << 16) _in = new bool[256];
        (t_free ??= new Stack<FRowSet>()).Push(this);
    }

    public int Count => _n;
    public int At(int i) => _rows[i];

    public void Clear() { for (int i = 0; i < _n; i++) _in[_rows[i]] = false; _n = 0; }

    bool Has(FBody? b, int ix) => ReferenceEquals(b, _body) && (uint)ix < (uint)_in.Length && _in[ix];

    bool AddRow(FBody? b, int ix)
    {
        if (!ReferenceEquals(b, _body)) throw new InvalidOperationException("a row of another body in a body's set");
        if (ix >= _in.Length) Array.Resize(ref _in, Math.Max(_in.Length * 2, ix + 1));
        if (_in[ix]) return false;
        _in[ix] = true;
        if (_n == _rows.Length) Array.Resize(ref _rows, _n * 2);
        _rows[_n++] = ix;
        return true;
    }

    public bool Contains(FNode n) => Has(n.Body, n.Ix);
    public bool Add(FNode n) => AddRow(n.Body, n.Ix);
    public bool Contains(FBlock b) => Has(b.Body, b.Ix);
    public bool Add(FBlock b) => AddRow(b.Body, b.Ix);
}

/// <summary>A table from the rows of one body (a copy's source) to rows of another (the copy's), by the source row (ME-S2b): the thread's
/// array, cleared when given back (Dispose). Get gives -1 for a row with none.</summary>
public sealed class FRowTable : IDisposable
{
    int[] _to = new int[256];   // row -> target row + 1 (0: none)
    int[] _set = new int[64];
    int _n;
    bool _out;
    [ThreadStatic] static Stack<FRowTable>? t_free;

    public static FRowTable Rent()
    {
        var t = t_free is { Count: > 0 } f ? f.Pop() : new FRowTable();
        t._out = true;
        return t;
    }

    public void Dispose()
    {
        if (!_out) return;
        for (int i = 0; i < _n; i++) _to[_set[i]] = 0;
        _n = 0; _out = false;
        if (_to.Length > 1 << 16) _to = new int[256];
        (t_free ??= new Stack<FRowTable>()).Push(this);
    }

    public void Set(int from, int to)
    {
        if (from >= _to.Length) Array.Resize(ref _to, Math.Max(_to.Length * 2, from + 1));
        if (_to[from] == 0)
        {
            if (_n == _set.Length) Array.Resize(ref _set, _n * 2);
            _set[_n++] = from;
        }
        _to[from] = to + 1;
    }

    public int Get(int from) => (uint)from < (uint)_to.Length ? _to[from] - 1 : -1;
}

/// <summary>(ME-S2c, temporary) IL2NATIVE_WALKS=1: walks of a low body's block list (a foreach over FBody.Blocks or Nodes), by the pass that
/// made them, during the low passes.</summary>
public static class WalkCount
{
    public static readonly bool Enabled = Environment.GetEnvironmentVariable("IL2NATIVE_WALKS") is "1" or "2";
    static readonly bool s_where = Environment.GetEnvironmentVariable("IL2NATIVE_WALKS") == "2";
    public static volatile bool On;
    public static volatile string Step = "";
    [ThreadStatic] static string? t_pass;
    static readonly Dictionary<string, long[]> s_counts = new();
    public static void Hit(FBody b)
    {
        var k = t_pass ?? Step;
        if (s_where)
        {
            var st = new System.Diagnostics.StackTrace(1, false);
            for (int i = 0; i < st.FrameCount; i++)
            {
                var mm = st.GetFrame(i)?.GetMethod();
                var t = mm?.DeclaringType;
                if (mm == null || t == null) continue;
                var tn = t.FullName ?? t.Name;
                if (tn.Contains("FList") || tn.Contains("FNodeWalk") || tn.Contains("WalkCount") || tn.Contains("FBody")) continue;
                k = k + " / " + (t.DeclaringType?.Name ?? t.Name).Split('`')[0] + "." + mm.Name;
                break;
            }
        }
        long[]? e;
        lock (s_counts) if (!s_counts.TryGetValue(k, out e)) s_counts[k] = e = new long[2];
        Interlocked.Increment(ref e[0]);
        Interlocked.Add(ref e[1], b.Blocks.Count);
    }
    public static void Extra(string k)
    {
        if (!On) return;
        long[]? e;
        lock (s_counts) if (!s_counts.TryGetValue(k, out e)) s_counts[k] = e = new long[2];
        Interlocked.Increment(ref e[0]);
    }
    public static T In<T>(string pass, Func<T> f)
    {
        if (!On) return f();
        var o = t_pass; t_pass = pass;
        try { return f(); } finally { t_pass = o; }
    }
    public static void Report(int functions)
    {
        long all = 0;
        var keys = new List<string>(s_counts.Keys);
        Console.Error.WriteLine($"walks: {functions} live functions");
        foreach (var k in keys)
        {
            var e = s_counts[k];
            if (!k.StartsWith("[")) all += e[0];
            Console.Error.WriteLine($"walks	{k}	{e[0]}	{(double)e[0] / functions:F2}	{e[1]}");
        }
        Console.Error.WriteLine($"walks	ALL	{all}	{(double)all / functions:F2}");
    }
}
