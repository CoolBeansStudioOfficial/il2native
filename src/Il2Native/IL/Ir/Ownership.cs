#nullable enable
using System.Collections.Generic;
using System.Linq;

namespace Il2Native.IL.Ir;

/// <summary>Naive reference counting on the IR (the first correct form; the borrow rules come back later as passes,
/// each with its switch). Every reference value is owned: it holds one count from its definition (a load counts
/// what it read; an argument is counted on entry) to its last use. A use that stores the value (a field, an element,
/// a static, a variable, a return, a throw, a phi) takes that count when it is the last use, and a new one otherwise;
/// any other last use is followed by a release. Liveness is SSA liveness, with the handlers of the enclosing try
/// regions as successors of every block in them, and a finally's end followed by its try's leave targets.
///
/// Lowering keeps each reference value in a local of its own that is zero whenever it holds no count (a release or
/// a move clears it), so a release of a value that may already be dead costs nothing: that is what lets a handler's
/// entry, a block's entry and an exception leaving the function release what may be live without knowing the path.</summary>
public static class Ownership
{
    public sealed class Info
    {
        public readonly Dictionary<FBlock, HashSet<FNode>> LiveIn = new(), LiveOut = new();
        /// <summary>Phi operands (phi, index) whose count moves into the phi; the others are counted again.</summary>
        public readonly HashSet<(FNode, int)> PhiMoves = [];
        /// <summary>All reference values of the body (each one's local is released when an exception leaves).</summary>
        public readonly List<FNode> RefValues = [];
        /// <summary>An address into an object (a field's, an element's, a box's data) and the references it points
        /// into: each of those lives as long as the address is used (a GC's interior pointer: the object must not be
        /// freed under it).</summary>
        public readonly Dictionary<FNode, List<FNode>> Bases = new();
    }

    /// <summary>The operations whose address result points into one of their operands (the operand's object, or the
    /// object an operand address points into): field and element addresses, a box's data, address arithmetic and
    /// conversion, and a call's returned byref (a span's, an array's data reference, an accessor's). A pointer loaded
    /// from memory points into nothing known here.</summary>
    internal static bool Derives<T>(T n) where T : IIrNode<T> => n.Kind == VK.Ptr && n.Op is Opc.LdFldA or Opc.LdElemA or Opc.Unbox or Opc.Bin or Opc.Conv or Opc.Call or Opc.CallI
        || ByRefLike(n) && n.Op is Opc.Call or Opc.CallI or Opc.NewObj or Opc.LdObj or Opc.MkRefAny
        || n.Kind == VK.Ptr && n.Op == Opc.RefAnyVal
        // (a byref field's load, a span's _reference: the address it holds is into what the span keeps)
        || n.Kind == VK.Ptr && n.Op == Opc.LdFld && n.X is Internal.TypeSystem.FieldDesc { FieldType: Internal.TypeSystem.ByRefType }
        || n.Kind == VK.I32 && n.Op == Opc.Call && IsAddressOf(n)
        // (arithmetic on such an int: `Rt.AddressOf(o) + offset` is still an address into o, and the object lives to the last use of what is read through it;
        // FindBases gives such a node bases only when an operand has some)
        || n.Kind == VK.I32 && n.Op is Opc.Bin or Opc.Conv;

    /// <summary>A value of a byref-like struct (a Span: it holds an address into an object, so it keeps it as one).</summary>
    internal static bool ByRefLike<T>(T n) where T : IIrNode<T> => n.Kind == VK.Struct && n.Type is Internal.TypeSystem.DefType { IsByRefLike: true };

    /// <summary>il-runtime: the runtime's own addresses of an object as an int (Rt.AddressOf, ArrayData, StringData):
    /// the runtime's C# was written for the operation-tree front end, which kept a local to the end of its scope, so
    /// `Engine.Write(Rt.ArrayData(text), n)` relied on text living on; an int derived from them keeps the object as an
    /// address does (the int itself: arithmetic on it is not followed).</summary>
    internal static bool IsAddressOf<T>(T n) where T : IIrNode<T> => n.Op == Opc.Call && n.X is Internal.TypeSystem.MethodDesc m && m.OwningType is Internal.TypeSystem.MetadataType t
        && t.GetName() == "Rt" && t.GetNamespace() == "Il2Native.Runtime" && m.GetName() is "AddressOf" or "ArrayData" or "StringData";

