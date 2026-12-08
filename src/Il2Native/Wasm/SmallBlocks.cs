namespace Il2Native.Wasm;

/// <summary>
/// Section 5: a struct's copy and a frame's clearing are memory.copy and memory.fill of a few bytes, a size known when
/// compiling. Engines run those instructions as calls into their runtime, far slower than the loads and stores they
/// stand for, so a small one of constant size becomes the loads and stores: a copy reads every word before it writes
/// any (the same result as memory.copy when the two overlap).
/// </summary>
static class SmallBlocks
{
    const int MaxCopy = 64, MaxFill = 128;

    /// <summary>Returns whether the function changed.</summary>
    public static bool Run(WasmFunction f)
    {
        var b = f.Body;
        bool any = false;
        for (int i = 1; i < b.Count && !any; i++) any = b[i].Op is Op.MemoryCopy or Op.MemoryFill && b[i - 1].Op == Op.I32Const;
        if (!any) return false;
        int np = f.Type.Params.Length;
        int Local(ValType t) { f.Locals.Add(t); return np + f.Locals.Count - 1; }
        int a = -1, s = -1, tail = -1;
        var words = new List<int>();
        var o = new List<Instr>(b.Count + 32);
        for (int i = 0; i < b.Count; i++)
        {
            var ins = b[i];
            void Add(Op op, long imm = 0, long imm2 = 0) => o.Add(new Instr { Op = op, Imm = imm, Imm2 = imm2, Pos = ins.Pos });
            bool sized = o.Count > 0 && o[^1].Op == Op.I32Const && o[^1].Ref == null;
            long n = sized ? o[^1].Imm : 0;
            if (ins.Op == Op.MemoryCopy && sized && n > 0 && n <= MaxCopy && n % 4 == 0)
            {
                o.RemoveAt(o.Count - 1);
                if (a < 0) a = Local(ValType.I32);
                if (s < 0) s = Local(ValType.I32);
                Add(Op.LocalSet, s); Add(Op.LocalSet, a);
                int nw = (int)(n / 8);
                while (words.Count < nw) words.Add(Local(ValType.I64));
                for (int k = 0; k < nw; k++) { Add(Op.LocalGet, s); Add(Op.I64Load, 8 * k); Add(Op.LocalSet, words[k]); }
                if (n % 8 != 0)
                {
                    if (tail < 0) tail = Local(ValType.I32);
                    Add(Op.LocalGet, s); Add(Op.I32Load, 8 * nw); Add(Op.LocalSet, tail);
                }
                for (int k = 0; k < nw; k++) { Add(Op.LocalGet, a); Add(Op.LocalGet, words[k]); Add(Op.I64Store, 8 * k); }
                if (n % 8 != 0) { Add(Op.LocalGet, a); Add(Op.LocalGet, tail); Add(Op.I32Store, 8 * nw); }
                continue;
            }
            if (ins.Op == Op.MemoryFill && sized && n > 0 && n <= MaxFill && n % 4 == 0
                && o.Count > 1 && o[^2].Op == Op.I32Const && o[^2].Ref == null && o[^2].Imm == 0)
            {
                o.RemoveAt(o.Count - 1); o.RemoveAt(o.Count - 1);
                if (a < 0) a = Local(ValType.I32);
                Add(Op.LocalSet, a);
                int nw = (int)(n / 8);
                for (int k = 0; k < nw; k++) { Add(Op.LocalGet, a); Add(Op.I64Const, 0); Add(Op.I64Store, 8 * k); }
                if (n % 8 != 0) { Add(Op.LocalGet, a); Add(Op.I32Const, 0); Add(Op.I32Store, 8 * nw); }
                continue;
            }
            o.Add(ins);
        }
        bool changed = o.Count != b.Count;
        f.Body = o;
        return changed;
    }
    /// <summary>The copies whose size is known only when the program runs (a string's characters into another, a
    /// span into a builder): most are a few bytes, and memory.copy costs the same call into the engine however
    /// few. They go through a function that copies up to 64 bytes itself, eight at a time, and leaves the rest,
    /// and a copy to an address inside the source, to memory.copy.</summary>
    public static void Variable(WasmModule m)
    {
        WasmFunction? helper = null;
        foreach (var f in m.Functions.ToArray())
        {
            if (f.IsImport) continue;
            var b = f.Body;
            for (int i = 0; i < b.Count; i++)
            {
                if (b[i].Op != Op.MemoryCopy) continue;
                helper ??= MakeCopy(m);
                b[i] = b[i] with { Op = Op.Call, Imm = 0, Imm2 = 0, Ref = helper };
            }
        }
    }

