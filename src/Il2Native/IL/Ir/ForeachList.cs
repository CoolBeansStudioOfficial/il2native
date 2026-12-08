#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using Internal.TypeSystem;

namespace Il2Native.IL.Ir;

/// <summary>
/// `foreach` over a List&lt;T&gt; without its enumerator: the struct is a local of the method, used only through
/// GetEnumerator, MoveNext and Current, so its fields are plain values and MoveNext is a few tests in the loop. The loop
/// test of `while (e.MoveNext())` becomes what MoveNext does (List.cs):
/// <code>
///   if (_version != list._version) throw InvalidOperationException (the same ThrowHelper call MoveNextRare makes);
///   if ((uint)_index >= (uint)list._size) exit;
///   current = list._items[_index]; _index++;
/// </code>
/// and `Current` is that element, an element load the borrow pass treats like any other (a borrow while nothing in
/// the body writes the list, counted when something does: `l.Clear()` in the body keeps the element alive as .NET's
/// enumerator does). Only the pattern the C# compiler writes is taken: one GetEnumerator stored into a local, one
/// MoveNext on it that ends its block in the branch on its result, its Current calls dominated by the loop body's
/// entry, nothing else touching the local. The enumerator's copy, the call into GetEnumerator, the frame slot and its
/// counts are gone (frames tree scene: 316 to 44 us a frame). IL2NATIVE_NO_FOREACH_LIST=1: off.
/// </summary>
static class ForeachList
{
    static readonly bool s_off = Environment.GetEnvironmentVariable("IL2NATIVE_NO_FOREACH_LIST") == "1";
    /// <summary>IL2NATIVE_FOREACH_LIST_BREAK=1 (test switch, the rule broken): the version check compares the enumerator's
    /// version with itself, so a list changed in the loop is not noticed.</summary>
    static readonly bool s_break = Environment.GetEnvironmentVariable("IL2NATIVE_FOREACH_LIST_BREAK") == "1";
    static readonly bool s_trace = Environment.GetEnvironmentVariable("IL2NATIVE_FOREACH_TRACE") == "1";

    public static void Run(Body body)
    {
        if (s_off || body.Vars.Count == 0) return;
        for (int s = 0; s < body.Vars.Count; s++)
            if (IsListEnumerator(body.Vars[s].Type)) TryOne(body, s);
    }

    static bool IsListEnumerator(TypeDesc? t) =>
        t is MetadataType { IsValueType: true } mt && mt.GetName() == "Enumerator" && mt.ContainingType is MetadataType ct
        && ct.GetName() == "List`1" && ct.GetNamespace() == "System.Collections.Generic";

    static bool Named(Node n, string type, string method) =>
        n.Op == Opc.Call && n.X is MethodDesc m && m.GetName() == method && m.OwningType is MetadataType t && t.GetName() == type;

