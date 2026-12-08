#nullable enable
using System;
using System.Collections.Generic;
using Il2Native.IL.Ir;

namespace Il2Native.IL.Opt;

/// <summary>
/// Section 5: a load repeated in straight-line code across stores that cannot touch it. `p.Y += p.Vy; p.Vy += g;`
/// reads p.Vy twice with a store to p.Y between: the engine reads it again (it does not know the store is elsewhere),
/// a compiler that knows the two places are different fields does not. Here the proof needs no knowledge of fields:
/// the second load is from the same address value plus the same constant as the first (a variable's read is the value
/// last stored to it in the block, so the variable not assigned between), and everything between that writes memory is
/// a store to that same address value plus a constant whose bytes do not overlap the load's. The same address, bytes
/// no store between wrote: the same value, and the second load is the first's node. What ends a value's use: a store
/// through any other address (another value may be the same object, or a place inside it), or to bytes that overlap;
/// a call; a copy, a fill, an atomic or vector store; the block's end (only straight-line code is looked at). A field
/// another thread writes between the two reads has no promised value there (a volatile field is read with other
/// operations, and is never one of these loads). IL2NATIVE_NO_SAME_BASE_LOADS=1: off. The churn scene's loop without
/// its store, tools/kernels/churn-raw.cs: 33.0 us a frame to 30.0 with p.Vy read once by hand.
/// Floats only once the stores of floats are .NET's NaN already (FloatStores before this): a float read back or read
/// again and then stored must be what memory held, not the value a machine's arithmetic made, which FloatStores would
/// then no longer know as just loaded.
/// </summary>
public static class SameBaseLoads
{
    public static readonly bool Off = Environment.GetEnvironmentVariable("IL2NATIVE_NO_SAME_BASE_LOADS") == "1";
    // A value stored and read back (`--p.Life > 0`: the store, then the place read for the test): the read is the
    // value that was stored, by the same proof (the same address value plus the same constant; every store between to
    // other bytes of that object). Only a store of the place's whole width, read with the load of the same type (a
    // narrower store keeps part of the value: left as it is). IL2NATIVE_NO_STORE_FORWARD=1: off.
    // IL2NATIVE_SAME_BASE_WITHOUT=overlap|other|calls|assigned: one of the pass's rules taken out (the bytes' overlap, a
    // store through another address, a call, the variable's assignment): f591 then prints something else. (The back
    // end's version had two more, value and address, for a variable assigned inside the stored value's own code and a
    // store whose address was no local: an address here is always a value of its own, and they have nothing to take out.)
    static readonly bool s_noForward = Environment.GetEnvironmentVariable("IL2NATIVE_NO_STORE_FORWARD") == "1";
    // (IL2NATIVE_SAME_BASE_LOADS_BREAK=<rule>, the break twin's name for the same, f591)
    static readonly string s_without = Environment.GetEnvironmentVariable("IL2NATIVE_SAME_BASE_WITHOUT") ?? Environment.GetEnvironmentVariable("IL2NATIVE_SAME_BASE_LOADS_BREAK") ?? "";

    /// <summary>The load that reads back what a store of the whole place wrote; None: none.</summary>
    static LOp LoadOf(LOp store) => store switch
    {
        LOp.I32Store => LOp.I32Load,
        LOp.I64Store => LOp.I64Load,
        LOp.F32Store => LOp.F32Load,
        LOp.F64Store => LOp.F64Load,
        _ => LOp.None,
    };

    static bool IsLoad(LOp op) => op is >= LOp.I32Load and <= LOp.I64Load32U;
    static bool IsStore(LOp op) => op is >= LOp.I32Store and <= LOp.I64Store32;
    static bool IsFloat(LOp op) => op is LOp.F32Load or LOp.F64Load or LOp.F32Store or LOp.F64Store;

    /// <summary>Returns whether the function changed. floats: the float stores are .NET's NaN already (see above).</summary>
    public static bool Run(LowFunction f, bool floats)
    {
        if (Off || f.Body is not { } body || f.ForwardTo != null) return false;
        var repl = new Dictionary<Node, Node>();
        var canon = new Dictionary<Node, Node>();
        Node Canon(Node n) => canon.TryGetValue(n, out var c) ? c : repl.TryGetValue(n, out c) ? Canon(c) : n;
        var holds = new Dictionary<long, Node>();
        // (the loads whose value is still what memory holds: by address, load and offset, the value)
        var avail = new Dictionary<(Node addr, LOp op, long off), Node>();
        var drop = new List<(Node, LOp, long)>();
        foreach (var b in body.Blocks)
        {
            holds.Clear();
            avail.Clear();
            foreach (var n in b.Code)
            {
                switch (n.Op)
                {
                    case Opc.VarLd:
                        if (holds.TryGetValue(n.I, out var h)) canon[n] = h; else holds[n.I] = n;
                        continue;
                    case Opc.VarSt:
                        // (IL2NATIVE_SAME_BASE_WITHOUT=assigned: a variable's reads after a store taken for the same value as before it)
                        if (s_without != "assigned" || !holds.ContainsKey(n.I)) holds[n.I] = Canon(n.A[0]);
                        continue;
                    case Opc.Call or Opc.CallI:
                        if (s_without != "calls") avail.Clear();
                        continue;
                    case Opc.Lo:
                        break;
                    default:
                        continue;
                }
                var op = n.L;
                if (IsLoad(op))
                {
                    if (n.Volatile || !floats && IsFloat(op)) continue;
                    var key = (Canon(n.A[0]), op, n.I);
                    if (avail.TryGetValue(key, out var first)) repl[n] = first;
                    else avail[key] = n;
                    continue;
                }
                if (IsStore(op))
                {
                    var addr = Canon(n.A[0]);
                    long lo = n.I, hi = lo + LOps.AccessSize(op);
                    drop.Clear();
                    foreach (var key in avail.Keys)
                        if (key.addr != addr && s_without != "other" || key.addr == addr && (s_without == "overlap" ? key.off == lo : key.off < hi && lo < key.off + LOps.AccessSize(key.op))) drop.Add(key);
                    foreach (var key in drop) avail.Remove(key);
                    // (what was stored is what the place holds now)
                    if (!s_noForward && !n.Volatile && LoadOf(op) is var back and not LOp.None && (floats || !IsFloat(op))) avail[(addr, back, lo)] = n.A[1];
                    continue;
                }
                // anything else that may write memory: nothing is known after it (a global is not memory)
                var e = LOps.Info(op).Effect;
                if (op != LOp.GlobalSet && (e & (LOpEffect.Writes | LOpEffect.Ordered)) != 0) avail.Clear();
            }
        }
        if (repl.Count == 0) return false;
        foreach (var b in body.Blocks) b.Code.RemoveAll(repl.ContainsKey);
        Graph.ReplaceUses(body, repl);
        return true;
    }
}
