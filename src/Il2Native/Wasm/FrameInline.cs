namespace Il2Native.Wasm;

/// <summary>The copy of a callee where it is called, for the promotion of a frame's slots to locals (FrameSlots.cs):
/// a callee that is given the address of the caller's frame goes into the caller, so that every access of the frame is
/// the caller's own. Only that pass inlines here; the inlining of small functions is the middle end's
/// (IL/Opt/Inliner.cs), and this goes with the frame promotion when it moves there.
/// A callee goes in only if no exception can leave it (Inlinable), or it is marked AggressiveInlining (InlinableHinted):
/// its parameters and locals become fresh locals of the caller (re-zeroed on each entry, as a call would), its body goes
/// into a block, and `return` becomes a branch to that block.</summary>
static class FrameInline
{
    /// <summary>The module being compiled: its table of inlined calls.</summary>
    internal static WasmModule? Module;

    /// <summary>No calls of functions that can throw, no throws, no exception handling, no frame (stack pointer), no
    /// imports.</summary>
    internal static bool Inlinable(WasmFunction g, HashSet<WasmFunction> mayThrow)
    {
        if (g.IsImport || g.ForwardTo != null || g.Body.Count == 0) return false;
        foreach (var ins in g.Body)
        {
            switch (ins.Op)
            {
                case Op.Call when ins.Ref is WasmFunction h && !h.IsImport && !mayThrow.Contains(h) && h != g:
                    break;
                case Op.Call or Op.CallIndirect or Op.Throw or Op.ThrowRef or Op.TryTable:
                    return false;
                case Op.GlobalGet or Op.GlobalSet when ins.Ref is WasmGlobal { Export: "__stack_pointer" }:
                    return false;
            }
            if ((int)ins.Op >= 0xFE00) return false; // atomics: keep their functions (threads mode bodies are filled late)
        }
        return true;
    }

    /// <summary>A method marked AggressiveInlining: no exception handling of its own, no frame, no atomics.</summary>
    internal static bool InlinableHinted(WasmFunction g)
    {
        if (g.IsImport || g.ForwardTo != null || g.Body.Count == 0) return false;
        foreach (var ins in g.Body)
        {
            if (ins.Op is Op.TryTable) return false;
            if (ins.Op == Op.Call && ReferenceEquals(ins.Ref, g)) return false;
            if (ins.Op is Op.GlobalGet or Op.GlobalSet && ins.Ref is WasmGlobal { Export: "__stack_pointer" }) return false;
            if ((int)ins.Op >= 0xFE00) return false;
        }
        return true;
    }

    /// <summary>A method of the program or the library, not one of the runtime's helpers or a dispatch stub (those
    /// have rules of their own: the passes after this one know the counts and the stores by their calls).</summary>

    /// <summary>No return but possibly a last one, and no branch out of the body.</summary>
    static bool StraightLine(WasmFunction g)
    {
        int depth = 0;
        for (int k = 0; k < g.Body.Count; k++)
        {
            var ins = g.Body[k];
            switch (ins.Op)
            {
                case Op.Block or Op.Loop or Op.If or Op.TryTable: depth++; break;
                case Op.End: depth--; break;
                case Op.Return: if (k != g.Body.Count - 1) return false; break;
                case Op.Br or Op.BrIf: if (ins.Imm >= depth) return false; break;
                case Op.BrTable: return false;
                case Op.Unreachable: if (depth == 0 && k != g.Body.Count - 1) return false; break;
            }
        }
        return depth == 0;
    }

