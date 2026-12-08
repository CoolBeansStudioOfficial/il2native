#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using Il2Native.IL.Ir;

namespace Il2Native.IL.Opt;

/// <summary>
/// Section 5: the check that a type's static initialization has run (`flag != -1 ? call "static init T"`, the shape
/// lowering writes, Lower/Statics.cs: a load of the flag, `!= -1`, a branch to a block that only calls the
/// initializer), where the code has already made it. A type that is initialized stays so, and a check that returns
/// leaves it initialized (or being initialized by this very thread, which every later check passes as well; a failed
/// initialization throws at every check), so a check that follows another of the same type on every path does
/// nothing and goes. The facts flow forward over the blocks (a call of the initializer, and the branch's edge that
/// found the flag set, make the type known) and hold where they hold on every path into a block (the intersection
/// over its predecessors, to a fixed point); a handler's entry starts with none, as the exception may have left its
/// try before the check.
///
/// A loop's first check moves before the loop when nothing but the loop's own condition is evaluated before it: the
/// loop's header computes the condition from what only reads (variables, constants, loads, arithmetic that cannot
/// trap) and leaves the loop on it, and the block it goes to otherwise (entered from the header alone) holds the check
/// after code that only computes values into the function's variables; the check is then made before the loop under
/// a copy of the condition, so it runs exactly when the loop's first turn would have run it, and before the same
/// effects (there are none in between: nothing outside the function can tell the order of the variables' values and
/// the initialization). A header that is itself the check, after such code, gives it to the loop's preheader as it
/// is. Inside the loop it was then one that follows another, and goes: the loop calls nothing for it, and the passes
/// that need a loop without calls (LoopLoads) see one. IL2NATIVE_NO_INIT_CHECKS=1 turns it off.
/// </summary>
public static class InitChecks
{
    public static readonly bool Off = Environment.GetEnvironmentVariable("IL2NATIVE_NO_INIT_CHECKS") == "1";
    /// <summary>IL2NATIVE_INIT_CHECKS_BREAK=1 (the break twin, f992): a type checked on some path into a block taken as
    /// initialized there (the union over the predecessors, not the intersection).</summary>
    static readonly bool s_break = Environment.GetEnvironmentVariable("IL2NATIVE_INIT_CHECKS_BREAK") == "1";

    static bool IsInit(LowFunction g) => g.Name.StartsWith("static init ", StringComparison.Ordinal);

    /// <summary>The check that ends block b, if it is one: its initializer, the flag's load, the block that calls the
    /// initializer and the block both ways meet in.</summary>
    static LowFunction? CheckAt(Block b, out Node load, out Block call, out Block join)
    {
        load = null!; call = null!; join = null!;
        if (b.Term is not { Op: Opc.BrIf } t || b.Succs.Count != 2 || b.Succs[0] == b.Succs[1]) return null;
        if (t.A[0] is not { Op: Opc.Lo, L: LOp.I32Ne } ne) return null;
        var (l, k) = (ne.A[0], ne.A[1]);
        if (l.Op == Opc.Const) (l, k) = (k, l);
        if (k is not { Op: Opc.Const, X: null, I: -1, Kind: VK.I32 } || l is not { Op: Opc.Lo, L: LOp.I32Load, I: 0 } || l.A[0] is not { Op: Opc.Const, X: not null }) return null;
        var c = b.Succs[0];
        if (c.Preds.Count != 1 || c.Code.Count != 2 || c.Code[0] is not { Op: Opc.Call, X: LowFunction g } || !IsInit(g) || c.Code[1].Op != Opc.Br || c.Succs.Count != 1) return null;
        var j = c.Succs[0];
        // (the way past the call: straight to the join, or through an empty block of its own)
        var other = b.Succs[1];
        if (other != j && !(other.Code.Count == 1 && other.Code[0].Op == Opc.Br && other.Succs.Count == 1 && other.Succs[0] == j && other.Preds.Count == 1)) return null;
        load = l; call = c; join = j;
        return g;
    }

    /// <summary>Returns whether the function changed.</summary>
    public static bool Run(LowFunction f)
    {
        if (Off || f.Body is not { } body || f.ForwardTo != null) return false;
        bool any = false;
        foreach (var n in body.Nodes()) if (n.Op == Opc.Call && n.X is LowFunction g && IsInit(g)) { any = true; break; }
        if (!any) return false;
        bool changed = false;
        // (a check moved before an inner loop may be the first of the loop around it: again, a few times)
        for (int round = 0; round < 4 && Hoist(body); round++) changed = true;
        if (changed) Graph.Simplify(body);
        return Dedupe(body) | changed;
    }

