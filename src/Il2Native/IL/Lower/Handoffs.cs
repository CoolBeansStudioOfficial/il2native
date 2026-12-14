#nullable enable
using Il2Native.IL.Ir;
using Il2Native.IL.Memory;
using Internal.TypeSystem;

namespace Il2Native.IL.Lower;

// The lowering of handoff slots: a key whose every load is a take and whose
// every store of a non-null value is a put of a unique value (Memory/Handoff.cs proves it, IThreadFacts.HandoffAt says
// where) needs no place lock. A take is one atomic exchange of the slot for null: the value takes the slot's count, and
// the clearing store that follows it in the IR (IThreadFacts.TakeClear) is not emitted. A put is one atomic exchange of
// the slot for the value: the old value, if any, comes back to the putter, which releases it. Both are sequentially
// consistent, so the taker sees every plain write the putter made to the object before its put (wasm atomics), and two
// takers racing on one slot get the object and null: no two threads ever hold a Sendable object (SPEC 6).
// Racy programs: the exchange is one interleaving of .NET's load-then-store-null (take) or of the store with the read of
// the old value it replaces (put), with nothing scheduled between them, so every behaviour shows is one .NET allows.
// The exchanges are off by default (IL2NATIVE_HANDOFF_LOWERING=1 turns
// them on) until Ir/Inline.cs maps an inlined copy to its origin and HandoffAt answers copies by it: a key whose inlined sites kept the place-lock protocol while the others exchanged would not
// be memory-safe for a racy program.
sealed partial class FunctionLowering
{
    static readonly bool s_handoffLowering = System.Environment.GetEnvironmentVariable("IL2NATIVE_HANDOFF_LOWERING") == "1";
    static readonly bool s_traceHandoff = System.Environment.GetEnvironmentVariable("IL2NATIVE_TRACE_HANDOFF") == "1";

    /// <summary>The clearing stores of the takes lowered as exchanges in this function: emitted as nothing.</summary>
    readonly System.Collections.Generic.HashSet<FNode> _takeClears = new();

    HandoffOp HandoffAt(FNode site) =>
        IlCompiler.ThreadBuild && s_handoffLowering && !LateMethod && C.Solution is { } sol ? sol.ThreadEscape.HandoffAt(_body.Method, site) : HandoffOp.None;

    /// <summary>The take at a load (its address on the stack, the field's offset): the slot exchanged for null, the value
    /// left on the stack with the slot's count. Only where the load takes a count (a borrowing load cannot take the slot's).
    /// The clearing store the proof names (a store of null, written as ldnull or as a variable holding default(T), as
    /// Queue.Dequeue's) is left out when it would release the old value through the place lock; any other form of it (a
    /// linked store keeps its region) is lowered as written: a store of null over the null the exchange left, still correct.</summary>
    bool TryTakeLoad(int offset, FNode n)
    {
        if (n.Kind != VK.Ref || HandoffAt(n) != HandoffOp.Take || !LoadRetains(n)) return false;
        Rc(n, LoadCategory(n));
        EmitTakeLoad(offset);
        if (C.Solution!.ThreadEscape.TakeClear(_body.Method, n) is { } clear && clear.A.Count > 0 && clear.A[^1].Op is Opc.LdNull or Opc.VarLd && OldReleased(clear))
            _takeClears.Add(clear);
        if (s_traceHandoff) { var cl = C.Solution!.ThreadEscape.TakeClear(_body.Method, n); System.Console.Error.WriteLine($"handoff: take in {_body.Method} at {n.Op} {n.X}; clear {cl?.Op} #{cl?.Id} of {(cl is { A.Count: > 0 } c ? c.A[^1].Op.ToString() : "-")}, old released {(cl is { } c2 && OldReleased(c2))}"); }
        return true;
    }

    /// <summary>The exchange of a take (the seam with the planner: LoadKind.Take on a shared key where
    /// HandoffAt == Take): (address) -> the reference that was there, the slot left null.</summary>
    internal void EmitTakeLoad(int offset = 0)
    {
        E.I32(0); E.Load(LOp.I32AtomicRmwXchg, offset);
    }