    /// <summary>il-runtime: the reference an address points into, as Derives follows it (a pinned local keeps it:
    /// Importer's Pinning.cs), or none (null, the default handle). Over both forms (the import's flat one, the Node form's passes).</summary>
    public static T? RootOf<T>(T n) where T : IIrNode<T>
    {
        if (n.Kind == VK.Ref) return n.Op is Opc.LdNull or Opc.LdStr ? default : n;
        if (!Derives(n)) return default;
        for (int i = 0, c = n.ArgCount; i < c; i++)
            if (RootOf(n.Arg(i)) is { } r && !T.Nil(r)) return r;
        return default;
    }

    /// <summary>The frame variable of a byref-like struct (a Span) that operand a addresses, through field addresses
    /// inside it (`ldloca s`, `ldloca s; ldflda _reference`), or -1.</summary>
    internal static int ByRefLikeLocal<TB, T>(TB body, T a) where TB : IIrVars where T : IIrNode<T>
    {
        for (int guard = 0; guard < 8 && a.Op == Opc.LdFldA && a.ArgCount == 1; guard++) a = a.Arg(0);
        return a.Op == Opc.LocA && (int)a.I < body.VarCount && body.VarType((int)a.I) is Internal.TypeSystem.DefType { IsByRefLike: true } ? (int)a.I : -1;
    }

    /// <summary>The variables a node writes through an address of a byref-like local, and what it writes there: a
    /// constructor or any call on the local's address (`new ReadOnlySpan&lt;byte&gt;(a, off, n)` into a local is
    /// `Call ..ctor(LocA, a, off, n)`), or a store through it, keeps every reference operand and the bases of every
    /// address operand, for all of the local's reads, as a span stored into it does.</summary>
    internal static IEnumerable<(int Slot, T Operand)> ByRefLikeLocalWrites<TB, T>(TB body, T n) where TB : IIrVars where T : IIrNode<T>
    {
        int na = n.ArgCount;
        if (n.Op is Opc.VarSt or Opc.VarLd or Opc.LocA || na < 2) yield break;
        for (int k = 0; k < na; k++)
        {
            int slot = ByRefLikeLocal(body, n.Arg(k));
            if (slot < 0) continue;
            // (the receiver of a method that cannot write it: `span.CopyTo(dest)`, `span.Slice(i)`. The span's own
            // address is how such a method reads it, and what the other operands are is not put in it. Taken as a
            // write until 2026-12-05, `CopyTo(new Span(arr))` made arr a base of the span local for all its reads,
            // and in a loop the array stayed live across the phi that took it: it was let go before the phi's copy
            // and LINQ read a freed source (test f586; the self-hosted Groups.cs BuildGraph))
            if (k == 0 && ReceiverReadOnly(n)) continue;
            for (int j = 0; j < na; j++) if (j != k) yield return (slot, n.Arg(j));
        }
    }

    /// <summary>An instance call (not a constructor) whose receiver it cannot write: a method of a readonly struct
    /// (Span, ReadOnlySpan) or a readonly member ([IsReadOnly] on the method).</summary>
    internal static bool ReceiverReadOnly<T>(T n) where T : IIrNode<T>
    {
        if (n.Op != Opc.Call || n.X is not Internal.TypeSystem.MethodDesc m || m.Signature.IsStatic || m.IsConstructor) return false;
        var def = m.GetTypicalMethodDefinition();
        if (def is Internal.TypeSystem.Ecma.EcmaMethod em && em.HasCustomAttribute("System.Runtime.CompilerServices", "IsReadOnlyAttribute")) return true;
        return def.OwningType is Internal.TypeSystem.Ecma.EcmaType et && et.HasCustomAttribute("System.Runtime.CompilerServices", "IsReadOnlyAttribute");
    }

    /// <summary>The bases of each derived address, in definition order (an address of an address has its bases).
    /// Phis of addresses are not followed: an address carried around a loop does not keep its object; phis of byref-like
    /// values (spans) are.</summary>
    /// <summary>Bases a call's result has besides its operands: the replaceable object its callee's address points into, read
    /// again after the call by the plan (Memory/Plan.cs's reloads).</summary>
    /// (the body's table, by the call's node index)
    internal sealed class ExtraBaseTable : Dictionary<int, List<FNode>> { }
    internal static Dictionary<int, List<FNode>> ExtraBases(FBody body) => body.SideOrNew<ExtraBaseTable>();

