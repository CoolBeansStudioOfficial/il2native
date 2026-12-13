#nullable enable
using System;
using System.Collections.Generic;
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
/// counts are gone (frames tree scene: 316 to 44 us a frame).
/// </summary>
static class ForeachList
{
    static readonly bool s_trace = Environment.GetEnvironmentVariable("IL2NATIVE_FOREACH_TRACE") == "1";

    public static void Run(FBody body)
    {
        if (body.VarCount == 0) return;
        for (int s = 0; s < body.VarCount; s++)
            if (IsListEnumerator(body.Var(s).Type)) TryOne(body, s);
    }

    static bool IsListEnumerator(TypeDesc? t) =>
        t is MetadataType { IsValueType: true } mt && mt.GetName() == "Enumerator" && mt.ContainingType is MetadataType ct
        && ct.GetName() == "List`1" && ct.GetNamespace() == "System.Collections.Generic";

    static bool Named(FNode n, string type, string method) =>
        n.Op == Opc.Call && n.X is MethodDesc m && m.GetName() == method && m.OwningType is MetadataType t && t.GetName() == type;

    static void Bail(string why) { if (s_trace) Console.Error.WriteLine("FE bail " + why); }

    static void TryOne(FBody body, int slot)
    {
        var v = body.Var(slot);
        if (!v.InFrame || v.ArgIndex >= 0) { Bail("1"); return; }
        // every use of the variable
        FNode initSt = default, moveNext = default, moveLoc = default;
        var currents = new List<(FNode call, FNode loc)>();
        foreach (var b in body.Blocks)
            foreach (var n in b.Code)
            {
                if (n.Op == Opc.VarLd && (int)n.I == slot) { Bail("2"); return; }
                if (n.Op == Opc.VarSt && (int)n.I == slot) { if (!initSt.IsNull) { Bail("3"); return; } initSt = n; }
            }
        if (initSt.IsNull || initSt.A.Count != 1) { Bail("4"); return; }
        var g = initSt.A[0];
        if (!Named(g, "List`1", "GetEnumerator") || g.A.Count != 1 || g.A[0].Kind != VK.Ref || g.Kind != VK.Struct) { Bail("5"); return; }
        var listType = ((MethodDesc)g.X!).OwningType as MetadataType;
        if (listType == null) { Bail("6"); return; }
        foreach (var b in body.Blocks)
            foreach (var n in b.Code)
            {
                var na = n.A;
                for (int k = 0; k < na.Count; k++)
                {
                    var a = na[k];
                    if (a.Op != Opc.LocA || (int)a.I != slot) continue;
                    if (k != 0 || n.Op != Opc.Call || na.Count != 1) { Bail("7"); return; }
                    if (Named(n, "Enumerator", "MoveNext")) { if (!moveNext.IsNull) { Bail("8"); return; } moveNext = n; moveLoc = a; }
                    else if (Named(n, "Enumerator", "get_Current")) currents.Add((n, a));
                    else { Bail("9"); return; }
                }
            }
        if (moveNext.IsNull || moveLoc.IsNull || moveNext.Kind != VK.I32) { Bail("10"); return; }
        var h = moveNext.Block;
        var term = h.Term;
        if (term.IsNull || term.Op != Opc.BrIf || term.A[0] != moveNext || h.Succs.Count != 2 || h.Succs[0] == h.Succs[1]) { Bail("11"); return; }
        // (the loop's header holds the test only: LocA, the call, the branch)
        if (h.Code.Count != 3 || h.Code[0] != moveLoc || h.Code[1] != moveNext) { Bail("12 count=" + h.Code.Count + " phis=" + h.Phis.Count); return; }
        var tBlk = h.Succs[0]; var xBlk = h.Succs[1];
        if (tBlk.Preds.Count != 1 || tBlk.Preds[0] != h) { Bail("13"); return; }
        var elemType = ((MethodDesc)moveNext.X!).OwningType.Instantiation[0];
        // dominance: the initialisation before the header, the body's entry over every Current
        var dom = body.Dominators;
        if (!dom.Dominates(initSt.Block, h) || initSt.Block == h) { Bail("14"); return; }
        foreach (var (call, _) in currents) if (!dom.Dominates(tBlk, call.Block)) { Bail("15"); return; }
        // (the callee's own operand: every Current is typed as the element)
        foreach (var (call, _) in currents) if (call.Kind != Kinds.Of(elemType)) { Bail("16"); return; }
        var list = g.A[0];
        FieldDesc? fItems = listType.GetField("_items"u8), fSize = listType.GetField("_size"u8), fVer = listType.GetField("_version"u8);
        var ctx = body.Method.Context;
        MethodDesc? thrower = null;
        try { thrower = (ctx.SystemModule.GetType("System"u8, "ThrowHelper"u8) as MetadataType)?.GetMethod("ThrowInvalidOperationException_InvalidOperation_EnumFailedVersion"u8, null); }
        catch (TypeSystemException) { }
        if (fItems == null || fSize == null || fVer == null || thrower == null || thrower.Signature.Length != 0 || !thrower.Signature.IsStatic) { Bail("17"); return; }

        var i32 = ctx.GetWellKnownType(WellKnownType.Int32);
        var boolT = ctx.GetWellKnownType(WellKnownType.Boolean);
        int idxSlot = slot, verSlot = body.VarCount;
        v.Kind = VK.I32; v.Type = i32; v.InFrame = false; v.Offset = 0;
        body.NewVar(VK.I32, i32);

        int off = moveNext.ILOffset;
        var inl = moveNext.Inl;
        FNode New(Opc op, VK k, StackType st, TypeDesc? t, FBlock blk, params ReadOnlySpan<FNode> a)
        {
            var n = body.NewNode(op, k, st, t, argCap: a.Length);
            if (a.Length > 0) n.A.AddRange(a);
            n.Block = blk; n.Id = body.NextId(); n.ILOffset = off; n.Inl = inl;
            return n;
        }
        FNode Field(FBlock blk, FieldDesc f, FNode o) => New(Opc.LdFld, Kinds.Of(f.FieldType), Kinds.StackOf(f.FieldType), f.FieldType, blk, o).WithX(f);
        FNode VarLd(FBlock blk, int s) => New(Opc.VarLd, VK.I32, StackType.Int32, i32, blk).WithI(s);
        FNode VarSt(FBlock blk, int s, FNode val) => New(Opc.VarSt, VK.Void, StackType.None, null, blk, val).WithI(s);
        FNode ConstI(FBlock blk, int c) => New(Opc.Const, VK.I32, StackType.Int32, i32, blk).WithI(c);
        FNode Cmp(FBlock blk, CmpOp op, FNode a, FNode b) { var n = New(Opc.Cmp, VK.I32, StackType.Int32, boolT, blk, a, b); n.Sub = (byte)op; return n; }

        // the initialisation: version and index
        {
            var ib = initSt.Block;
            var ver = Field(ib, fVer, list);
            var st1 = VarSt(ib, verSlot, ver);
            var zero = ConstI(ib, 0);
            var st2 = VarSt(ib, idxSlot, zero);
            // (the call that made the enumerator goes, and the store: the new nodes take the store's place)
            var code = ib.Code;
            int at = code.IndexOf(initSt);
            code.RemoveAt(at);
            if (g.Block == ib && code.IndexOf(g) is var gi and >= 0) { code.RemoveAt(gi); if (gi < at) at--; }
            else g.Block.Code.Remove(g);
            code.InsertRange(at, [ver, st1, zero, st2]);
        }
        // the loop's test, in new blocks
        var region = h.Region;
        FBlock NewBlock() { var nb = body.NewBlock(body.Blocks.Count, -1, region); body.Blocks.Add(nb); return nb; }
        var bThrow = NewBlock(); var bChk = NewBlock(); var bNext = NewBlock();
        // (the header keeps the IL start of the block that branched on MoveNext, but now branches on the version check: what the
        // constant propagation finds of the new branches is no fact for the next import's IL branch (ImportFacts.BranchTo). As a
        // fact, the version check's Top became NoWay on MoveNext's branch and the loop and all after it were pruned: f241)
        h.NoBranchFact = bThrow.NoBranchFact = bChk.NoBranchFact = bNext.NoBranchFact = true;
        h.Code.Clear();
        {
            var a1 = VarLd(h, verSlot); var a2 = Field(h, fVer, list); var ne = Cmp(h, CmpOp.Ne, a1, a2);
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
        FNode cur;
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
        var xp = xBlk.Preds; xp[xp.IndexOf(h)] = bChk;
        var tp = tBlk.Preds; tp[0] = bNext;
        // Current: the element
        var replaced = new bool[body.NodeCount];
        foreach (var (call, _) in currents) replaced[call.Ix] = true;
        foreach (var b in body.Blocks)
        {
            foreach (var n in b.Phis) Replace(n);
            foreach (var n in b.Code) Replace(n);
        }
        void Replace(FNode n)
        {
            var a = n.A;
            for (int k = 0; k < a.Count; k++) { int x = a.Ixs[k]; if (x >= 0 && replaced[x]) a[k] = cur; }
        }
        foreach (var (call, loc) in currents) { var code = call.Block.Code; code.Remove(call); code.Remove(loc); }
    }
}