    /// <summary>The exchange of a put: (address, value) -> the old value (the value's count moves into the slot, the old
    /// one's out to the caller).</summary>
    internal void EmitPutStore(int offset = 0)
    {
        E.Load(LOp.I32AtomicRmwXchg, offset);
    }

    /// <summary>A store whose old value goes, at a handoff site: the take's clearing store (nothing: the exchange left null),
    /// or a put (the exchange with no lock, the old value released).</summary>
    bool TryHandoffStore(int addr, int offset, FNode v, bool moved, FNode site)
    {
        if (_takeClears.Contains(site)) { if (s_traceHandoff) System.Console.Error.WriteLine($"handoff: clear left out in {_body.Method} at {site.Op} {site.X}"); return true; }
        if (v.Kind != VK.Ref || HandoffAt(site) != HandoffOp.Put) return false;
        int old = E.AddLocal(VK.I32);
        E.Get(addr);
        Get(v); if (!moved) { CountRetain(site, RcCategory.StoreRetain, v); }
        EmitPutStore(offset); E.Set(old);
        Rc(site, RcCategory.StoreOld); E.Get(old); E.Call(C.Rt.Release);
        if (s_traceHandoff) System.Console.Error.WriteLine($"handoff: put in {_body.Method} at {site.Op} {site.X}");
        return true;
    }

    /// <summary>A store at a Put site whose plan knows the slot empty (StoreKind.Init): still the exchange, so the taker's
    /// exchange synchronizes with it (FunctionLowering.StoreAt's hook).</summary>
    partial void HandoffPut(FNode site, ref bool put)
    {
        if (site.Op is Opc.StFld or Opc.StElem && site.A[^1].Kind == VK.Ref && HandoffAt(site) == HandoffOp.Put) put = true;
    }

    /// <summary>The direct callee of a call at a MoveTake site (Array.Copy out of a handoff key's array that is dropped
    /// after it): a wrapper with the callee's signature that moves element by element when the copy
    /// is between two SZ arrays of references of the array type the site names, with indexes in range and two different
    /// arrays, and calls the callee otherwise (its checks, its exceptions, its copy: exactly as before). Any other call: f.</summary>
    partial void HandoffCallee(FNode n, MethodDesc m, ref LowFunction f) => f = MoveTakeCallee(n, m, f);

    LowFunction MoveTakeCallee(FNode n, MethodDesc m, LowFunction f)
    {
        if (HandoffAt(n) != HandoffOp.MoveTake) return f;
        if (m.OwningType is not MetadataType mot || mot.GetName() != "Array" || mot.GetNamespace() != "System" || m.GetName() is not ("Copy" or "ConstrainedCopy") || !m.Signature.IsStatic) return f;
        int si, di, ss, ds, ls;
        if (m.Signature.Length == 5) { ss = 0; si = 1; ds = 2; di = 3; ls = 4; }
        else if (m.Signature.Length == 3) { ss = 0; si = -1; ds = 1; di = -1; ls = 2; }
        else return f;
        for (int i = 0; i < m.Signature.Length; i++)
            if (i != ss && i != ds && !m.Signature[i].IsWellKnownType(WellKnownType.Int32)) return f;
        if (f.Sig.Params.Length != m.Signature.Length || f.Sig.Results.Length != 0) return f;
        if (n.A[ss].Type is not ArrayType { IsSzArray: true } at || Kinds.Of(at.ElementType) != VK.Ref) return f;
        if (s_traceHandoff) System.Console.Error.WriteLine($"handoff: move-take in {_body.Method} by {m} of {at}");
        return C.MoveTakeWrapper(f, at, ss, si, ds, di, ls);
    }
}

public sealed partial class IlCompiler
{
    readonly System.Collections.Generic.Dictionary<(LowFunction, TypeDesc), LowFunction> _moveTake = new();