    internal static void FindBases(FBody body, Info info)
    {
        var extra = body.Side<ExtraBaseTable>();
        // (a variable of an address or a span (a local the IL stores a Span in, a ref local in the frame): everything
        // ever stored into it, for every read of it, wherever it is: a span local read in a loop keeps the array it
        // was made over. A read on a path before the store makes the base live there too: at worst a count kept
        // longer, never one let go early. Repeated until nothing changes: a read's bases feed what is made from it)
        var varBases = new Dictionary<int, HashSet<FNode>>();
        for (bool changed = true; changed;)
        {
            changed = false;
            foreach (var b in body.Blocks)
            {
                // (a phi of byref-like values, `c ? new BitHelper(span) : new BitHelper(new int[n])`: its inputs' bases,
                // so a span made in one arm keeps its array wherever the phi's value goes)
                foreach (var phi in b.Phis)
                {
                    if (!ByRefLike(phi)) continue;
                    List<FNode>? pl = null;
                    foreach (var x in phi.A) if (x != phi && info.Bases.TryGetValue(x, out var xb)) (pl ??= []).AddRange(xb);
                    if (pl == null) continue;
                    var pd = pl.Distinct().ToList();
                    if (!info.Bases.TryGetValue(phi, out var po) || po.Count != pd.Count) { info.Bases[phi] = pd; changed = true; }
                }
                foreach (var n in b.Code)
                {
                    List<FNode>? l = null;
                    foreach (var (slot, x) in ByRefLikeLocalWrites(body, n))
                    {
                        IEnumerable<FNode> kept = IsRef(x) ? (x.Op is Opc.LdNull or Opc.LdStr ? [] : [x]) : info.Bases.TryGetValue(x, out var xb) ? xb : [];
                        foreach (var y in kept)
                        {
                            if (!varBases.TryGetValue(slot, out var set)) varBases[slot] = set = [];
                            changed |= set.Add(y);
                        }
                    }
                    if (n.Op == Opc.VarSt && n.ArgCount > 0 && info.Bases.TryGetValue(n.A[0], out var sb))
                    {
                        if (!varBases.TryGetValue((int)n.I, out var set)) varBases[(int)n.I] = set = [];
                        foreach (var x in sb) changed |= set.Add(x);
                        continue;
                    }
                    if (n.Op is Opc.LocA or Opc.VarLd) { if (varBases.TryGetValue((int)n.I, out var vb)) l = vb.ToList(); }
                    else if (Derives(n))
                        foreach (var a in n.A)
                        {
                            // (a struct with references is a base too: a span made from an ArraySegment points into
                            // the array the segment holds)
                            if (IsRef(a) && a.Op is not (Opc.LdNull or Opc.LdStr)) (l ??= []).Add(a);
                            else if (info.Bases.TryGetValue(a, out var ab)) (l ??= []).AddRange(ab);
                        }
                    if (n.Op == Opc.Call && extra != null && extra.TryGetValue(n.Ix, out var eb) && eb.All(x => x.Block == b && b.Code.Contains(x))) (l ??= []).AddRange(eb);
                    if (l == null) continue;
                    var d = l.Distinct().ToList();
                    if (!info.Bases.TryGetValue(n, out var old) || old.Count != d.Count) { info.Bases[n] = d; changed = true; }
                }
            }
        }
    }

    /// <summary>A reference that something besides this function holds: an argument (the caller's), one loaded from
    /// a field, element, static, variable or address, or a cast of one (castclass, isinst, Unsafe.As).</summary>
    internal static bool HeldElsewhere(FNode v) => v.Op is Opc.Arg or Opc.LdFld or Opc.LdElem or Opc.LdSFld or Opc.VarLd or Opc.LdInd
        || v.Op is Opc.CastClass or Opc.IsInst && HeldElsewhere(v.A[0])
        || v.Op == Opc.Call && v.ArgCount == 1 && v.A[0].Kind == VK.Ref && v.X is Internal.TypeSystem.MethodDesc m && m.GetName() == "As"
            && m.OwningType is Internal.TypeSystem.MetadataType { Name: var _ } ut && ut.GetName() == "Unsafe" && HeldElsewhere(v.A[0]);