    static void TryOne(Body body, int slot)
    {
        var v = body.Vars[slot];
        if (!v.InFrame || v.ArgIndex >= 0) { if (s_trace) Console.Error.WriteLine("FE bail 1"); return; }
        // every use of the variable
        Node? initSt = null, moveNext = null, moveLoc = null;
        var currents = new List<(Node call, Node loc)>();
        var locs = new List<Node>();
        foreach (var b in body.Blocks)
            foreach (var n in b.Code)
            {
                if (n.Op == Opc.VarLd && (int)n.I == slot) { if (s_trace) Console.Error.WriteLine("FE bail 2"); return; }
                if (n.Op == Opc.VarSt && (int)n.I == slot) { if (initSt != null) { if (s_trace) Console.Error.WriteLine("FE bail 3"); return; } initSt = n; }
                if (n.Op == Opc.LocA && (int)n.I == slot) locs.Add(n);
            }
        if (initSt == null || initSt.A.Length != 1) { if (s_trace) Console.Error.WriteLine("FE bail 4"); return; }
        var g = initSt.A[0];
        if (!Named(g, "List`1", "GetEnumerator") || g.A.Length != 1 || g.A[0].Kind != VK.Ref || g.Kind != VK.Struct) { if (s_trace) Console.Error.WriteLine("FE bail 5"); return; }
        var listType = ((MethodDesc)g.X!).OwningType as MetadataType;
        if (listType == null) { if (s_trace) Console.Error.WriteLine("FE bail 6"); return; }
        foreach (var b in body.Blocks)
            foreach (var n in b.Code)
                for (int k = 0; k < n.A.Length; k++)
                {
                    var a = n.A[k];
                    if (a.Op != Opc.LocA || (int)a.I != slot) continue;
                    if (k != 0 || n.Op != Opc.Call || n.A.Length != 1) { if (s_trace) Console.Error.WriteLine("FE bail 7"); return; }
                    if (Named(n, "Enumerator", "MoveNext")) { if (moveNext != null) { if (s_trace) Console.Error.WriteLine("FE bail 8"); return; } moveNext = n; moveLoc = a; }
                    else if (Named(n, "Enumerator", "get_Current")) currents.Add((n, a));
                    else { if (s_trace) Console.Error.WriteLine("FE bail 9"); return; }
                }
        if (moveNext == null || moveLoc == null || moveNext.Kind != VK.I32) { if (s_trace) Console.Error.WriteLine("FE bail 10"); return; }
        var h = moveNext.Block;
        if (h.Term is not { Op: Opc.BrIf } term || term.A[0] != moveNext || h.Succs.Count != 2 || h.Succs[0] == h.Succs[1]) { if (s_trace) Console.Error.WriteLine("FE bail 11"); return; }
        // (the loop's header holds the test only: LocA, the call, the branch)
        if (h.Code.Count != 3 || h.Code[0] != moveLoc || h.Code[1] != moveNext) { if (s_trace) Console.Error.WriteLine("FE bail 12 count=" + h.Code.Count + " phis=" + h.Phis.Count + " ops=" + string.Join(",", h.Code.Select(c => c.Op))); return; }
        var tBlk = h.Succs[0]; var xBlk = h.Succs[1];
        if (tBlk.Preds.Count != 1 || tBlk.Preds[0] != h) { if (s_trace) Console.Error.WriteLine("FE bail 13"); return; }
        var elemType = ((MethodDesc)moveNext.X!).OwningType.Instantiation[0];
        // dominance: the initialisation before the header, the body's entry over every Current
        var dom = new Dom(body);
        if (!dom.Dominates(initSt.Block, h) || initSt.Block == h) { if (s_trace) Console.Error.WriteLine("FE bail 14"); return; }
        foreach (var (call, _) in currents) if (!dom.Dominates(tBlk, call.Block)) { if (s_trace) Console.Error.WriteLine("FE bail 15"); return; }
        // (the callee's own operand: every Current is typed as the element)
        foreach (var (call, _) in currents) if (call.Kind != Kinds.Of(elemType)) { if (s_trace) Console.Error.WriteLine("FE bail 16"); return; }
        var list = g.A[0];
        FieldDesc? fItems = listType.GetField("_items"u8), fSize = listType.GetField("_size"u8), fVer = listType.GetField("_version"u8);
        var ctx = body.Method.Context;
        MethodDesc? thrower = null;
        try { thrower = (ctx.SystemModule.GetType("System"u8, "ThrowHelper"u8) as MetadataType)?.GetMethod("ThrowInvalidOperationException_InvalidOperation_EnumFailedVersion"u8, null); }
        catch (TypeSystemException) { }
        if (fItems == null || fSize == null || fVer == null || thrower == null || thrower.Signature.Length != 0 || !thrower.Signature.IsStatic) { if (s_trace) Console.Error.WriteLine("FE bail 17"); return; }

        var i32 = ctx.GetWellKnownType(WellKnownType.Int32);
        var boolT = ctx.GetWellKnownType(WellKnownType.Boolean);
        int idxSlot = slot, verSlot = body.Vars.Count;
        v.Kind = VK.I32; v.Type = i32; v.InFrame = false; v.Offset = 0;
        body.Vars.Add(new Var { Kind = VK.I32, Type = i32 });

        int off = moveNext.ILOffset;
        Node New(Opc op, VK k, StackType st, TypeDesc? t, Block blk, params Node[] a)
        {
            var n = new Node { Op = op, Kind = k, SType = st, Type = t, A = a, Block = blk, Id = body.NextId(), ILOffset = off, Inl = moveNext.Inl };
            return n;
        }
        Node Field(Block blk, FieldDesc f, Node o) => New(Opc.LdFld, Kinds.Of(f.FieldType), Kinds.StackOf(f.FieldType), f.FieldType, blk, o).WithX(f);
        Node VarLd(Block blk, int s) => New(Opc.VarLd, VK.I32, StackType.Int32, i32, blk).WithI(s);
        Node VarSt(Block blk, int s, Node val) => New(Opc.VarSt, VK.Void, StackType.None, null, blk, val).WithI(s);
        Node ConstI(Block blk, int c) => New(Opc.Const, VK.I32, StackType.Int32, i32, blk).WithI(c);
        Node Cmp(Block blk, CmpOp op, Node a, Node b) { var n = New(Opc.Cmp, VK.I32, StackType.Int32, boolT, blk, a, b); n.Sub = (byte)op; return n; }

        // the initialisation: version and index
        {
            var ib = initSt.Block;
            var ver = Field(ib, fVer, list);
            var st1 = VarSt(ib, verSlot, ver);
            var zero = ConstI(ib, 0);
            var st2 = VarSt(ib, idxSlot, zero);
            // (the call that made the enumerator goes, and the store: the new nodes take the store's place)
            int at = ib.Code.IndexOf(initSt);
            ib.Code.RemoveAt(at);
            if (g.Block == ib && ib.Code.IndexOf(g) is var gi and >= 0) { ib.Code.RemoveAt(gi); if (gi < at) at--; }
            else g.Block.Code.Remove(g);
            ib.Code.InsertRange(at, [ver, st1, zero, st2]);
        }
        // the loop's test, in new blocks
        var region = h.Region;
        Block NewBlock() { var nb = new Block { Id = body.Blocks.Count, ILStart = -1, Region = region }; body.Blocks.Add(nb); return nb; }
        var bThrow = NewBlock(); var bChk = NewBlock(); var bNext = NewBlock();
        // (the header keeps the IL start of the block that branched on MoveNext, but now branches on the version check: what the
        // constant propagation finds of the new branches is no fact for the next import's IL branch (ImportFacts.BranchTo). As a
        // fact, the version check's Top became NoWay on MoveNext's branch and the loop and all after it were pruned: f241)
        h.NoBranchFact = bThrow.NoBranchFact = bChk.NoBranchFact = bNext.NoBranchFact = true;
        h.Code.Clear();
        {
            var a1 = VarLd(h, verSlot); var a2 = Field(h, fVer, list); var ne = Cmp(h, CmpOp.Ne, a1, s_break ? a1 : a2);
            var br = New(Opc.BrIf, VK.Void, StackType.None, null, h, ne);
            h.Code.AddRange([a1, a2, ne, br]);
        }
        {
            var c = New(Opc.Call, VK.Void, StackType.None, null, bThrow); c.X = thrower; c.Sub = (byte)CallKind.Direct;
            var u = New(Opc.Unreachable, VK.Void, StackType.None, null, bThrow);
            bThrow.Code.AddRange([c, u]);
        }
        {
            var i = VarLd(bChk, idxSlot); var sz = Field(bChk, fSize, list); var ge = Cmp(bChk, CmpOp.GeUn, i, sz);
            var br = New(Opc.BrIf, VK.Void, StackType.None, null, bChk, ge);
            bChk.Code.AddRange([i, sz, ge, br]);
        }
        Node cur;
        {
            var items = Field(bNext, fItems, list); var i = VarLd(bNext, idxSlot);
            cur = New(Opc.LdElem, Kinds.Of(elemType), Kinds.StackOf(elemType), elemType, bNext, items, i).WithX(elemType);
            var one = ConstI(bNext, 1); var add = New(Opc.Bin, VK.I32, StackType.Int32, i32, bNext, i, one); add.Sub = (byte)BinOp.Add;
            var st = VarSt(bNext, idxSlot, add);
            var go = New(Opc.Br, VK.Void, StackType.None, null, bNext);
            bNext.Code.AddRange([items, i, cur, one, add, st, go]);
        }
        // edges: h -> throw, check; check -> exit, next; next -> body
        h.Succs.Clear(); h.Succs.Add(bThrow); h.Succs.Add(bChk);
        bThrow.Preds.Add(h); bChk.Preds.Add(h);
        bChk.Succs.Add(xBlk); bChk.Succs.Add(bNext); bNext.Preds.Add(bChk);
        bNext.Succs.Add(tBlk);
        xBlk.Preds[xBlk.Preds.IndexOf(h)] = bChk;
        tBlk.Preds[0] = bNext;
        // Current: the element
        var replaced = new HashSet<Node>(currents.Select(c => c.call));
        foreach (var b in body.Blocks)
        {
            foreach (var n in b.Phis) for (int k = 0; k < n.A.Length; k++) if (replaced.Contains(n.A[k])) n.A[k] = cur;
            foreach (var n in b.Code) for (int k = 0; k < n.A.Length; k++) if (replaced.Contains(n.A[k])) n.A[k] = cur;
        }
        foreach (var (call, loc) in currents) { call.Block.Code.Remove(call); call.Block.Code.Remove(loc); }
    }

