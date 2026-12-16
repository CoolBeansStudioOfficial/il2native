#nullable enable
using System;
using System.Collections.Generic;
using System.Threading;

namespace Il2Native.IL.Ir;

/// <summary>What a low body holds, read in one walk and kept on the body's version (FBody.LowCensus, ME-S2c): the body's scan (whether
/// it throws, whom it calls, the functions it names otherwise: Graph.Scan's and MarkDead's rule), which operations it has, and the
/// facts the low passes start from (a pass that would find nothing to do reads that here instead of walking the body). Any edit of
/// the body moves its version, so a census is never read for a body it was not made of. Read only once made; the parts made later
/// (Lazy) are made from the same version and are the same whichever thread makes them first.</summary>
public sealed class LowCensus
{
    /// <summary>The body throws, rethrows or calls indirectly (Graph.Scan's rule, not counting the function's being an import).</summary>
    public readonly bool Throws;
    public readonly LowFunction[] Calls;
    public readonly LowFunction[]? Others;
    readonly ulong[] _ops = new ulong[2];
    readonly ulong[] _lops;
    /// <summary>A block of the list ends in a return.</summary>
    public readonly bool HasRet;
    /// <summary>ConstBranches' start (its Foldable): a store of a constant to a variable that is not a parameter and is read, stored only
    /// constants; a select or an operation on constants; a branch or switch on a constant; a variable out of the body's range.</summary>
    public readonly bool Foldable;
    /// <summary>A memory copy or fill (SmallBlocks' start).</summary>
    public readonly bool Copies;
    /// <summary>A store of a constant (no symbol) to a variable that is not a parameter (Graph.ConstLocals' start).</summary>
    public readonly bool ConstStore;
    /// <summary>A two-way branch or a switch on a constant with no symbol (Graph.FoldConstBranches' start).</summary>
    public readonly bool ConstBranch;
    /// <summary>A select on a constant, or an operation all of whose operands are constants (CountConstants' fold).</summary>
    public readonly bool ConstOperands;
    /// <summary>A direct call of one operand that is a constant address never counted (an immortal symbol's, or null): CountConstants' start.</summary>
    public readonly bool UncountedCall;
    /// <summary>The plain loads and stores (I32Load to I64Load32U, I32Store to I64Store32): SameBaseLoads' start.</summary>
    public readonly int Loads, Stores;
    /// <summary>A store of a float whose value is neither a constant nor a float just loaded (FloatStores' start).</summary>
    public readonly bool FloatStore;
    /// <summary>A direct call that names no function.</summary>
    public readonly bool OpaqueCall;
    /// <summary>A read or write of the stack pointer's global.</summary>
    public readonly bool StackPointer;
    /// <summary>An atomic operation (I32AtomicLoad to AtomicFence).</summary>
    public readonly bool Atomic;
    /// <summary>Inliner.Size: the code's nodes, as a back end writes them.</summary>
    public readonly int InlineSize;

    /// <summary>Parts a pass makes when first asked for, from this version (the inliner's measures of a callee, the calls in loops).</summary>
    public object? Written, ReadUnwritten, LoopCalls, ShareKey;
    public volatile bool ReadUnwrittenMade, LoopCallsMade;

    public bool Has(Opc op) => (_ops[(int)op >> 6] & (1UL << ((int)op & 63))) != 0;
    public bool HasL(LOp op) => (int)op >> 6 < _lops.Length && (_lops[(int)op >> 6] & (1UL << ((int)op & 63))) != 0;
    /// <summary>A direct or indirect call.</summary>
    public bool AnyCall => Has(Opc.Call) || Has(Opc.CallI);

    static readonly LowFunction[] s_none = [];
    static readonly int s_lopWords = MaxLOp() / 64 + 1;
    static int MaxLOp() { int m = 0; foreach (var l in Enum.GetValues<LOp>()) m = Math.Max(m, (int)l); return m; }
    [ThreadStatic] static List<LowFunction>? t_calls;
    [ThreadStatic] static byte[]? t_vars;

    /// <summary>The census of a body as it is now: kept on its version, made when the version has none.</summary>
    public static LowCensus Of(FBody body) => body.LowCensus(s_make);

    /// <summary>The census kept for the body's version now, or null (none is made: for a pass that would walk the body anyway).</summary>
    public static LowCensus? Kept(FBody body) => body.KeptLowCensus<LowCensus>();
    static readonly Func<FBody, LowCensus> s_make = static b => new LowCensus(b);

    static bool Plain(FNode n) => n.Op == Opc.Const && n.X == null && n.Kind is VK.I32 or VK.I64;
    static bool Uncounted(FNode a) => a.Op == Opc.Const && a.Kind == VK.I32 && (a.X is IAddress { Immortal: true } || a.X == null && a.I == 0);

