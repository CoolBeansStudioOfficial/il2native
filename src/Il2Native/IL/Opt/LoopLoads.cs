#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using Il2Native.IL.Ir;

namespace Il2Native.IL.Opt;

/// <summary>
/// Section 5: loads a loop repeats. In an innermost loop that writes nothing to memory (no store, no call but to a
/// helper that throws or the null check), memory is the same at every load, so
///  - a load from an address the loop has already loaded from, at a load that comes before it on every path, is the
///    value it got then (`bodies[j]` read for two of its fields);
///  - a load from `p + constant`, p a reference the loop does not assign, is the same in every turn: it is done once,
///    before the loop (a field of an object the loop works on, an array's length in the condition).
/// The load before the loop runs even when the loop's body would not: it cannot fail, since p is a reference (the loop
/// itself checks it for null, and C# has every variable assigned before the loop that reads it), so it is null or an
/// object, and a small offset from either is inside the memory.
/// Nothing a program can observe changes: no exception moves, and a field another thread writes meanwhile has no
/// promised value in a loop that does not synchronize (volatile fields are read with atomic operations).
/// An address is a value: an SSA node defined before the loop, or a variable the loop does not store (read again before
/// the loop), through the null check that hands its operand on (rt.nonnull). IL2NATIVE_NO_LOOP_LOADS=1 turns it off.
/// </summary>
public static class LoopLoads
{
    public static readonly bool Off = Environment.GetEnvironmentVariable("IL2NATIVE_NO_LOOP_LOADS") == "1";
    /// <summary>IL2NATIVE_LOOP_LOADS_BREAK=1 (the break twin, f991): a loop's stores to memory are not looked at.</summary>
    static readonly bool s_break = Environment.GetEnvironmentVariable("IL2NATIVE_LOOP_LOADS_BREAK") == "1";

    static bool Throws(LowFunction g) => g.Name.Contains("ThrowHelpers.", StringComparison.Ordinal);
    static bool IsNonNull(Node n) => n.Op == Opc.Call && n.X is LowFunction { Name: "rt.nonnull" } && n.A.Length == 1;
    static bool IsPlainLoad(Node n) => n.Op == Opc.Lo && n.L is >= LOp.I32Load and <= LOp.I64Load32U;

    /// <summary>An innermost loop, all of one region, that writes nothing to memory and calls nothing but helpers that
    /// throw and the null check.</summary>
    static bool Clean(Graph.Loop loop, List<Graph.Loop> loops)
    {
        foreach (var other in loops) if (other.Parent == loop) return false;
        var region = loop.Header.Region;
        foreach (var b in loop.Blocks)
        {
            if (b.Region != region) return false;
            foreach (var n in b.Code)
            {
                switch (n.Op)
                {
                    case Opc.CallI or Opc.Throw or Opc.Rethrow: return false;
                    case Opc.Call when n.X is LowFunction g && (Throws(g) || IsNonNull(n)): continue;
                    case Opc.Call: return false;
                    case Opc.Lo:
                        if (!s_break && LOps.Info(n.L).Effect.HasFlag(LOpEffect.Writes) || LOps.Info(n.L).Effect.HasFlag(LOpEffect.Ordered)) return false;
                        continue;
                }
            }
        }
        return true;
    }

    /// <summary>Returns whether the function changed.</summary>
    public static bool Run(LowFunction f)
    {
        if (Off || f.Body == null) return false;
        var body = f.Body;
        var idom = Graph.Dominators(body);
        var loops = Graph.Loops(body, idom);
        if (loops.Count == 0) return false;
        bool changed = false;
        foreach (var loop in loops)
        {
            if (!Clean(loop, loops)) continue;
            var stored = new HashSet<long>();
            foreach (var b in loop.Blocks) foreach (var n in b.Code) if (n.Op == Opc.VarSt) stored.Add(n.I);
            // (an address's base: the operand the null check hands on, a variable the loop does not store, or a node
            // defined before the loop; null when it is made in the loop)
            object? Base(Node a)
            {
                while (IsNonNull(a)) a = a.A[0];
                if (a.Op == Opc.VarLd) return stored.Contains(a.I) ? null : (object)a.I;
                return a.Op == Opc.Arg || !loop.Blocks.Contains(a.Block) ? a : null;
            }
            // what shows a base is a reference: its null check in the loop, or its test against zero there
            var isRef = new HashSet<object>();
            foreach (var b in loop.Blocks)
                foreach (var n in b.Code)
                    if (IsNonNull(n) || n is { Op: Opc.Lo, L: LOp.I32Eqz } && b.Term is { Op: Opc.BrIf } t && t.A[0] == n)
                        if (Base(n.A[0]) is { } r) isRef.Add(r);
            // the loads: of a base plus a constant (Node.I, and an addition of a constant)
            var hoisted = new Dictionary<(LOp, long, object), Node>();
            var seen = new List<(Node load, (LOp, long, object) key)>();
            var repl = new Dictionary<Node, Node>();
            Block? pre = null;
            foreach (var b in loop.Blocks.OrderBy(b => b.Id))
                foreach (var n in b.Code)
                {
                    if (!IsPlainLoad(n)) continue;
                    var a = n.A[0];
                    long off = n.I;
                    if (a is { Op: Opc.Lo, L: LOp.I32Add } && a.A[1] is { Op: Opc.Const, X: null } c) { off += c.I; a = a.A[0]; }
                    var bas = Base(a);
                    var key = bas != null ? (n.L, off, bas) : (n.L, n.I, (object)n.A[0]);
                    if (bas != null && isRef.Contains(bas) && off >= 0 && off < 32768)
                    {
                        if (!hoisted.TryGetValue(key, out var h))
                        {
                            pre ??= Graph.Preheader(body, loop);
                            if (pre == null) goto Reuse;
                            Node p;
                            if (bas is long v) { p = new Node { Op = Opc.VarLd, Kind = VK.I32, I = v, Id = body.NextId(), Pos = n.Pos, Scope = n.Scope }; Graph.Append(pre, p); }
                            else p = (Node)bas;
                            h = new Node { Op = Opc.Lo, L = n.L, Kind = n.Kind, A = [p], I = off, Sub = n.Sub, Id = body.NextId(), Pos = n.Pos, Scope = n.Scope };
                            Graph.Append(pre, h);
                            hoisted[key] = h;
                        }
                        repl[n] = h;
                        continue;
                    }
                Reuse:
                    // (the same load before it on every path, in the loop)
                    foreach (var (first, k) in seen)
                        if (k.Equals(key) && Graph.NodeDominates(idom, first, n)) { repl[n] = first; break; }
                    if (!repl.ContainsKey(n)) seen.Add((n, key));
                }
            if (repl.Count == 0) continue;
            foreach (var b in loop.Blocks) b.Code.RemoveAll(repl.ContainsKey);
            Graph.ReplaceUses(body, repl);
            changed = true;
            // (a block was added: the dominators and loops of the rest are the same but for it)
            if (pre != null && !idom.ContainsKey(pre)) idom = Graph.Dominators(body);
        }
        if (changed) Graph.RemoveDead(body);
        return changed;
    }
}