    /// <summary>A value that holds counts: a reference, or a struct with references in it.</summary>
    internal static bool IsRef(FNode n) => n.Kind == VK.Ref || n.Kind == VK.Struct && n.Type != null && Kinds.Counted(n.Type);

    /// <summary>Operand i of n takes a count (a store of it).</summary>
    public static bool Consumes<T>(T n, int i) where T : IIrNode<T> => n.Op switch
    {
        Opc.StFld => i == 1, Opc.StSFld => i == 0, Opc.StElem => i == 2, Opc.StInd => i == 1, Opc.VarSt => i == 0,
        Opc.Ret => i == 0, Opc.Throw => i == 0, Opc.Rethrow => i == 0, Opc.Box => i == 0,
        _ => false,
    };

    /// <summary>The analysis without the insertion (Memory/Plan.cs builds on it): the edges split, the reference
    /// values, the bases and the naive liveness.</summary>
    public static Info Analyze(FBody body)
    {
        SplitEdges(body);
        var info = new Info();
        foreach (var b in body.Blocks) { foreach (var n in b.Phis) if (IsRef(n)) info.RefValues.Add(n); foreach (var n in b.Code) if (IsRef(n)) info.RefValues.Add(n); }
        FindBases(body, info);
        Liveness(body, info);
        return info;
    }

    public static Info Run(FBody body)
    {
        var info = Analyze(body);
        foreach (var b in body.Blocks) Insert(body, b, info);
        // the arguments are counted on entry
        // (each right after its argument: before the release of an argument nothing uses, which follows it)
        var entry = body.Blocks[0];
        foreach (var a in body.Args)
            if (IsRef(a)) entry.Code.Insert(entry.Code.IndexOf(a) + 1, body.Make(Opc.Retain, VK.Void, entry, [a]));
        return info;
    }

    /// <summary>An edge from a block with several successors into a block with phis gets a block of its own, where the
    /// phis' copies go.</summary>
    internal static void SplitEdges(FBody body)
    {
        foreach (var p in body.Blocks.ToList())
        {
            if (p.Succs.Distinct().Count() < 2) continue;
            foreach (var s in p.Succs.Distinct().ToList())
            {
                if (s.Phis.Count == 0) continue;
                var e = body.NewBlock(body.Blocks.Count, s.ILStart, s.Region.Contains(p.Region) ? s.Region : p.Region);
                e.Region.Blocks.Add(e);
                e.Code.Add(body.Make(Opc.Br, VK.Void, e));
                body.Blocks.Add(e);
                for (int i = 0; i < p.Succs.Count; i++) if (p.Succs[i] == s) p.Succs.Set(i, e);
                for (int i = 0; i < s.Preds.Count; i++) if (s.Preds[i] == p) s.Preds.Set(i, e);
                e.Preds.Add(p); e.Succs.Add(s);
                body.Edited();
            }
        }
    }

    /// <summary>The handler entries an exception in this block can reach (every handler of every enclosing try).</summary>
    public static List<FBlock> ExceptionSuccs(FBlock b)
    {
        var l = new List<FBlock>();
        for (var r = b.Region; !r.IsNull; r = r.Parent)
        {
            if (r.Kind != RegionKind.Try) continue;
            foreach (var h in r.Handlers) { if (!h.Filter.IsNull) l.Add(h.Filter.Entry); l.Add(h.Entry); }
        }
        return l;
    }

    /// <summary>The blocks of a region and of every region inside it.</summary>
    public static List<FBlock> BlocksWithin(FRegion r)
    {
        var l = new List<FBlock>();
        void Add(FRegion x) { foreach (var b in x.Blocks) l.Add(b); foreach (var c in x.Children) Add(c); }
        Add(r);
        return l;
    }

    /// <summary>A finally's end continues to its try's leave targets (the leaves run the finally first).</summary>
    internal static Dictionary<FBlock, List<FBlock>> FinallyEnds(FBody body)
    {
        var d = new Dictionary<FBlock, List<FBlock>>();
        foreach (var r in body.Regions)
        {
            if (r.Kind is not (RegionKind.Finally or RegionKind.Fault)) continue;
            var inside = BlocksWithin(r.Try).ToHashSet();
            var targets = inside.SelectMany(b => b.Succs).Where(t => !inside.Contains(t)).Distinct().ToList();
            foreach (var b in BlocksWithin(r)) if (b.TermOrNull?.Op == Opc.EndFinally) d[b] = targets;
        }
        return d;
    }

