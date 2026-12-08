#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using Il2Native.IL.Ir;

namespace Il2Native.IL.Opt;

/// <summary>
/// Section 5: a static field's reference read again on every turn of a loop. A loop that walks a list a static holds
/// (`for (...; i &lt; s_list.Count; ...) { var x = s_list[i]; ... s_list[w++] = x; }`) reads the static's slot for
/// every use, and checks it for null every time: the loop stores to memory and calls, so LoopLoads leaves it, and the
/// engine has no way to know the slot is not one of the stores'. The compiler knows which code stores a static (the
/// field writes of everything a function calls): where nothing the function runs can store it, the function is given
/// the slot (LowFunction.StableStatics), and here each outermost loop reads such a slot once, before the loop.
///
/// The read before the loop is of a slot in the statics' memory: it cannot fail, and it runs also when the loop's body
/// would not have read. What it reads is what every read in the loop would have read: no store of the field runs
/// between the loop's start and its end. The type's static initializer is the one store the summary leaves out (its own
/// stores of its type's statics): a read in the loop comes after the check that runs the initializer, and when that
/// check is not inside the loop it was made before the loop, or the code is the initializer's own; so the initializer
/// has run, or is running further up the stack, and stores nothing while the loop runs. A loop that refers to the type's
/// initialization flag at all (a check that stayed in it, an initializer inlined there) is left. The value holds no
/// count: the static holds its object for as long as the function runs. IL2NATIVE_NO_STATIC_LOADS=1 turns it off.
/// </summary>
public static class StaticLoads
{
    public static readonly bool Off = Environment.GetEnvironmentVariable("IL2NATIVE_NO_STATIC_LOADS") == "1";
    /// <summary>IL2NATIVE_STATIC_LOADS_BREAK=1 (the break twin, f990): every static's slot taken as stable, also one the loop
    /// stores.</summary>
    static readonly bool s_break = Environment.GetEnvironmentVariable("IL2NATIVE_STATIC_LOADS_BREAK") == "1";

    /// <summary>A read of a static's slot: a word loaded from the slot's address (a symbol, no offset).</summary>
    static bool IsRead(Node n, out object slot)
    {
        slot = null!;
        if (n is not { Op: Opc.Lo, L: LOp.I32Load, I: 0 } || n.A[0] is not { Op: Opc.Const, I: 0, X: { } x }) return false;
        slot = x;
        return true;
    }

    /// <summary>Returns whether the function changed.</summary>
    public static bool Run(LowFunction f)
    {
        var stable = f.StableStatics;
        if (s_break) stable ??= new(ReferenceEqualityComparer.Instance);
        if (Off || stable is not { Count: > 0 } && !s_break || f.Body == null) return false;
        var body = f.Body;
        var loops = Graph.Loops(body);
        bool changed = false;
        foreach (var loop in loops)
        {
            if (loop.Parent != null) continue;
            var reads = new Dictionary<object, List<Node>>(ReferenceEqualityComparer.Instance);
            var refers = new HashSet<object>(ReferenceEqualityComparer.Instance);
            foreach (var b in loop.Blocks)
                foreach (var n in b.Code)
                {
                    if (n.X != null) refers.Add(n.X);
                    if (IsRead(n, out var slot) && (stable!.ContainsKey(slot) || s_break)) { if (!reads.TryGetValue(slot, out var l)) reads[slot] = l = []; l.Add(n); }
                }
            Block? pre = null;
            foreach (var (slot, list) in reads)
            {
                if (stable!.GetValueOrDefault(slot) is { } flag && refers.Contains(flag)) continue;
                pre ??= Graph.Preheader(body, loop);
                if (pre == null) break;
                var first = list[0];
                var addr = new Node { Op = Opc.Const, Kind = VK.I32, X = slot, Id = body.NextId(), Pos = -1 };
                var ld = new Node { Op = Opc.Lo, L = LOp.I32Load, Kind = VK.I32, A = [addr], Sub = first.Sub, Id = body.NextId(), Pos = -1 };
                Graph.Append(pre, addr);
                Graph.Append(pre, ld);
                var repl = new Dictionary<Node, Node>();
                foreach (var n in list) { repl[n] = ld; n.Block.Code.Remove(n); }
                Graph.ReplaceUses(body, repl);
                changed = true;
            }
        }
        if (changed) Graph.RemoveDead(body);
        return changed;
    }
}
