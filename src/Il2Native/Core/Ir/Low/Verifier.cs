#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;

namespace Il2Native.IL.Ir;

/// <summary>The low stage's rules, checked between passes (a checked build, IL2NATIVE_VALIDATE=1, and the IR tests).
/// A body of the low stage:
/// - holds only the low operations: Const (a number, or a symbol: an address, a type id, a function's table index),
///   Arg, Phi, Select, Call, CallI, VarLd, VarSt, CatchVal and Lo, and the terminators Br, BrIf, Switch, Ret, Throw,
///   Rethrow and Unreachable;
/// - holds values only of the low kinds (i32, i64, f32, f64, v128, exn), each operand of the kind its operation reads;
/// - is in SSA form: every operand is a node of the body whose definition dominates the use (a phi's operand, the end of
///   the predecessor it comes from), and every variable is of a low kind;
/// - ends each block with exactly one terminator, whose successors are the block's (Br one, BrIf two, Switch its cases
///   and then its default, the others none), with the predecessor lists their mirror and a phi's operands one per
///   predecessor;
/// - has only try regions and their catches (the high stage's finally, fault and filter regions are lowered), each catch
///   naming the exception kind it takes (or none: all), its CatchVal nodes in its entry block.</summary>
public static class LowVerifier
{
    public static string? Check(LowFunction f, LowModule? m = null)
    {
        try { CheckOrThrow(f, m); return null; }
        catch (LowInvalidException e) { return $"{f.Name}: {e.Message}"; }
    }

    sealed class LowInvalidException(string message) : Exception(message);

    static void Fail(string what, FNode? n = null) =>
        throw new LowInvalidException(n is not { } x ? what : $"{what} (at {FBody.Format(x)} in {x.Block})");