    internal static void Liveness(FBody body, Info info)
    {
        var ends = FinallyEnds(body);
        var exc = body.Blocks.ToDictionary(b => b, b => ExceptionSuccs(b).ToList());
        var none = System.Array.Empty<FNode>();
        var one = new Dictionary<FNode, IReadOnlyList<FNode>>();
        LiveSets.Solve(body, ends, exc, a => IsRef(a) ? (one.TryGetValue(a, out var l) ? l : one[a] = [a]) : info.Bases.TryGetValue(a, out var bs) ? bs : none, null, info.LiveIn, info.LiveOut);
    }

    static FNode Count(Opc op, FNode v, FBlock b, FBody body) => body.Make(op, VK.Void, b, [v]);

    static void Insert(FBody body, FBlock b, Info info)
    {
        var live = new HashSet<FNode>(info.LiveOut[b]);
        // the phi copies at the block's end (one successor, SplitEdges): a count moves unless the value lives on
        if (b.Succs.Distinct().Count() == 1 && b.Succs[0].Phis.Count > 0)
        {
            var s = b.Succs[0];
            int pi = s.Preds.IndexOf(b);
            var liveOn = new HashSet<FNode>(info.LiveIn[s]);
            foreach (var phi in s.Phis)
            {
                var v = phi.A[pi];
                if (!IsRef(v)) continue;
                if (!liveOn.Contains(v)) { info.PhiMoves.Add((phi, pi)); liveOn.Add(v); }
            }
            // what moves into a phi is not live after the block
            foreach (var phi in s.Phis) if (info.PhiMoves.Contains((phi, pi))) live.Remove(phi.A[pi]);
            foreach (var phi in s.Phis) if (IsRef(phi.A[pi]) && !info.PhiMoves.Contains((phi, pi))) live.Add(phi.A[pi]);
            // (values counted again for a phi are live through the copy: they are released at the successor's
            // entry if nothing else needs them there)
            foreach (var phi in s.Phis) if (IsRef(phi.A[pi])) live.Add(phi.A[pi]);
            // (an address copied into a phi: its objects live through the copy)
            foreach (var phi in s.Phis) if (!IsRef(phi.A[pi]) && info.Bases.TryGetValue(phi.A[pi], out var pb)) live.UnionWith(pb);
        }
        var code = b.Code;
        var output = new List<FNode>(code.Count * 2);
        // walking backwards, inserted nodes are collected in reverse
        for (int i = code.Count - 1; i >= 0; i--)
        {
            var n = code[i];
            var after = new List<FNode>();
            var before = new List<FNode>();
            if (IsRef(n) && !live.Contains(n) && !n.IsTerminator) after.Add(Count(Opc.Release, n, b, body));
            live.Remove(n);
            if (n.Op is not (Opc.Retain or Opc.Release))
            {
                var seen = new HashSet<FNode>();
                for (int k = 0; k < n.ArgCount; k++)
                {
                    var v = n.A[k];
                    if (!IsRef(v) || !seen.Add(v)) continue;
                    bool lastUse = !live.Contains(v);
                    bool moved = false;
                    for (int j = k; j < n.ArgCount; j++)
                    {
                        if (n.A[j] != v || !Consumes(n, j)) continue;
                        // (otherwise the store counts the value itself: lowering retains an operand that does not
                        // move; a Retain here as well counted it twice, a leak)
                        if (lastUse && !moved) { n.Moves |= 1u << j; moved = true; }
                    }
                    if (lastUse && !moved) after.Add(Count(Opc.Release, v, b, body));
                    live.Add(v);
                }
                // (an address's last use is its objects' last use too)
                for (int k = 0; k < n.ArgCount; k++)
                {
                    if (IsRef(n.A[k]) || !info.Bases.TryGetValue(n.A[k], out var bases)) continue;
                    foreach (var v in bases)
                    {
                        if (!seen.Add(v)) continue;
                        // (a terminator's: before it, as nothing runs after it here; the address it returns or
                        // branches with points into an object its caller or successor keeps)
                        // (but an object only this function holds, one it made or a call gave it, is not let go under
                        // a span or byref it returns: the caller would get freed memory; it stays, as a GC keeps it.
                        // A raw address returned, a native int, keeps nothing in .NET either)
                        bool keep = n.IsTerminator && !HeldElsewhere(v)
                            && !(n.A[k].Kind == VK.Ptr && n.A[k].Type is not Internal.TypeSystem.ByRefType);
                        if (!live.Contains(v) && !keep)
                            (n.IsTerminator ? before : after).Add(Count(Opc.Release, v, b, body));
                        live.Add(v);
                    }
                }
            }
            after.Reverse();
            output.AddRange(after);
            output.Add(n);
            before.Reverse();
            output.AddRange(before);
        }
        // at the block's entry: what a predecessor (or, for a handler, its try) may hold that is dead here
        var dead = new HashSet<FNode>();
        foreach (var p in b.Preds) foreach (var v in info.LiveOut[p]) dead.Add(v);
        if (b.Preds.Count == 0 && b != body.Blocks[0])
            foreach (var r in body.Regions)
                // (a filter's entry releases nothing of its try: see Plan.cs)
                if (r.Entry == b && r.IsHandler && r.Kind != RegionKind.Filter)
                    foreach (var tb in BlocksWithin(r.Try).Concat(!r.Filter.IsNull && r.Filter != r ? BlocksWithin(r.Filter) : []))
                    {
                        foreach (var v in info.LiveIn[tb]) dead.Add(v);
                        foreach (var n in tb.Phis.Concat(tb.Code)) if (IsRef(n)) dead.Add(n);
                    }
        dead.ExceptWith(info.LiveIn[b]);
        foreach (var phi in b.Phis) dead.Remove(phi);
        // (a phi nothing uses: its count, moved or copied in, goes at once, or it is lost on every pass)
        foreach (var phi in b.Phis) if (IsRef(phi) && !live.Contains(phi)) dead.Add(phi);
        foreach (var v in dead.OrderBy(v => v.Id)) output.Add(Count(Opc.Release, v, b, body));
        output.Reverse();
        // (a handler's caught value comes first, before what its entry releases)
        int cv = output.FindIndex(n => n.Op == Opc.CatchVal);
        if (cv > 0) { var c = output[cv]; output.RemoveAt(cv); output.Insert(0, c); }
        code.Clear();
        code.AddRange(System.Runtime.InteropServices.CollectionsMarshal.AsSpan(output));
    }
}

