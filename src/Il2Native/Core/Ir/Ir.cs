#nullable enable
using System.Collections.Generic;
using System.Text;
using Internal.TypeSystem;

namespace Il2Native.IL.Ir;

/// <summary>How a value is held: WASM's number types, a counted object reference, an uncounted address (a byref,
/// a pointer, a native int: i32 on wasm32), or a struct (a copy of its own in the frame, named by its address).</summary>
public enum VK : byte
{
    Void, I32, I64, F32, F64, Ref, Ptr, Struct,
    /// <summary>The low stage's 128-bit vector (the text scans' operations, LOp.I16x8*).</summary>
    V128,
    /// <summary>The low stage's caught exception: a handler's handle on the exception in flight, which a Rethrow of
    /// that handler throws again unchanged (CatchVal with I = -1).</summary>
    Exn,
}

/// <summary>ECMA-335's evaluation stack types (III.1.5), for the typed stack validation.</summary>
public enum StackType : byte { None, Int32, Int64, NativeInt, Float, ObjRef, ByRef, ValueType }

public enum Opc : byte
{
    // values
    Const, Arg, Phi, Select, TypeIs, Bin, Un, Cmp, Conv, LdNull, LdStr, LdToken, Call, NewObj, NewArr, LdLen, LdElem, StElem, LdElemA,
    LdFld, StFld, LdFldA, LdSFld, StSFld, LdSFldA, LdInd, StInd, CastClass, IsInst, Box, UnboxAny, VarLd, VarSt,
    CatchVal, Intrinsic, CheckFinite, Retain, Release, LocA, LdObj, InitObj, Unbox, SizeOf, LocAlloc, TypeOf, InitArray, CreateSpan, LdFtn, LdVirtFtn, CallI, InitBlk, CpBlk, MkRefAny, RefAnyVal, RefAnyType,
    // the low stage's machine operation (Node.L): Low/Ops.cs
    Lo,
    // terminators
    Br, BrIf, Switch, Ret, Throw, Rethrow, Leave, EndFinally, EndFilter, Unreachable,
}

public enum BinOp : byte { Add, Sub, Mul, Div, DivUn, Rem, RemUn, And, Or, Xor, Shl, Shr, ShrUn }
public enum CmpOp : byte { Eq, Ne, Gt, GtUn, Ge, GeUn, Lt, LtUn, Le, LeUn }
public enum UnOp : byte { Neg, Not }

/// <summary>How a call is dispatched.</summary>
public enum CallKind : byte { Direct, Virtual, Interface }

/// <summary>The inlined call a node came from (Ir/Inline.cs): the callee, the call's IL offset in the method around
/// it, and that method's own frame when it was inlined too (null: the body's method). A node's ILOffset is then in
/// <see cref="Method"/>; lowering gives its code the callee's lines and the call's frame (LowModule.InlineScopes), so
/// a stack trace taken there shows the inlined frames as the calls would have.</summary>
public sealed record InlineFrame(Internal.TypeSystem.MethodDesc Method, int CallILOffset, InlineFrame? Parent)
{
    /// <summary>This frame with <paramref name="outer"/> as the outermost (a prototype's own inlined frames, put inside
    /// the call they are spliced at).</summary>
    public static InlineFrame Rebase(InlineFrame? inner, InlineFrame outer) =>
        inner == null ? outer : new InlineFrame(inner.Method, inner.CallILOffset, Rebase(inner.Parent, outer));
}

/// <summary>An IR operation and the SSA value it defines (if any). Operands are other nodes; terminators are the last
/// node of a block.</summary>
/// <summary>Hash codes for the IR's objects: a counter of the thread's own, in place of the runtime's identity hash,
/// whose first call on an object is slow (the sets and dictionaries keyed by nodes and blocks hash each one). Only the
/// hash changes: equality stays the reference's, and no order depends on a hash.</summary>
static class HashSeq
{
    [System.ThreadStatic] static int t_next;
    public static int Next() => unchecked(++t_next * -1640531535);
    /// <summary>Starts this thread's sequence at a seed (the method's, for a body made on any thread: its nodes' hashes then depend on the
    /// method alone, not on the thread or the order the bodies are made in: the kept raw bodies and the specialisation on all cores,
    /// IL/Lower/Phases.cs); the old position, for Restore.</summary>
    public static int Seed(int seed) { int old = t_next; t_next = seed; return old; }
    public static void Restore(int old) => t_next = old;
    /// <summary>The thread's position (a flat body's HashBase: Flat.cs).</summary>
    public static int Peek() => t_next;
    /// <summary>The hash the sequence gives at position <paramref name="at"/> (the next after <paramref name="at"/> - 1).</summary>
    public static int At(int at) => unchecked(at * -1640531535);
}