    /// <summary>Handoffs.cs's MoveTake wrapper of an Array.Copy callee (params: the arrays and ints at ss, si, ds, di, ls;
    /// si and di -1 for the three-argument overload, whose indexes are 0).</summary>
    internal LowFunction MoveTakeWrapper(LowFunction f, ArrayType at, int ss, int si, int ds, int di, int ls)
    {
        if (_moveTake.TryGetValue((f, at), out var w)) return w;
        // (in a job: a stand-in, made at the join for the real callee)
        if (InJob) return JobFn(_moveTake, "move take", (f, (TypeDesc)at), "rt.move_take " + at + " " + f.Name, f.Sig, () => MoveTakeWrapper(R(f), at, ss, si, ds, di, ls));
        w = Module.AddFunction("rt.move_take " + at + " " + f.Name, f.Sig);
        _moveTake[(f, at)] = w;
        var e = new LowBuilder(w);
        int data = ArrayDataOffset(at), tid = TypeId(at);
        int i = e.AddLocal(VK.I32), from = e.AddLocal(VK.I32), to = e.AddLocal(VK.I32), v = e.AddLocal(VK.I32);
        void Idx(int p) { if (p < 0) e.I32(0); else e.Get(p); }
        var fallback = e.Block();
        {
            var move = e.Block();
            // (both arrays there, of the site's exact type, two of them)
            e.Get(ss); e.Op(LOp.I32Eqz); e.Get(ds); e.Op(LOp.I32Eqz); e.Op(LOp.I32Or); e.BrIf(move);
            e.Get(ss); e.Get(ds); e.Op(LOp.I32Eq); e.BrIf(move);
            e.Get(ss); e.Load(LOp.I32Load, 4); e.Tid(tid); e.Op(LOp.I32Ne); e.BrIf(move);
            e.Get(ds); e.Load(LOp.I32Load, 4); e.Tid(tid); e.Op(LOp.I32Ne); e.BrIf(move);
            // (indexes and length non-negative, both ranges inside their arrays: unsigned, as no wrap is possible then)
            Idx(si); Idx(di); e.Op(LOp.I32Or); e.Get(ls); e.Op(LOp.I32Or); e.I32(0); e.Op(LOp.I32LtS); e.BrIf(move);
            e.Get(ls); e.Get(ss); e.Load(LOp.I32Load, 12); e.Op(LOp.I32GtU); e.BrIf(move);
            Idx(si); e.Get(ss); e.Load(LOp.I32Load, 12); e.Get(ls); e.Op(LOp.I32Sub); e.Op(LOp.I32GtU); e.BrIf(move);
            e.Get(ls); e.Get(ds); e.Load(LOp.I32Load, 12); e.Op(LOp.I32GtU); e.BrIf(move);
            Idx(di); e.Get(ds); e.Load(LOp.I32Load, 12); e.Get(ls); e.Op(LOp.I32Sub); e.Op(LOp.I32GtU); e.BrIf(move);
            // the move: each element taken from the source and put into the destination, its old value released
            e.Get(ss); e.I32(data); e.Op(LOp.I32Add); Idx(si); e.I32(2); e.Op(LOp.I32Shl); e.Op(LOp.I32Add); e.Set(from);
            e.Get(ds); e.I32(data); e.Op(LOp.I32Add); Idx(di); e.I32(2); e.Op(LOp.I32Shl); e.Op(LOp.I32Add); e.Set(to);
            var done = e.Block(); var next = e.Loop();
            e.Get(i); e.Get(ls); e.Op(LOp.I32GeU); e.BrIf(done);
            e.Get(from); e.I32(0); e.Load(LOp.I32AtomicRmwXchg); e.Set(v);
            e.Get(to); e.Get(v); e.Load(LOp.I32AtomicRmwXchg); e.Call(Rt.Release);
            e.Get(from); e.I32(4); e.Op(LOp.I32Add); e.Set(from);
            e.Get(to); e.I32(4); e.Op(LOp.I32Add); e.Set(to);
            e.Get(i); e.I32(1); e.Op(LOp.I32Add); e.Set(i);
            e.Br(next); e.End(); e.End();
            e.Return();
            e.End();
        }
        for (int p = 0; p < f.Sig.Params.Length; p++) e.Get(p);
        e.Call(f);
        e.End();
        return w;
    }
}