    public static void CheckOrThrow(LowFunction f, LowModule? m = null)
    {
        var body = f.Body ?? throw new LowInvalidException("no body");
        if (body.Stage != Stage.Low) Fail("the body is not in the low stage");
        if (body.Function != f) Fail("the body's function is another");
        if (body.Blocks.Count == 0) Fail("no blocks");
        // (the sets are the thread's, cleared here and used again by its next function: one grown past the usual is let go)
        var inBody = Scratch(ref t_inBody, body.Blocks.Count); foreach (var b in body.Blocks) inBody.Add(b);
        var nodes = Scratch(ref t_nodes, body.ValueCount);
        foreach (var v in body.Vars) if (!LOps.IsLowKind(v.Kind) || v.Kind == VK.Void) Fail($"a variable of kind {v.Kind}");
        if (body.Args.Count != f.Sig.Params.Length) Fail($"{body.Args.Count} argument nodes for {f.Sig.Params.Length} parameters");
        for (int i = 0; i < body.Args.Count; i++)
            if (body.Args[i].Op != Opc.Arg || body.Args[i].I != i || body.Args[i].Kind != f.Sig.Params[i]) Fail($"argument {i} is not Arg {i} of kind {f.Sig.Params[i]}", body.Args[i]);
        foreach (var r in body.Regions)
        {
            if (r.Kind is not (RegionKind.Root or RegionKind.Try or RegionKind.Catch)) Fail($"a {r.Kind} region in the low stage");
            if (r.Kind == RegionKind.Catch && (r.Try.IsNull || !r.Try.Handlers.Contains(r))) Fail($"catch {r} is not a handler of its try");
            if (r.Kind == RegionKind.Try && r.Handlers.Count == 0) Fail($"try {r} has no handler");
            if (r.Kind != RegionKind.Root && !inBody.Contains(r.Entry)) Fail($"region {r}'s entry is not a block of the body");
        }
        // (the blocks in their region's list: each region's list read once, where a search of it per block was quadratic in
        // a large function's root region)
        var inRegion = Scratch(ref t_inRegion, body.Blocks.Count);
        var regionsRead = Scratch(ref t_regionsRead, body.Regions.Count);
        foreach (var b in body.Blocks)
            if (regionsRead.Add(b.Region))
                foreach (var x in b.Region.Blocks) if (x.Region == b.Region) inRegion.Add(x);
        foreach (var b in body.Blocks)
        {
            if (!inRegion.Contains(b)) Fail($"{b} is not in its region's blocks");
            foreach (var p in b.Phis) { nodes.Add(p); if (p.Block != b) Fail("a phi whose block is another", p); }
            foreach (var n in b.Code) { nodes.Add(n); if (n.Block != b) Fail("a node whose block is another", n); }
        }
        foreach (var a in body.Args) nodes.Add(a);

        // the graph
        Dictionary<FBlock, Dictionary<FBlock, int>>? manyPreds = null, manySuccs = null;
        foreach (var b in body.Blocks)
        {
            if (b.Code.Count == 0) Fail($"{b} is empty");
            for (int i = 0; i < b.Code.Count - 1; i++) if (b.Code[i].IsTerminator) Fail("a terminator before the end of its block", b.Code[i]);
            var t = b.Code[^1];
            if (!t.IsTerminator) Fail($"{b} does not end with a terminator", t);
            int want = t.Op switch { Opc.Br => 1, Opc.BrIf => 2, Opc.Switch => -1, Opc.Ret or Opc.Throw or Opc.Rethrow or Opc.Unreachable => 0, _ => -2 };
            if (want == -2) Fail($"{t.Op} is no terminator of the low stage", t);
            if (want >= 0 && b.Succs.Count != want) Fail($"{t.Op} with {b.Succs.Count} successors", t);
            if (want == -1 && b.Succs.Count < 1) Fail("a switch without a default", t);
            foreach (var s in b.Succs)
            {
                if (!inBody.Contains(s)) Fail($"{b}'s successor {s} is not in the body");
                // (a long list counted once, Times; a count of the list per edge was quadratic in a block many branch to, or one that
                // branches to many, f449's interpreter loop and its switch)
                if (Times(ref manyPreds, s, s.Preds, b) != Times(ref manySuccs, b, b.Succs, s)) Fail($"{s}'s predecessors do not mirror {b}'s successors");
            }
            foreach (var p in b.Preds) if (!inBody.Contains(p) || Times(ref manySuccs, p, p.Succs, b) == 0) Fail($"{b}'s predecessor {p} does not branch to it");
            foreach (var p in b.Phis)
            {
                if (p.Op != Opc.Phi) Fail("a phi list holds another operation", p);
                if (p.A.Count != b.Preds.Count) Fail($"a phi of {p.A.Count} operands in a block of {b.Preds.Count} predecessors", p);
            }
        }

        // the operations
        foreach (var b in body.Blocks)
            foreach (var n in b.PhisThenCode())
            {
                if (!LOps.IsLowKind(n.Kind)) Fail($"a value of kind {n.Kind}", n);
                foreach (var a in n.A) if (!nodes.Contains(a)) Fail($"operand {a} is not a node of the body", n);
                CheckOp(f, body, n, m);
            }

        // SSA: a definition dominates its uses
        var idom = body.LowDominance;
        var order = t_order ??= new Dictionary<FNode, int>();
        if (order.EnsureCapacity(0) is var ocap && (ocap > 1 << 14 || ocap > 1024 && ocap > 8 * body.ValueCount)) order = t_order = new Dictionary<FNode, int>(); else order.Clear();
        foreach (var b in body.Blocks) for (int i = 0; i < b.Code.Count; i++) order[b.Code[i]] = i;
        bool Dominates(FBlock a, FBlock x) => idom.Dominates(a, x);
        foreach (var b in body.Blocks)
        {
            if (!idom.ContainsKey(b)) continue; // (unreachable: no rule)
            foreach (var p in b.Phis)
                for (int i = 0; i < p.A.Count; i++)
                {
                    var d = p.A[i];
                    if (d.Op == Opc.Arg) continue;
                    var pred = b.Preds[i];
                    if (idom.ContainsKey(pred) && !Dominates(d.Block, pred)) Fail($"phi operand {d} does not dominate the end of {pred}", p);
                }
            foreach (var n in b.Code)
                foreach (var d in n.A)
                {
                    if (d.Op == Opc.Arg) continue;
                    if (d.Block == b) { if (!d.IsPhi && order[d] >= order[n]) Fail($"{d} is used before it is defined", n); }
                    else if (!Dominates(d.Block, b)) Fail($"{d} does not dominate its use", n);
                }
        }
    }