    /// <summary>Dominators over the blocks that can be reached from the entry (Cooper, Harvey and Kennedy).</summary>
    sealed class Dom
    {
        readonly Dictionary<Block, int> _idx = new();
        readonly int[] _idom;
        readonly Block[] _rpo;

        public Dom(Body body)
        {
            var seen = new HashSet<Block>();
            var post = new List<Block>();
            var stack = new Stack<(Block, int)>();
            var entry = body.Blocks[0];
            seen.Add(entry); stack.Push((entry, 0));
            while (stack.Count > 0)
            {
                var (b, i) = stack.Pop();
                if (i < b.Succs.Count) { stack.Push((b, i + 1)); var s = b.Succs[i]; if (seen.Add(s)) stack.Push((s, 0)); }
                else post.Add(b);
            }
            post.Reverse();
            _rpo = post.ToArray();
            for (int i = 0; i < _rpo.Length; i++) _idx[_rpo[i]] = i;
            _idom = new int[_rpo.Length];
            Array.Fill(_idom, -1);
            _idom[0] = 0;
            for (bool changed = true; changed;)
            {
                changed = false;
                for (int i = 1; i < _rpo.Length; i++)
                {
                    int nd = -1;
                    foreach (var p in _rpo[i].Preds)
                    {
                        if (!_idx.TryGetValue(p, out int pi) || _idom[pi] < 0) continue;
                        nd = nd < 0 ? pi : Intersect(pi, nd);
                    }
                    if (nd != _idom[i]) { _idom[i] = nd; changed = true; }
                }
            }
        }

        int Intersect(int a, int b)
        {
            while (a != b) { while (a > b) a = _idom[a]; while (b > a) b = _idom[b]; }
            return a;
        }

        public bool Dominates(Block a, Block b)
        {
            if (!_idx.TryGetValue(a, out int ia) || !_idx.TryGetValue(b, out int ib)) return false;
            for (int x = ib; ; x = _idom[x]) { if (x == ia) return true; if (x == 0 || _idom[x] < 0) return false; }
        }
    }
}