/// <summary>What the predicates the flat IR and the Node form share read of a node (temporary, stages 3-4: the rules the import takes,
/// the engine's scan of a kept raw body and lowering read, one implementation over both forms until the Node form is gone).</summary>
/// <summary>A body's frame variables, over both forms (the Node form's Vars, the flat form's rows).</summary>
public interface IIrVars
{
    int VarCount { get; }
    TypeDesc? VarType(int i);
}

public interface IIrNode<T> where T : IIrNode<T>
{
    Opc Op { get; }
    VK Kind { get; }
    TypeDesc? Type { get; }
    object? X { get; }
    long I { get; }
    int ILOffset { get; }
    /// <summary>BinOp, CmpOp, UnOp, CallKind, or a conversion's target, by operation.</summary>
    byte Sub { get; }
    bool Ovf { get; }
    int Id { get; }
    InlineFrame? Inl { get; }
    int ArgCount { get; }
    T Arg(int i);
    /// <summary>The node is none (the Node form's null, the flat form's default handle).</summary>
    static abstract bool Nil(T n);
}

public sealed class Node : IIrNode<Node>
{
    Opc IIrNode<Node>.Op => Op;
    VK IIrNode<Node>.Kind => Kind;
    TypeDesc? IIrNode<Node>.Type => Type;
    object? IIrNode<Node>.X => X;
    long IIrNode<Node>.I => I;
    int IIrNode<Node>.ILOffset => ILOffset;
    byte IIrNode<Node>.Sub => Sub;
    bool IIrNode<Node>.Ovf => Ovf;
    int IIrNode<Node>.Id => Id;
    InlineFrame? IIrNode<Node>.Inl => Inl;
    int IIrNode<Node>.ArgCount => A.Length;
    Node IIrNode<Node>.Arg(int i) => A[i];
    static bool IIrNode<Node>.Nil(Node n) => n is null;

    readonly int _hash;
    public Node() { _hash = HashSeq.Next(); }
    /// <summary>(temporary, stages 3-4: FlatToNodes) a node with the hash its flat row's birth gives.</summary>
    internal Node(int hash) { _hash = hash; }
    public override int GetHashCode() => _hash;
    public Opc Op;
    public VK Kind;
    public StackType SType;
    public TypeDesc? Type;
    public Node[] A = [];
    /// <summary>The operation's member or constant: a MethodDesc, FieldDesc, TypeDesc, string, or an intrinsic's name.</summary>
    public object? X;
    public long I;
    public double D;
    /// <summary>BinOp, CmpOp, UnOp, CallKind, or a conversion's target (VK) by operation.</summary>
    public byte Sub;
    /// <summary>Overflow-checked (add.ovf, conv.ovf); for conversions and comparisons of unsigned operands too.</summary>
    public bool Ovf, Unsigned;
    /// <summary>A conversion's or an element's small type (1, 2 bytes; signedness in Unsigned), 0 when none.</summary>
    public byte Small;
    /// <summary>A field, static or indirect load or store with the volatile. prefix (the threaded build orders it:
    /// Lower/FunctionLowering.Threads.cs).</summary>
    public bool Volatile;
    /// <summary>A direct call whose receiver an exact type test (TypeIs) has shown not null and of the callee's class (Ir/GuardedDevirt.cs): inlining it needs no null check of its own.</summary>
    public bool NonNullThis;
    /// <summary>The low stage's machine operation (Op == Opc.Lo).</summary>
    public LOp L;
    /// <summary>The low stage: the source position the node's code has (an index into LowModule.Positions; -1 none)
    /// and the inlined call it came with (an index into LowModule.InlineScopes; 0 none).</summary>
    public int Pos = -1, Scope;
    /// <summary>IL2NATIVE_COUNT_RC: a count call's cause, and the reference values the source pushed before it.</summary>
    public ushort Cause, Probes;
    public Block Block = null!;
    public int Id;
    public int ILOffset = -1;
    /// <summary>The inlined call this node came from (null: the body's own method's code).</summary>
    public InlineFrame? Inl;
    /// <summary>Ownership (naive counting, Ownership.cs): operand i's count moves into this operation (bit i); the
    /// value is dead after it.</summary>
    public uint Moves;
    /// <summary>Phi: the incoming values, one per predecessor of the block (in Block.Preds' order).</summary>
    public bool IsPhi => Op == Opc.Phi;
    public bool IsTerminator => Op >= Opc.Br;
    public bool HasValue => Kind != VK.Void;
    public override string ToString() => "v" + Id;
}