/// <summary>(temporary, stage 4) The control-flow helpers lowering (Lower/FunctionLowering.Plan.cs, Structure.cs) reads of its Node body, as
/// Ownership's flat ones give them for the plan's body; they go with lowering's Node form.</summary>
public static class NodeFlow
{
    /// <summary>Ownership.ExceptionSuccs of a Node block.</summary>
    public static IEnumerable<Block> ExceptionSuccs(Block b)
    {
        for (var r = b.Region; r != null; r = r.Parent)
        {
            if (r.Kind != RegionKind.Try) continue;
            foreach (var h in r.Handlers) { if (h.Filter != null) yield return h.Filter.Entry; yield return h.Entry; }
        }
    }

    /// <summary>Ownership.BlocksWithin of a Node region.</summary>
    public static IEnumerable<Block> BlocksWithin(Region r) => r.Blocks.Concat(r.Children.SelectMany(BlocksWithin));

    /// <summary>Ownership.FinallyEnds of a Node body.</summary>
    internal static Dictionary<Block, List<Block>> FinallyEnds(Body body)
    {
        var d = new Dictionary<Block, List<Block>>();
        foreach (var r in body.Regions)
        {
            if (r.Kind is not (RegionKind.Finally or RegionKind.Fault)) continue;
            var inside = BlocksWithin(r.Try!).ToHashSet();
            var targets = inside.SelectMany(b => b.Succs).Where(t => !inside.Contains(t)).Distinct().ToList();
            foreach (var b in BlocksWithin(r)) if (b.Term?.Op == Opc.EndFinally) d[b] = targets;
        }
        return d;
    }

    /// <summary>Ownership.IsRef of a Node value.</summary>
    internal static bool IsRef(Node n) => n.Kind == VK.Ref || n.Kind == VK.Struct && n.Type != null && Kinds.Counted(n.Type);
}
