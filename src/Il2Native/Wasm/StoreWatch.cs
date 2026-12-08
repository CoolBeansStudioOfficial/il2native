using System;
using System.Collections.Generic;

namespace Il2Native.Wasm;

/// <summary>A debugging aid, off unless asked: every store the module makes to a watched address traps there, so the
/// engine's stack trace names the code that wrote it. IL2NATIVE_STORE_WATCH=addr[,addr...] (decimal or 0x hex) watches
/// those 4-byte words; IL2NATIVE_STORE_WATCH_FROM=name watches the words the functions whose name contains it store to
/// at constant addresses (their statics), in every other function. Each store (memory.fill and memory.copy too) is
/// given its address and value in locals of its own and a range test before it.</summary>
internal static class StoreWatch
{
    static readonly string? s_addrs = Environment.GetEnvironmentVariable("IL2NATIVE_STORE_WATCH");
    static readonly string? s_from = Environment.GetEnvironmentVariable("IL2NATIVE_STORE_WATCH_FROM");
    // (IL2NATIVE_STORE_WATCH_VALUE=v: only an i32 store of v to a watched word traps, such as a count's drop to 0; fills and copies don't)
    static readonly int? s_value = int.TryParse(Environment.GetEnvironmentVariable("IL2NATIVE_STORE_WATCH_VALUE"), out var sv) ? sv : null;
    static bool From(WasmFunction f) => s_from != null && Array.Exists(s_from.Split('|'), x => (f.FrameName ?? f.Name).Contains(x));
    public static bool On => s_addrs != null || s_from != null;

    static int Width(Op op) => op switch
    {
        Op.I32Store or Op.F32Store or Op.I64Store32 => 4,
        Op.I64Store or Op.F64Store => 8,
        Op.I32Store8 or Op.I64Store8 => 1,
        Op.I32Store16 or Op.I64Store16 => 2,
        Op.V128Store => 16,
        _ => 0,
    };

    static ValType ValueType(Op op) => op switch
    {
        Op.I64Store or Op.I64Store8 or Op.I64Store16 or Op.I64Store32 => ValType.I64,
        Op.F32Store => ValType.F32,
        Op.F64Store => ValType.F64,
        _ => ValType.I32,
    };

    /// <summary>The words to watch: the listed ones, and the constant-address stores of the FROM functions.</summary>
    public static List<int> Words(IEnumerable<WasmFunction> fns, Func<Instr, int> constValue)
    {
        var words = new List<int>();
        if (s_addrs != null)
            foreach (var p in s_addrs.Split(',', StringSplitOptions.RemoveEmptyEntries))
                words.Add(p.StartsWith("0x") ? Convert.ToInt32(p[2..], 16) : int.Parse(p));
        if (s_from != null)
            foreach (var f in fns)
            {
                if (f.IsImport || !From(f)) continue;
                // (an i32.const, a value pushed by one instruction, then the store: a store to a constant address)
                var loads = new SortedSet<int>();
                for (int i = 0; i + 1 < f.Body.Count; i++)
                    if (f.Body[i].Op == Op.I32Const && f.Body[i].Ref != null && f.Body[i + 1].Op is Op.I32Load or Op.I64Load) loads.Add(constValue(f.Body[i]) + (int)f.Body[i + 1].Imm);
                Console.Error.WriteLine($"store watch: {f.Name} loads " + string.Join(", ", System.Linq.Enumerable.Select(loads, w => "0x" + w.ToString("x"))));
                for (int i = 0; i + 2 < f.Body.Count; i++)
                    if (f.Body[i].Op == Op.I32Const && f.Body[i].Ref != null && Width(f.Body[i + 2].Op) > 0 && f.Body[i + 1].Op is Op.LocalGet or Op.I32Const or Op.I64Const)
                    {
                        int a = constValue(f.Body[i]) + (int)f.Body[i + 2].Imm;
                        if (!words.Contains(a)) words.Add(a);
                    }
            }
        Console.Error.WriteLine("store watch: " + string.Join(", ", words.ConvertAll(w => "0x" + w.ToString("x"))));
        return words;
    }

    /// <summary>The function with a trap before each store that touches a watched word (not in the FROM functions).</summary>
    public static void Instrument(WasmFunction f, List<int> words)
    {
        if (f.IsImport || words.Count == 0 || From(f)) return;
        int paramCount = f.Type.Params.Length;
        var temps = new Dictionary<ValType, int>();
        int Temp(ValType t, int k)
        {
            if (k == 0 && temps.TryGetValue(t, out var have)) return have;
            f.Locals.Add(t);
            int idx = paramCount + f.Locals.Count - 1;
            if (k == 0) temps[t] = idx;
            return idx;
        }
        int addrL = -1, lenL = -1, srcL = -1;
        var outBody = new List<Instr>(f.Body.Count * 2);
        Instr I(Op op, long imm = 0) => new() { Op = op, Imm = imm, Pos = -1 };
        void Check(int addr, int offset, int width, bool dynLen, int valL = -1)
        {
            if (s_value != null && valL < 0) return;
            // trap when [addr+offset, addr+offset+width) holds a watched word's first byte .. last byte
            foreach (var w in words)
            {
                // (w + 3 - (addr+offset)) as unsigned < width + 3: the ranges overlap
                outBody.Add(I(Op.I32Const, w + 3 - offset));
                outBody.Add(I(Op.LocalGet, addr));
                outBody.Add(I(Op.I32Sub));
                if (dynLen) { outBody.Add(I(Op.LocalGet, lenL)); outBody.Add(I(Op.I32Const, 3)); outBody.Add(I(Op.I32Add)); }
                else outBody.Add(I(Op.I32Const, width + 3));
                outBody.Add(I(Op.I32LtU));
                if (s_value != null) { outBody.Add(I(Op.LocalGet, valL)); outBody.Add(I(Op.I32Const, s_value.Value)); outBody.Add(I(Op.I32Eq)); outBody.Add(I(Op.I32And)); }
                outBody.Add(I(Op.If));
                outBody.Add(I(Op.Unreachable));
                outBody.Add(I(Op.End));
            }
        }
        foreach (var ins in f.Body)
        {
            int width = Width(ins.Op);
            if (width > 0 && ins.Op != Op.V128Store)
            {
                if (addrL < 0) addrL = Temp(ValType.I32, 1);
                int valL = Temp(ValueType(ins.Op), 0);
                outBody.Add(I(Op.LocalSet, valL));
                outBody.Add(I(Op.LocalSet, addrL));
                Check(addrL, (int)ins.Imm, width, false, ValueType(ins.Op) == ValType.I32 ? valL : -1);
                outBody.Add(I(Op.LocalGet, addrL));
                outBody.Add(I(Op.LocalGet, valL));
            }
            else if (ins.Op is Op.MemoryFill or Op.MemoryCopy)
            {
                if (addrL < 0) addrL = Temp(ValType.I32, 1);
                if (lenL < 0) lenL = Temp(ValType.I32, 2);
                if (srcL < 0) srcL = Temp(ValType.I32, 3);
                outBody.Add(I(Op.LocalSet, lenL));
                outBody.Add(I(Op.LocalSet, srcL));
                outBody.Add(I(Op.LocalSet, addrL));
                Check(addrL, 0, 0, true);
                outBody.Add(I(Op.LocalGet, addrL));
                outBody.Add(I(Op.LocalGet, srcL));
                outBody.Add(I(Op.LocalGet, lenL));
            }
            outBody.Add(ins);
        }
        f.Body = outBody;
    }
}