    static int Count(FList<FBlock> l, FBlock x) { int n = 0; foreach (var y in l) if (y == x) n++; return n; }

    /// <summary>How often x is in <paramref name="list"/> (b's predecessors or successors): a short list counted, a long one's counts made
    /// once per block (<paramref name="memo"/>).</summary>
    static int Times(ref Dictionary<FBlock, Dictionary<FBlock, int>>? memo, FBlock b, FList<FBlock> list, FBlock x)
    {
        if (list.Count <= 16) return Count(list, x);
        memo ??= new();
        if (!memo.TryGetValue(b, out var times))
        {
            times = new Dictionary<FBlock, int>(list.Count);
            foreach (var y in list) times[y] = times.GetValueOrDefault(y) + 1;
            memo[b] = times;
        }
        return times.GetValueOrDefault(x);
    }

    [ThreadStatic] static HashSet<FBlock>? t_inBody, t_inRegion;
    [ThreadStatic] static HashSet<FNode>? t_nodes;
    [ThreadStatic] static HashSet<FRegion>? t_regionsRead;
    [ThreadStatic] static Dictionary<FNode, int>? t_order;

    static HashSet<T> Scratch<T>(ref HashSet<T>? slot, int size)
    {
        var s = slot;
        // (a set grown by a large function is let go before a much smaller one: a clear costs its whole capacity)
        if (s == null || s.EnsureCapacity(0) is var cap && (cap > 1 << 14 || cap > 1024 && cap > 8 * size)) return slot = new HashSet<T>();
        s.Clear();
        return s;
    }

    static void Want(FNode n, int i, VK k)
    {
        if (n.A.Count <= i) Fail($"operand {i} missing (want {k})", n);
        if (n.A[i].Kind != k) Fail($"operand {i} is {n.A[i].Kind}, want {k}", n);
    }