    internal static void Expand(WasmFunction f, WasmFunction g, List<Instr> outBody, int pos, int siteScope = 0, bool framed = false, List<int>? openLoops = null)
    {
        // (the fields g's code stores are stored where it went: in f, in the loops open here; FieldLoads.cs)
        Module?.FieldHoist?.Inlined(f, g, outBody, openLoops);
        // The scope of the copy: the call's own, and inside it the callee's when the callee is a frame of a trace.
        // What the callee had inlined in itself keeps its scopes, inside that one.
        int scope = framed && g.FrameName != null && Module != null ? Module.InlineScope(siteScope, g, pos) : siteScope;
        Dictionary<int, int>? inner = null;
        int Scoped(int own)
        {
            if (own == 0 || Module == null) return scope;
            if ((inner ??= []).TryGetValue(own, out int s)) return s;
            var (parent, fn, at) = Module.InlineScopes[own];
            return inner[own] = Module.InlineScope(Scoped(parent), fn, at);
        }
        int np = g.Type.Params.Length;
        int baseF = f.Type.Params.Length;
        // The last arguments that are a constant or a read of a local, of parameters the callee never writes: not put
        // into a local of their own; each read of the parameter is the argument itself (a constant folds with what
        // uses it; the caller's local cannot change inside the copy, which writes only its own). The others go into
        // locals, as a call's arguments would.
        var written = new bool[np];
        foreach (var ins in g.Body) if (ins.Op is Op.LocalSet or Op.LocalTee && ins.Imm < np) written[ins.Imm] = true;
        var subst = new Instr?[np];
        int direct = 0;
        for (int i = np - 1; i >= 0; i--)
        {
            int at = outBody.Count - 1 - direct;
            if (at < 0 || written[i]) break;
            var a = outBody[at];
            if (a.Op is not (Op.I32Const or Op.I64Const or Op.F32Const or Op.F64Const or Op.LocalGet)) break;
            subst[i] = a;
            direct++;
        }
        if (direct > 0) outBody.RemoveRange(outBody.Count - direct, direct);
        var map = new int[np + g.Locals.Count];
        for (int i = 0; i < np; i++) { if (subst[i] != null) { map[i] = -1; continue; } f.Locals.Add(g.Type.Params[i]); map[i] = baseF + f.Locals.Count - 1; }
        for (int i = 0; i < g.Locals.Count; i++) { f.Locals.Add(g.Locals[i]); map[np + i] = baseF + f.Locals.Count - 1; }
        void Add(Op op, long imm = 0, object? r = null) => outBody.Add(new Instr { Op = op, Imm = imm, Ref = r, Pos = pos, Inl = siteScope });
        // a read of a parameter whose argument went in directly: the argument
        Instr Mapped(Instr ins)
        {
            if (ins.Op == Op.LocalGet && ins.Imm < np && subst[ins.Imm] is { } a) return a with { Pos = ins.Pos, Inl = ins.Inl };
            if (ins.Op is Op.LocalGet or Op.LocalSet or Op.LocalTee) ins.Imm = map[(int)ins.Imm];
            return ins;
        }
        // arguments: last on top of the stack
        for (int i = np - 1; i >= 0; i--) if (subst[i] == null) Add(Op.LocalSet, map[i]);
        // the callee's locals start at zero, as on a call
        for (int i = 0; i < g.Locals.Count; i++)
        {
            switch (g.Locals[i])
            {
                case ValType.I32: Add(Op.I32Const, 0); break;
                case ValType.I64: Add(Op.I64Const, 0); break;
                case ValType.F32: Add(Op.F32Const, 0); break;
                case ValType.F64: Add(Op.F64Const, 0); break;
                default: continue; // reference locals start null; none in inlinable bodies
            }
            Add(Op.LocalSet, map[np + i]);
        }
        if (g.Body.Count == 0) return;
        // a body that runs straight to its one return, at its end, goes in as it is: no block, no branch
        if (StraightLine(g))
        {
            for (int k = 0; k < g.Body.Count - 1; k++)
            {
                var ins = Mapped(g.Body[k]);
                ins.Inl = Scoped(g.Body[k].Inl);
                Emitter.StampInlined(ref ins, g);
                outBody.Add(ins);
            }
            if (g.Body[^1].Op != Op.Return) { var last = Mapped(g.Body[^1]); last.Inl = Scoped(g.Body[^1].Inl); outBody.Add(last); }
            return;
        }
        object? bt = g.Type.Results.Length switch { 0 => null, 1 => g.Type.Results[0], _ => new FuncType([], g.Type.Results) };
        Add(Op.Block, 0, bt);
        int depth = 0;
        foreach (var src in g.Body)
        {
            var ins = src;
            switch (ins.Op)
            {
                case Op.LocalGet or Op.LocalSet or Op.LocalTee: ins = Mapped(ins); break;
                case Op.Block or Op.Loop or Op.If or Op.TryTable: depth++; break;
                case Op.End: depth--; break;
                case Op.Return: ins.Op = Op.Br; ins.Imm = depth; break;
            }
            ins.Inl = Scoped(ins.Inl);
            Emitter.StampInlined(ref ins, g);
            outBody.Add(ins);
        }
        Add(Op.End);
    }
}