    static bool Pure(Node n) => n.Op switch
    {
        Opc.Const or Opc.VarLd => true,
        Opc.Lo => n.L is LOp.I32Add or LOp.I32Sub or LOp.I32Mul or LOp.I32And or LOp.I32LtS or LOp.I32LtU or LOp.I32GtS or LOp.I32GtU
            or LOp.I32LeS or LOp.I32LeU or LOp.I32GeS or LOp.I32GeU or LOp.I32Eq or LOp.I32Ne or LOp.I32Eqz or LOp.I32Load
            or LOp.I64ExtendI32S or LOp.I32WrapI64,
        _ => false,
    };

    /// <summary>A node with no effect outside the function's own values, that cannot fail or branch.</summary>
    static bool Quiet(Node n)
    {
        if (Pure(n) || n.Op == Opc.VarSt) return true;
        if (n.Op != Opc.Lo) return false;
        if (n.L is LOp.I32Or or LOp.I32Xor or LOp.I32Shl or LOp.I32ShrS or LOp.I32ShrU) return true;
        // (a division by a constant that is neither 0 nor -1 cannot trap)
        if (n.L is LOp.I32DivU or LOp.I32RemU or LOp.I32DivS or LOp.I32RemS) return n.A[1] is { Op: Opc.Const, X: null } d && (int)d.I != 0 && (int)d.I != -1;
        return false;
    }

    static bool AllQuiet(Block b) { for (int i = 0; i < b.Code.Count - 1; i++) if (!Quiet(b.Code[i])) return false; return true; }

    static bool Hoist(Body body)
    {
        var loops = Graph.Loops(body);
        bool changed = false;
        var touched = new HashSet<Graph.Loop>();
        var gone = new List<(Node, Node)>();
        // (innermost first; a loop around one whose check moved this round waits for the next: its blocks changed)
        for (int li = loops.Count - 1; li >= 0; li--)
        {
            var loop = loops[li];
            if (touched.Contains(loop)) continue;
            var h = loop.Header;
            if (h.Phis.Count > 0) continue;
            Block check;
            int exit = -1;
            if (CheckAt(h, out _, out _, out _) != null) check = h;
            else
            {
                // the header: the condition, and the loop's exit on it
                if (h.Term is not { Op: Opc.BrIf } || h.Succs.Count != 2) continue;
                bool in0 = loop.Blocks.Contains(h.Succs[0]), in1 = loop.Blocks.Contains(h.Succs[1]);
                if (in0 == in1) continue;
                exit = in0 ? 1 : 0;
                check = h.Succs[1 - exit];
                if (check == h || check.Preds.Count != 1 || check.Region != h.Region || CheckAt(check, out _, out _, out _) == null) continue;
                bool pure = true;
                for (int i = 0; i < h.Code.Count - 1 && pure; i++) pure = Pure(h.Code[i]) || h.Code[i].Op == Opc.VarSt;
                if (!pure) continue;
            }
            if (!AllQuiet(check)) continue;
            var g = CheckAt(check, out var load, out var call, out var join)!;
            var pre = Graph.Preheader(body, loop);
            if (pre == null || pre.Region != h.Region) continue;
            // the preheader falls into a block of its own that goes on into the loop: both ways of the copy meet there
            var into = Graph.SplitAfter(body, pre, pre.Code.Count - 2);
            Block at = pre;
            if (exit >= 0)
            {
                var cond = Copy(body, h, h.Term!.A[0], pre);
                at = Graph.NewBlock(body, h.Region);
                at.Code.Add(new Node { Op = Opc.Br, Kind = VK.Void, Block = at, Id = body.NextId() });
                var t = h.Term!;
                Graph.SetTerminator(pre, new Node { Op = Opc.BrIf, Kind = VK.Void, A = [cond], Id = body.NextId(), Pos = t.Pos, Scope = t.Scope }, exit == 0 ? [into, at] : [at, into]);
            }
            // the check, before the loop
            var flag = new Node { Op = Opc.Const, Kind = VK.I32, I = load.A[0].I, X = load.A[0].X, Id = body.NextId(), Pos = load.Pos, Scope = load.Scope };
            var ld = new Node { Op = Opc.Lo, L = LOp.I32Load, Kind = VK.I32, Sub = load.Sub, A = [flag], Id = body.NextId(), Pos = load.Pos, Scope = load.Scope };
            var m1 = new Node { Op = Opc.Const, Kind = VK.I32, I = -1, Id = body.NextId(), Pos = load.Pos, Scope = load.Scope };
            var ne = new Node { Op = Opc.Lo, L = LOp.I32Ne, Kind = VK.I32, A = [ld, m1], Id = body.NextId(), Pos = load.Pos, Scope = load.Scope };
            foreach (var n in new[] { flag, ld, m1, ne }) Graph.Append(at, n);
            var oldCall = call.Code[0];
            var calls = Graph.NewBlock(body, h.Region);
            calls.Code.Add(new Node { Op = Opc.Call, Kind = VK.Void, X = g, Block = calls, Id = body.NextId(), Pos = oldCall.Pos, Scope = oldCall.Scope });
            calls.Code.Add(new Node { Op = Opc.Br, Kind = VK.Void, Block = calls, Id = body.NextId(), Pos = oldCall.Pos, Scope = oldCall.Scope });
            Graph.Link(calls, into);
            var ct = check.Term!;
            Graph.SetTerminator(at, new Node { Op = Opc.BrIf, Kind = VK.Void, A = [ne], Id = body.NextId(), Pos = ct.Pos, Scope = ct.Scope }, calls, into);
            // the loop itself, without the check
            gone.Add(Drop(body, check));
            touched.Add(loop);
            for (var p = loop.Parent; p != null; p = p.Parent) touched.Add(p);
            changed = true;
        }
        Unused(body, gone);
        return changed;
    }