    static void CheckOp(LowFunction f, FBody body, FNode n, LowModule? m)
    {
        switch (n.Op)
        {
            case Opc.Const:
                if (n.Kind is not (VK.I32 or VK.I64 or VK.F32 or VK.F64)) Fail($"a constant of kind {n.Kind}", n);
                if (n.X != null && (n.Kind != VK.I32 || n.X is not (IAddress or TypeIdRef or LowFunction))) Fail($"a constant's symbol {n.X}", n);
                if (n.A.Count != 0) Fail("a constant with operands", n);
                return;
            case Opc.Arg:
                if (n.I < 0 || n.I >= body.Args.Count || body.Args[(int)n.I] != n) Fail("an argument node that is not the body's", n);
                return;
            case Opc.Phi:
                foreach (var a in n.A) if (a.Kind != n.Kind) Fail($"a phi of {n.Kind} with an operand of {a.Kind}", n);
                return;
            case Opc.Select:
                if (n.A.Count != 3) Fail("a select of other than 3 operands", n);
                Want(n, 0, n.Kind); Want(n, 1, n.Kind); Want(n, 2, VK.I32);
                return;
            case Opc.VarLd:
                if (n.I < 0 || n.I >= body.Vars.Count) Fail("a variable out of range", n);
                if (body.Vars[(int)n.I].Kind != n.Kind) Fail($"a load of variable {n.I} of {body.Vars[(int)n.I].Kind} as {n.Kind}", n);
                return;
            case Opc.VarSt:
                if (n.I < 0 || n.I >= body.Vars.Count) Fail("a variable out of range", n);
                if (n.Kind != VK.Void || n.A.Count != 1) Fail("a store of a variable is a value", n);
                Want(n, 0, body.Vars[(int)n.I].Kind);
                return;
            case Opc.CatchVal:
            {
                var r = n.Block.Region;
                if (r.Kind != RegionKind.Catch || r.Entry != n.Block) Fail("a caught value outside a catch's entry", n);
                if (n.I == -1) { if (!r.CatchRef || n.Kind != VK.Exn) Fail("an exception handle of a catch that takes none", n); }
                else if (r.Tag == null || n.I < 0 || n.I >= r.Tag.Sig.Params.Length || r.Tag.Sig.Params[n.I] != n.Kind) Fail($"caught value {n.I} is not of its exception kind", n);
                return;
            }
            case Opc.Call:
            {
                if (n.X is not LowFunction g) { Fail("a call without its function", n); return; }
                if (n.A.Count != g.Sig.Params.Length) Fail($"a call of {g} with {n.A.Count} arguments for {g.Sig.Params.Length}", n);
                for (int i = 0; i < g.Sig.Params.Length; i++) Want(n, i, g.Sig.Params[i]);
                if (g.Sig.Results.Length > 1) Fail($"a call of {g}, which makes {g.Sig.Results.Length} values", n);
                if (n.Kind != g.Sig.Result) Fail($"a call of {g} as {n.Kind}, which makes {g.Sig.Result}", n);
                return;
            }
            case Opc.CallI:
            {
                if (n.X is not LowSig s) { Fail("an indirect call without its signature", n); return; }
                if (n.A.Count != s.Params.Length + 1) Fail("an indirect call's operands are its arguments and the table index", n);
                for (int i = 0; i < s.Params.Length; i++) Want(n, i, s.Params[i]);
                Want(n, s.Params.Length, VK.I32);
                if (n.Kind != s.Result) Fail($"an indirect call as {n.Kind} of a signature that makes {s.Result}", n);
                return;
            }
            case Opc.Lo:
            {
                var info = LOps.Info(n.L);
                if (n.L == LOp.None) Fail("a low operation without its operation", n);
                if (n.L is LOp.GlobalGet or LOp.GlobalSet)
                {
                    if (n.X is not LowGlobal g) { Fail("a global's access without its global", n); return; }
                    if (m != null && !m.Globals.Contains(g)) Fail($"global {g} is not the module's", n);
                    if (n.L == LOp.GlobalGet) { if (n.Kind != g.Kind || n.A.Count != 0) Fail($"a read of {g} ({g.Kind}) as {n.Kind}", n); }
                    else { if (!g.Mutable) Fail($"a write of constant global {g}", n); if (n.Kind != VK.Void || n.A.Count != 1) Fail("a global's write is a value", n); Want(n, 0, g.Kind); }
                    return;
                }
                if (n.L is LOp.MemoryInit or LOp.DataDrop && n.X is not LowData) Fail("a segment's operation without its segment", n);
                if (n.A.Count != info.Operands.Length) Fail($"{n.L} with {n.A.Count} operands for {info.Operands.Length}", n);
                for (int i = 0; i < info.Operands.Length; i++) Want(n, i, info.Operands[i]);
                if (n.Kind != info.Result) Fail($"{n.L} as {n.Kind}, which makes {info.Result}", n);
                if (LOps.HasOffset(n.L) && (n.I < 0 || n.I > uint.MaxValue)) Fail("an access's offset out of range", n);
                return;
            }
            case Opc.Br: case Opc.Unreachable:
                if (n.A.Count != 0) Fail($"{n.Op} with operands", n);
                return;
            case Opc.BrIf: case Opc.Switch:
                if (n.A.Count != 1) Fail($"{n.Op} of other than one operand", n);
                Want(n, 0, VK.I32);
                return;
            case Opc.Ret:
                if (n.A.Count != f.Sig.Results.Length) Fail($"a return of {n.A.Count} values from a function of {f.Sig.Results.Length}", n);
                for (int i = 0; i < f.Sig.Results.Length; i++) Want(n, i, f.Sig.Results[i]);
                return;
            case Opc.Throw:
            {
                if (n.X is not LowTag t) { Fail("a throw without its exception kind", n); return; }
                if (n.A.Count != t.Sig.Params.Length) Fail($"a throw of {t} with {n.A.Count} values", n);
                for (int i = 0; i < t.Sig.Params.Length; i++) Want(n, i, t.Sig.Params[i]);
                return;
            }
            case Opc.Rethrow:
                if (n.A.Count != 1) Fail("a rethrow without the exception's handle", n);
                Want(n, 0, VK.Exn);
                return;
            default:
                Fail($"{n.Op} is not an operation of the low stage", n);
                return;
        }
    }