    LowCensus(FBody body)
    {
        WalkCount.Extra("[census]");
        _lops = new ulong[s_lopWords];
        var calls = t_calls ??= [];
        calls.Clear();
        List<LowFunction>? others = null;
        // (an import's throwing is its function's, not its body's: Graph.Scan adds it)
        bool throws = false;
        int np = body.Args.Count, nv = body.Vars.Count;
        var v = t_vars is { } tv && tv.Length >= nv ? tv : t_vars = new byte[Math.Max(nv, 256)];
        bool found = false, copies = false;
        foreach (var b in body.Blocks)
        {
            foreach (var n in b.Phis) if (n.X is LowFunction o) (others ??= []).Add(o);
            var code = b.Code;
            int count = code.Count;
            for (int i = 0; i < count; i++)
            {
                var n = code[i];
                var op = n.Op;
                _ops[(int)op >> 6] |= 1UL << ((int)op & 63);
                // (Graph.Scan's rule)
                if (op is Opc.Throw or Opc.Rethrow or Opc.CallI) { throws = true; if (n.X is LowFunction o) (others ??= []).Add(o); }
                else if (op == Opc.Call && n.X is LowFunction g) calls.Add(g);
                else if (n.X is LowFunction o) (others ??= []).Add(o);
                switch (op)
                {
                    case Opc.Call:
                        if (n.X is not LowFunction) OpaqueCall = true;
                        else if (n.A.Count == 1 && Uncounted(n.A[0])) UncountedCall = true;
                        break;
                    case Opc.VarSt when n.I >= np && n.I < nv:
                    {
                        bool k = n.A[0] is { Op: Opc.Const, X: null };
                        v[n.I] |= (byte)(k ? 1 : 2);
                        if (k) ConstStore = true;
                        break;
                    }
                    case Opc.VarLd when n.I >= np && n.I < nv: v[n.I] |= 4; break;
                    case Opc.VarSt or Opc.VarLd when n.I >= np: found = true; if (op == Opc.VarSt && n.A[0] is { Op: Opc.Const, X: null }) ConstStore = true; break;
                    case Opc.Select when Plain(n.A[2]): found = true; ConstOperands = true; break;
                    case Opc.BrIf or Opc.Switch when n.A[0] is { Op: Opc.Const, X: null }: found = true; ConstBranch = true; break;
                    case Opc.Ret when i == count - 1: HasRet = true; break;
                    case Opc.Lo:
                    {
                        var l = n.L;
                        _lops[(int)l >> 6] |= 1UL << ((int)l & 63);
                        bool allPlain = n.A.Count > 0 && n.A.TrueForAll(s_plain);
                        if (allPlain) ConstOperands = true;
                        if (l is LOp.MemoryCopy or LOp.MemoryFill) copies = true;
                        else if (allPlain) found = true;
                        if (l is >= LOp.I32Load and <= LOp.I64Load32U) Loads++;
                        else if (l is >= LOp.I32Store and <= LOp.I64Store32)
                        {
                            Stores++;
                            if (l is LOp.F64Store or LOp.F32Store && n.A[1] is var fv && !(fv.Op == Opc.Const || fv is { Op: Opc.Lo, L: LOp.F64Load or LOp.F32Load })) FloatStore = true;
                        }
                        else if (l is >= LOp.I32AtomicLoad and <= LOp.AtomicFence) Atomic = true;
                        if (l is LOp.GlobalGet or LOp.GlobalSet && n.X is LowGlobal { Role: LowGlobalRole.StackPointer }) StackPointer = true;
                        break;
                    }
                }
                InlineSize += op switch
                {
                    Opc.Br => 0,
                    Opc.VarSt when n.A[0].Op == Opc.Arg && n.A[0].I == n.I => 0,
                    Opc.BrIf => 2,
                    Opc.Switch => 1 + b.Succs.Count,
                    _ => 1,
                };
            }
        }
        for (int i = np; i < nv; i++) { if (v[i] == 5) found = true; v[i] = 0; }
        Foldable = found; Copies = copies;
        Throws = throws;
        Calls = calls.Count == 0 ? s_none : calls.ToArray();
        calls.Clear();
        Others = others?.ToArray();
    }
    static readonly Predicate<FNode> s_plain = Plain;

    /// <summary>(IL2NATIVE_VALIDATE) Whether the census kept on the body is the one a walk of it makes now; null when it is (or none is kept).</summary>
    public static string? Check(FBody body)
    {
        var kept = Of(body);
        var now = new LowCensus(body);
        if (kept.Throws != now.Throws || !kept.Calls.AsSpan().SequenceEqual(now.Calls) || (kept.Others?.Length ?? 0) != (now.Others?.Length ?? 0)) return "scan";
        if (!kept._ops.AsSpan().SequenceEqual(now._ops) || !kept._lops.AsSpan().SequenceEqual(now._lops)) return "operations";
        if (kept.HasRet != now.HasRet || kept.Foldable != now.Foldable || kept.Copies != now.Copies || kept.ConstOperands != now.ConstOperands
            || kept.UncountedCall != now.UncountedCall || kept.Loads != now.Loads || kept.Stores != now.Stores || kept.FloatStore != now.FloatStore
            || kept.ConstStore != now.ConstStore || kept.ConstBranch != now.ConstBranch || kept.OpaqueCall != now.OpaqueCall || kept.StackPointer != now.StackPointer || kept.Atomic != now.Atomic || kept.InlineSize != now.InlineSize) return "facts";
        return null;
    }
}