    static WasmFunction MakeCopy(WasmModule m)
    {
        var f = m.AddFunction("rt.copy", new FuncType([ValType.I32, ValType.I32, ValType.I32], []));
        var o = f.Body;
        void Add(Op op, long imm = 0, long imm2 = 0) => o.Add(new Instr { Op = op, Imm = imm, Imm2 = imm2, Pos = -1 });
        const int d = 0, s = 1, n = 2;
        void Step(int by) { Add(Op.LocalGet, d); Add(Op.I32Const, by); Add(Op.I32Add); Add(Op.LocalSet, d); Add(Op.LocalGet, s); Add(Op.I32Const, by); Add(Op.I32Add); Add(Op.LocalSet, s); }
        // up to 16 bytes with no loop: the first and the last 8 (4, 2) bytes, both read before either is written, so a copy over its own
        // source is right as well (the two words overlap in the middle when the size is not a multiple)
        f.Locals.Add(ValType.I64); f.Locals.Add(ValType.I64); // (3, 4)
        f.Locals.Add(ValType.I32); f.Locals.Add(ValType.I32); // (5, 6)
        const int a64 = 3, b64 = 4, a32 = 5, b32 = 6;
        void Tail(int by) { Add(Op.LocalGet, s); Add(Op.LocalGet, n); Add(Op.I32Const, by); Add(Op.I32Sub); Add(Op.I32Add); }
        void TailD(int by) { Add(Op.LocalGet, d); Add(Op.LocalGet, n); Add(Op.I32Const, by); Add(Op.I32Sub); Add(Op.I32Add); }
        Add(Op.LocalGet, n); Add(Op.I32Const, 16); Add(Op.I32LeU);
        Add(Op.If);
        {
            Add(Op.LocalGet, n); Add(Op.I32Const, 8); Add(Op.I32GeU);
            Add(Op.If);
            Add(Op.LocalGet, s); Add(Op.I64Load, 0, 0); Add(Op.LocalSet, a64);
            Tail(8); Add(Op.I64Load, 0, 0); Add(Op.LocalSet, b64);
            Add(Op.LocalGet, d); Add(Op.LocalGet, a64); Add(Op.I64Store, 0, 0);
            TailD(8); Add(Op.LocalGet, b64); Add(Op.I64Store, 0, 0);
            Add(Op.Return);
            Add(Op.End);
            Add(Op.LocalGet, n); Add(Op.I32Const, 4); Add(Op.I32GeU);
            Add(Op.If);
            Add(Op.LocalGet, s); Add(Op.I32Load, 0, 0); Add(Op.LocalSet, a32);
            Tail(4); Add(Op.I32Load, 0, 0); Add(Op.LocalSet, b32);
            Add(Op.LocalGet, d); Add(Op.LocalGet, a32); Add(Op.I32Store, 0, 0);
            TailD(4); Add(Op.LocalGet, b32); Add(Op.I32Store, 0, 0);
            Add(Op.Return);
            Add(Op.End);
            Add(Op.LocalGet, n); Add(Op.I32Const, 2); Add(Op.I32GeU);
            Add(Op.If);
            Add(Op.LocalGet, s); Add(Op.I32Load16U, 0, 0); Add(Op.LocalSet, a32);
            Tail(2); Add(Op.I32Load16U, 0, 0); Add(Op.LocalSet, b32);
            Add(Op.LocalGet, d); Add(Op.LocalGet, a32); Add(Op.I32Store16, 0, 0);
            TailD(2); Add(Op.LocalGet, b32); Add(Op.I32Store16, 0, 0);
            Add(Op.Return);
            Add(Op.End);
            Add(Op.LocalGet, n);
            Add(Op.If);
            Add(Op.LocalGet, d); Add(Op.LocalGet, s); Add(Op.I32Load8U, 0, 0); Add(Op.I32Store8, 0, 0);
            Add(Op.End);
            Add(Op.Return);
        }
        Add(Op.End);
        // large, or to an address inside the source (the words would be read after they were written over)
        Add(Op.LocalGet, n); Add(Op.I32Const, 64); Add(Op.I32GtU);
        Add(Op.LocalGet, d); Add(Op.LocalGet, s); Add(Op.I32Sub); Add(Op.LocalGet, n); Add(Op.I32LtU);
        Add(Op.I32Or);
        Add(Op.If);
        Add(Op.LocalGet, d); Add(Op.LocalGet, s); Add(Op.LocalGet, n); Add(Op.MemoryCopy); Add(Op.Return);
        Add(Op.End);
        Add(Op.Block); Add(Op.Loop);
        Add(Op.LocalGet, n); Add(Op.I32Const, 8); Add(Op.I32LtU); Add(Op.BrIf, 1);
        Add(Op.LocalGet, d); Add(Op.LocalGet, s); Add(Op.I64Load, 0, 0); Add(Op.I64Store, 0, 0);
        Step(8);
        Add(Op.LocalGet, n); Add(Op.I32Const, 8); Add(Op.I32Sub); Add(Op.LocalSet, n);
        Add(Op.Br, 0);
        Add(Op.End); Add(Op.End);
        Add(Op.LocalGet, n); Add(Op.I32Const, 4); Add(Op.I32And);
        Add(Op.If);
        Add(Op.LocalGet, d); Add(Op.LocalGet, s); Add(Op.I32Load, 0, 0); Add(Op.I32Store, 0, 0);
        Step(4);
        Add(Op.End);
        Add(Op.LocalGet, n); Add(Op.I32Const, 2); Add(Op.I32And);
        Add(Op.If);
        Add(Op.LocalGet, d); Add(Op.LocalGet, s); Add(Op.I32Load16U, 0, 0); Add(Op.I32Store16, 0, 0);
        Step(2);
        Add(Op.End);
        Add(Op.LocalGet, n); Add(Op.I32Const, 1); Add(Op.I32And);
        Add(Op.If);
        Add(Op.LocalGet, d); Add(Op.LocalGet, s); Add(Op.I32Load8U, 0, 0); Add(Op.I32Store8, 0, 0);
        Add(Op.End);
        return f;
    }
}