    /// <summary>Immediate dominators of the blocks reachable from the entry (Cooper, Harvey and Kennedy's iteration); the
    /// entry is its own. A catch's entry is reached from every block that leads into a block of its try (an exception may
    /// leave any of them before its first node), so nothing a try defines dominates its handlers or what they reach.</summary>
    public static Dominance Dominators(FBody body) => body.LowDominance;

    /// <summary>The same by dictionaries, for a body whose blocks the arrays cannot number (a successor or a handler's entry
    /// outside the body's list).</summary>
    internal static Dictionary<FBlock, FBlock> DominatorsByDictionaries(FBody body)
    {
        var entry = body.Blocks[0];
        var rpo = new List<FBlock>();
        var seen = new HashSet<FBlock>();
        var preds = new Dictionary<FBlock, List<FBlock>>();
        // (an exception may leave a block of a try before any of its code has run: the handlers' entries are reached
        // from the end of every block that leads into a block of the try, and from the entry when it is in one)
        IEnumerable<FBlock> Succs(FBlock b)
        {
            foreach (var s in b.Succs)
            {
                yield return s;
                for (var r = s.Region; !r.IsNull; r = r.Parent)
                    if (r.Kind == RegionKind.Try) foreach (var h in r.Handlers) yield return h.Entry;
            }
            if (b == entry)
                for (var r = b.Region; !r.IsNull; r = r.Parent)
                    if (r.Kind == RegionKind.Try) foreach (var h in r.Handlers) yield return h.Entry;
        }
        var stack = new Stack<(FBlock b, IEnumerator<FBlock> it)>();
        seen.Add(entry); stack.Push((entry, Succs(entry).GetEnumerator()));
        var post = new List<FBlock>();
        while (stack.Count > 0)
        {
            var (b, it) = stack.Peek();
            if (it.MoveNext())
            {
                var s = it.Current;
                if (!preds.TryGetValue(s, out var pl)) preds[s] = pl = [];
                pl.Add(b);
                if (seen.Add(s)) stack.Push((s, Succs(s).GetEnumerator()));
            }
            else { stack.Pop(); post.Add(b); }
        }
        for (int i = post.Count - 1; i >= 0; i--) rpo.Add(post[i]);
        var index = new Dictionary<FBlock, int>();
        for (int i = 0; i < rpo.Count; i++) index[rpo[i]] = i;
        var idom = new Dictionary<FBlock, FBlock> { [entry] = entry };
        bool changed = true;
        while (changed)
        {
            changed = false;
            for (int i = 1; i < rpo.Count; i++)
            {
                var b = rpo[i];
                FBlock? nd = null;
                foreach (var p in preds.GetValueOrDefault(b) ?? [])
                {
                    if (!idom.ContainsKey(p)) continue;
                    if (nd == null) { nd = p; continue; }
                    var x = p; var y = nd.Value;
                    while (x != y)
                    {
                        while (index[x] > index[y]) x = idom[x];
                        while (index[y] > index[x]) y = idom[y];
                    }
                    nd = x;
                }
                if (nd != null && (!idom.TryGetValue(b, out var old) || old != nd)) { idom[b] = nd.Value; changed = true; }
            }
        }
        return idom;
    }
}
