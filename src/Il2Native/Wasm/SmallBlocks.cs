namespace Il2Native.Wasm;

/// <summary>
/// Section 5: engines run memory.copy as a call into their runtime, however few the bytes. The copies of a size known
/// when compiling are loads and stores already (the middle end's IL/Opt/SmallBlocks.cs); the rest go through a helper
/// of this back end's own (Variable).
/// </summary>
static class SmallBlocks
{

    /// <summary>The copies whose size is known only when the program runs (a string's characters into another, a
    /// span into a builder): most are a few bytes, and memory.copy costs the same call into the engine however
    /// few. They go through a function that copies up to 64 bytes itself, eight at a time, and leaves the rest,
    /// and a copy to an address inside the source, to memory.copy.</summary>
    /// <summary>IL2NATIVE_SMALL_COPIES_BREAK=1 (SPEC 7 twin, the rule broken): a copy of 8 to 16 bytes writes its first word
    /// before it reads its last, wrong for a copy over its own source (f1009 fails).</summary>
    static readonly bool s_break = Environment.GetEnvironmentVariable("IL2NATIVE_SMALL_COPIES_BREAK") == "1";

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
            if (s_break) { Add(Op.LocalGet, d); Add(Op.LocalGet, a64); Add(Op.I64Store, 0, 0); }
            Tail(8); Add(Op.I64Load, 0, 0); Add(Op.LocalSet, b64);
            if (!s_break) { Add(Op.LocalGet, d); Add(Op.LocalGet, a64); Add(Op.I64Store, 0, 0); }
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