    /// <summary>The check that ends the block taken out: the block goes on past it. Returns the compare and the flag's
    /// load, for Unused.</summary>
    static (Node ne, Node load) Drop(Body body, Block b)
    {
        var t = b.Term!;
        var ne = t.A[0];
        var load = ne.A[0].Op == Opc.Lo ? ne.A[0] : ne.A[1];
        Graph.SetTerminator(b, new Node { Op = Opc.Br, Kind = VK.Void, Id = body.NextId(), Pos = t.Pos, Scope = t.Scope }, b.Succs[1]);
        return (ne, load);
    }

    /// <summary>The compares and loads of checks taken out that nothing else uses taken out too (the flag's load reads
    /// only, but RemoveDead keeps a load: it may trap).</summary>
    static void Unused(Body body, List<(Node ne, Node load)> gone)
    {
        var uses = Graph.Uses(body);
        foreach (var (ne, load) in gone)
        {
            if (uses.GetValueOrDefault(ne) != 0 || uses.GetValueOrDefault(load) != 1 || !ne.Block.Code.Remove(ne)) continue;
            uses[load] = 0;
            load.Block.Code.Remove(load);
        }
    }

    /// <summary>A copy of the header's condition at the end of block at: its nodes in the header copied (a variable's
    /// read after the header stored it is the value stored), the others its own.</summary>
    static Node Copy(Body body, Block h, Node cond, Block at)
    {
        var copies = new Dictionary<Node, Node>();
        Node Of(Node n)
        {
            if (n.Block != h) return n;
            if (copies.TryGetValue(n, out var c)) return c;
            if (n.Op == Opc.VarLd)
            {
                int i = h.Code.IndexOf(n);
                for (int k = i - 1; k >= 0; k--) if (h.Code[k] is { Op: Opc.VarSt } s && s.I == n.I) return copies[n] = Of(s.A[0]);
            }
            var args = n.A.Select(Of).ToArray();
            c = new Node { Op = n.Op, Kind = n.Kind, L = n.L, X = n.X, I = n.I, D = n.D, Sub = n.Sub, Small = n.Small, Unsigned = n.Unsigned, A = args, Id = body.NextId(), Pos = n.Pos, Scope = n.Scope };
            Graph.Append(at, c);
            return copies[n] = c;
        }
        return Of(cond);
    }

    static bool Dedupe(Body body)
    {
        var order = NullChecks.ReversePostOrder(body);
        var outs = new Dictionary<Block, HashSet<LowFunction>>();
        HashSet<LowFunction> In(Block b)
        {
            if (b == body.Blocks[0] || b.Preds.Count == 0 || b.Region.IsHandler && b.Region.Entry == b) return [];
            HashSet<LowFunction>? r = null;
            foreach (var p in b.Preds)
            {
                if (!outs.TryGetValue(p, out var po)) continue;
                var e = new HashSet<LowFunction>(po);
                // (the edge on which the flag was found set)
                if (CheckAt(p, out _, out _, out _) is { } g && p.Succs[1] == b) e.Add(g);
                if (r == null) r = e; else if (s_break) r.UnionWith(e); else r.IntersectWith(e);
            }
            return r ?? [];
        }
        HashSet<LowFunction> Transfer(Block b, HashSet<LowFunction> known)
        {
            foreach (var n in b.Code) if (n.Op == Opc.Call && n.X is LowFunction g && IsInit(g)) known.Add(g);
            return known;
        }
        for (bool changed = true; changed;)
        {
            changed = false;
            foreach (var b in order)
            {
                var o = Transfer(b, In(b));
                if (!outs.TryGetValue(b, out var old) || !old.SetEquals(o)) { outs[b] = o; changed = true; }
            }
        }
        var drop = new List<Block>();
        foreach (var b in order)
            if (CheckAt(b, out _, out _, out _) is { } g && Transfer(b, In(b)).Contains(g)) drop.Add(b);
        if (drop.Count == 0) return false;
        Unused(body, [.. drop.Select(b => Drop(body, b))]);
        Graph.Simplify(body);
        return true;
    }
}