/// <summary>An IL local or argument that is not an SSA value: in a WASM local, or in the method's frame on the shadow
/// stack when its address is taken.</summary>
public sealed class Var
{
    public VK Kind;
    public TypeDesc Type = null!;
    public bool InFrame;
    /// <summary>A struct argument: its storage is the caller's copy, whose address is this parameter (-1: none).</summary>
    public int ArgIndex = -1;
    /// <summary>Its offset in the frame (InFrame).</summary>
    public int Offset;
}

public enum RegionKind : byte { Root, Try, Catch, Filter, Finally, Fault }

/// <summary>An exception region: a try body or one of its handlers (a filter's test is a region of its own, before its
/// handler). Blocks belong to their innermost region.</summary>
public sealed class Region
{
    public RegionKind Kind;
    public Region? Parent;
    public Block Entry = null!;
    /// <summary>A try's handlers, in clause order.</summary>
    public List<Region> Handlers = [];
    /// <summary>A handler's try.</summary>
    public Region? Try;
    /// <summary>A catch's exception type (null: catch everything); a filter handler's filter region.</summary>
    public TypeDesc? CatchType;
    public Region? Filter;
    /// <summary>The low stage's catch: the exception kind it takes (a LowTag; null: every exception) and whether its
    /// entry also gets the exception's handle (CatchVal I = -1) for a Rethrow.</summary>
    public LowTag? Tag;
    public bool CatchRef;
    public int Start, End;
    public readonly List<Region> Children = [];
    public readonly List<Block> Blocks = [];
    public bool IsHandler => Kind is RegionKind.Catch or RegionKind.Filter or RegionKind.Finally or RegionKind.Fault;
    public bool Contains(Region r) { for (var x = r; x != null; x = x.Parent) if (x == this) return true; return false; }
    public override string ToString() => $"{Kind}@{Start:x}";
}

public sealed class Block
{
    readonly int _hash;
    public Block() { _hash = HashSeq.Next(); }
    /// <summary>(temporary, stages 3-4: FlatToNodes) a block with the hash its flat row's birth gives.</summary>
    internal Block(int hash) { _hash = hash; }
    public override int GetHashCode() => _hash;
    public int Id;
    public int ILStart;
    /// <summary>BoolThreading took a way into this block (its branch decided by the value it was entered with): what the constant propagation finds of its branch holds for the ways left, not for the IL's, so it is no fact for the next import (ImportFacts.BranchTo).</summary>
    public bool NoBranchFact;
    public Region Region = null!;
    public readonly List<Node> Phis = [];
    public readonly List<Node> Code = [];
    public readonly List<Block> Succs = [];
    public readonly List<Block> Preds = [];
    public Node? Term => Code.Count > 0 && Code[^1].IsTerminator ? Code[^1] : null;
    /// <summary>The phis, then the code: Phis.Concat(Code) as a value (no iterator object).</summary>
    public BlockNodes PhisThenCode() => new(this);
    public override string ToString() => "b" + Id;
}

/// <summary>A block's phis, then its code (Block.PhisThenCode): each list's enumerator taken when the walk reaches it, as Concat's.</summary>
public readonly struct BlockNodes
{
    readonly Block _b;
    internal BlockNodes(Block b) => _b = b;
    public Enumerator GetEnumerator() => new(_b);

    public struct Enumerator
    {
        readonly Block _b;
        List<Node>.Enumerator _inner;
        int _phase; // (0: not started; 1: the phis; 2: the code)
        internal Enumerator(Block b) { _b = b; _inner = default; _phase = 0; }
        public Node Current => _inner.Current;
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

/// <summary>A method's body in the IR: SSA values in blocks, with explicit exception regions.</summary>
/// <summary>The stage a body is in (SPEC 2: one representation, lowered in stages). High: the importer's operations
/// over .NET types. Low: machine operations over the low kinds only, every count, dispatch, check and layout explicit
/// (Low/Verifier.cs states its rules); the only form a back end reads.</summary>
public enum Stage : byte { High, Low }

public sealed class Body : IIrVars
{
    int IIrVars.VarCount => Vars.Count;
    TypeDesc? IIrVars.VarType(int i) => Vars[i].Type;
    public MethodDesc Method = null!;
    public Stage Stage;
    /// <summary>The low stage: the function the body is (its signature, name and facts).</summary>
    public LowFunction? Function;
    public readonly List<Block> Blocks = [];
    public Region Root = null!;
    public readonly List<Region> Regions = [];
    public Node[] Args = [];
    /// <summary>The IL locals and arguments that are not SSA values (written in a protected region or a finally, or
    /// whose address is taken): variables of their own, read and written by VarLd and VarSt.</summary>
    public readonly List<Var> Vars = [];
    /// <summary>The method allocates on the shadow stack (localloc): it has a frame.</summary>
    public bool UsesLocAlloc;
    /// <summary>il-runtime: a filter reads a struct argument (the caller's copy, which a filter's own function cannot
    /// reach): the method's filters run where their handler is reached, after the inner finally blocks (one pass).</summary>
    public bool FiltersOnePass;
    /// <summary>(Graph.Dominators) the dominators last made for the body, with the graph they were made of: used again while the
    /// graph is that one.</summary>
    internal object? DomMemo;
    int _nextId;
    public int NextId() => _nextId++;
    /// <summary>(FlatToNodes) the next id the Node form gives, its flat source's.</summary>
    internal void SetNextId(int next) => _nextId = next;
    public int ValueCount => _nextId;
    int _version;
    /// <summary>The body's edit count (ME-B.3): every pass that changes a high-stage body in place bumps it (Edited) when it changed
    /// anything, unconditionally when it cannot tell. With ValueCount (NextId advancing) it says a body is the one an analysis was made
    /// for (Memory/Owners.cs FlowLocal.Current: lowering's plan reuses the solve's local part of an unchanged body).</summary>
    public int Version => _version;
    public void Edited() => _version++;
    /// <summary>(FlatToNodes) the Node form's edit count, its flat source's.</summary>
    internal void SetVersion(int version) => _version = version;

    /// <summary>Every node of the blocks, each block's phis then its code: a foreach over it allocates nothing (NodeWalk), a LINQ
    /// call or an IEnumerable gets the iterator below, as before.</summary>
    public NodeWalk Nodes() => new(this);

    internal IEnumerable<Node> NodesIterator()
    {
        foreach (var b in Blocks)
        {
            foreach (var n in b.Phis) yield return n;
            foreach (var n in b.Code) yield return n;
        }
    }

    /// <summary>Body.Nodes as a value: the nested foreach of NodesIterator written out as a struct enumerator (the same lists'
    /// enumerators, taken at the same points, so an edit during the walk throws as it did).</summary>
    public readonly struct NodeWalk : IEnumerable<Node>
    {
        readonly Body _b;
        internal NodeWalk(Body b) => _b = b;
        public Enumerator GetEnumerator() => new(_b);
        IEnumerator<Node> IEnumerable<Node>.GetEnumerator() => _b.NodesIterator().GetEnumerator();
        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => _b.NodesIterator().GetEnumerator();

        public struct Enumerator
        {
            List<Block>.Enumerator _blocks;
            List<Node>.Enumerator _inner;
            Block? _block;
            int _phase; // (0: the next block; 1: its phis; 2: its code)
            internal Enumerator(Body b) { _blocks = b.Blocks.GetEnumerator(); _inner = default; _block = null; _phase = 0; }
            public Node Current => _inner.Current;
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
                    if (_phase == 1) { _inner = _block!.Code.GetEnumerator(); _phase = 2; continue; }
                    _phase = 0;
                }
            }
        }
    }

    public string Dump()
    {
        var sb = new StringBuilder();
        foreach (var b in Blocks)
        {
            sb.Append($"{b} [{b.Region}] preds({string.Join(",", b.Preds)}) succs({string.Join(",", b.Succs)})\n");
            foreach (var n in b.Phis) sb.Append("  ").Append(Format(n)).Append('\n');
            foreach (var n in b.Code) sb.Append("  ").Append(Format(n)).Append('\n');
        }
        return sb.ToString();
    }

    public static string Format(Node n)
    {
        var sb = new StringBuilder();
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
}
