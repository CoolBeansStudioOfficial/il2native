#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;

using Il2Native.IL.Ir;

namespace Il2Native.IL.Cache;

/// <summary>What a lowered body refers to beyond its own instructions, as the writer knows it: every object an
/// instruction or a field of the function holds (a LowFunction, LowGlobal, LowTag, IAddress, FieldTag, TypeIdRef,
/// LowData, ...) by its symbol key, and the compile-wide numbers a body holds (source positions, inlined-call
/// scopes) by their stable parts. Filled by whoever made the requests (piece 3's SymbolLog). An object with no key
/// makes the body uncacheable (<see cref="CacheUnsupportedException"/>, not an error).</summary>
internal sealed class SymbolMap
{
    readonly Dictionary<object, SymbolKey> _keys = new(ReferenceEqualityComparer.Instance);
    public void Add(object o, SymbolKey k) => _keys[o] = k;
    public bool TryGet(object o, out SymbolKey k) => _keys.TryGetValue(o, out k);
    public int Count => _keys.Count;
    /// <summary>Instr.Pos (an index into the compile's position list) to its source file and line.</summary>
    public Func<int, (string File, int Line)>? Position;
    /// <summary>Instr.Inl (an index into LowModule.InlineScopes) to its parent scope, inlined function and position.</summary>
    public Func<int, (int Parent, LowFunction Fn, int Pos)>? InlineScope;
}

/// <summary>The reading side's counterpart of <see cref="SymbolMap"/> for what <see cref="ISymbols"/> has no request
/// for: objects by key (globals, tags, field tags, data segments, addresses of compiler tables), the compile-wide
/// numbers (positions, inlined-call scopes) and a function's table slot (an i32.const of a function's table index).
/// Implemented by the same object as ISymbols where a body needs them.</summary>
internal interface ISymbolObjects
{
    object Resolve(SymbolKey key);
    int Position(string file, int line);
    int InlineScope(int parent, LowFunction fn, int pos);
    int TableSlot(LowFunction fn);
}

/// <summary>Symbolic lowered bodies (the IR's low stage): a LowFunction's signature, variables, body and every
/// attribute lowering sets, with each reference by its symbol key, read back through the ISymbols of another compile.
/// Not written: what the module assigns later (Index, Order, TableIndex: a table slot in an i32.const is re-asked
/// through <see cref="ISymbolObjects.TableSlot"/>). Internal (not public as 4.2 writes it) because LowFunction is
/// internal to the back end.
///
/// Layout: version; name, signature; import and exports; flags and the attribute fields; the ref table (each
/// distinct object the function holds, by first appearance: structural values inline, the rest by SymbolKey); the
/// position table and the inline-scope table (the body's compile-wide numbers by stable parts, parents before
/// children); then the body: its variables, regions and blocks (each block's region, predecessors and successors),
/// and the nodes in block order (phis, then code), whose operands are earlier nodes' places (the arguments first) and
/// whose refs, positions and scopes are indices into the tables.</summary>
internal static class LoweredCodec
{
    const byte Version = 2;

    // ref table entries (part of the format)
    const byte RValType = 1, RFuncType = 2, RInts = 3, RSymbol = 5;

    // node flags
    const byte IRef = 1, IPos = 2, IInl = 4, IProbes = 8, ICause = 16, IImmSlot = 32, IImmTypeId = 64, IFloat = 128;

    // function flags
    const uint FInTable = 1, FTableRoot = 2, FObjectAlloc = 4, FRefFamily = 8, FProgramCode = 16, FLendsLines = 32,
        FNoFramePromotion = 64, FInlineHint = 128, FNoInline = 256, FNoFieldHoist = 512, FForward = 1024,
        FFrameSlots = 2048, FStableStatics = 4096, FNotByName = 8192;

    // ---- writing

    sealed class WriteTables(SymbolMap map)
    {
        public readonly SymbolMap Map = map;
        public readonly Dictionary<object, int> Refs = new(ReferenceEqualityComparer.Instance);
        public readonly List<object> RefList = [];
        public readonly Dictionary<int, int> Pos = [];
        public readonly List<int> PosList = [];
        public readonly Dictionary<int, int> Inl = [];
        public readonly List<int> InlList = [];

        public int Ref(object? o)
        {
            if (o == null) return 0;
            if (Refs.TryGetValue(o, out int i)) return i;
            // (what an entry refers to comes first, so the reader resolves in one pass)
            switch (o)
            {
                case VK: case LowSig: case int[]: break;
                default:
                    if (!Map.TryGet(o, out _)) throw new CacheUnsupportedException($"{o.GetType().Name} '{o}' has no symbol");
                    break;
            }
            RefList.Add(o);
            return Refs[o] = RefList.Count;
        }

        public int Position(int pos)
        {
            if (pos < 0) return 0;
            if (Pos.TryGetValue(pos, out int i)) return i;
            if (Map.Position == null) throw new CacheUnsupportedException("a body with source positions and no position map");
            PosList.Add(pos);
            return Pos[pos] = PosList.Count;
        }

        public int Scope(int inl)
        {
            if (inl == 0) return 0;
            if (Inl.TryGetValue(inl, out int i)) return i;
            if (Map.InlineScope == null) throw new CacheUnsupportedException("a body with inlined calls and no scope map");
            var (parent, fn, pos) = Map.InlineScope(inl);
            Scope(parent); Ref(fn); Position(pos);
            InlList.Add(inl);
            return Inl[inl] = InlList.Count;
        }
    }

    public static void Write(ref CacheWriter w, SymbolCodec s, LowFunction f, SymbolMap map)
    {
        // (the tables first, from a walk of everything the function holds; then everything in order)
        var t = new WriteTables(map);
        if (f.ForwardTo != null) t.Ref(f.ForwardTo);
        if (f.StableStatics != null) foreach (var (k, v) in f.StableStatics) { t.Ref(k); t.Ref(v); }
        f.Builder?.Finish();
        var body = f.Body;
        if (body != null)
        {
            foreach (var ins in body.Nodes()) { t.Ref(ins.X); t.Position(ins.Pos); t.Scope(ins.Scope); }
            foreach (var r in body.Regions) t.Ref(r.Tag);
        }

        w.Byte(Version);
        w.String(f.Name);
        WriteFuncType(ref w, f.Sig);
        w.String(f.ImportModule); w.String(f.ImportName);
        w.Count(f.Exports.Count);
        foreach (var e in f.Exports) w.String(e);
        uint flags = (f.InTable ? FInTable : 0) | (f.TableRoot ? FTableRoot : 0) | (f.IsObjectAlloc ? FObjectAlloc : 0)
            | (f.RefFamily ? FRefFamily : 0) | (f.ProgramCode ? FProgramCode : 0) | (f.LendsLines ? FLendsLines : 0)
            | (f.NoFramePromotion ? FNoFramePromotion : 0) | (f.InlineHint ? FInlineHint : 0) | (f.NoInline ? FNoInline : 0)
            | (f.NoFieldHoist ? FNoFieldHoist : 0) | (f.ForwardTo != null ? FForward : 0) | (f.FrameSlots != null ? FFrameSlots : 0)
            | (f.StableStatics != null ? FStableStatics : 0) | (f.NotByName ? FNotByName : 0);
        w.U32(flags);
        w.String(f.FrameName); w.String(f.Family);
        w.S32(f.FieldStoreSet);

        // ref table
        w.Count(t.RefList.Count);
        foreach (var o in t.RefList) WriteRef(ref w, s, t, o);
        // positions and scopes
        w.Count(t.PosList.Count);
        foreach (var p in t.PosList) { var (file, line) = map.Position!(p); w.String(file); w.S32(line); }
        w.Count(t.InlList.Count);
        foreach (var i in t.InlList)
        {
            var (parent, fn, pos) = map.InlineScope!(i);
            w.Count(t.Inl.GetValueOrDefault(parent)); w.Count(t.Refs[fn]); w.Count(t.Position(pos));
        }

        // the attributes that refer to the tables
        if (f.ForwardTo != null) w.Count(t.Refs[f.ForwardTo]);
        if (f.FrameSlots != null) { w.Count(f.FrameSlots.Count); foreach (var (off, size) in f.FrameSlots) { w.S32(off); w.S32(size); } }
        if (f.StableStatics != null)
        {
            w.Count(f.StableStatics.Count);
            foreach (var (k, v) in f.StableStatics) { w.Count(t.Refs[k]); w.Count(t.Ref(v)); }
        }

        // the body
        w.Byte(body == null ? (byte)0 : (byte)1);
        if (body == null) return;
        w.Count(body.Vars.Count);
        foreach (var v in body.Vars) w.Byte((byte)v.Kind);
        var ri = new Dictionary<Region, int>();
        foreach (var r in body.Regions) ri[r] = ri.Count;
        var bi = new Dictionary<Block, int>();
        foreach (var blk in body.Blocks) bi[blk] = bi.Count;
        w.Count(body.Regions.Count);
        foreach (var r in body.Regions)
        {
            w.Byte((byte)r.Kind);
            w.S32(r.Parent == null ? -1 : ri[r.Parent]);
            w.S32(r.Try == null ? -1 : ri[r.Try]);
            w.Count(t.Ref(r.Tag));
            w.Byte(r.CatchRef ? (byte)1 : (byte)0);
            w.S32(r.Kind == RegionKind.Root || r.Entry == null ? -1 : bi[r.Entry]);
        }
        var ni = new Dictionary<Node, int>();
        foreach (var a in body.Args) ni[a] = ni.Count;
        foreach (var blk in body.Blocks) { foreach (var n in blk.Phis) ni[n] = ni.Count; foreach (var n in blk.Code) ni[n] = ni.Count; }
        w.Count(body.Blocks.Count);
        foreach (var blk in body.Blocks)
        {
            w.Count(ri[blk.Region]);
            w.Count(blk.Preds.Count); foreach (var p in blk.Preds) w.Count(bi[p]);
            w.Count(blk.Succs.Count); foreach (var x in blk.Succs) w.Count(bi[x]);
            w.Count(blk.Phis.Count); w.Count(blk.Code.Count);
        }
        foreach (var blk in body.Blocks)
            foreach (var ins in (IEnumerable<Node>)[.. blk.Phis, .. blk.Code])
            {
                byte fl = 0;
                if (ins.X != null) fl |= IRef;
                if (ins.Pos >= 0) fl |= IPos;
                if (ins.Scope != 0) fl |= IInl;
                if (ins.Probes != 0) fl |= IProbes;
                if (ins.Cause != 0) fl |= ICause;
                if (ins.Op == Opc.Const && ins.Kind is VK.F32 or VK.F64) fl |= IFloat;
                // (a constant of a function's table slot or of a type id: a number of this compile, asked again on reading)
                if (ins.Op == Opc.Const && ins.X is LowFunction g && g.InTable && ins.I == g.TableIndex) fl |= IImmSlot;
                else if (ins.Op == Opc.Const && ins.X is TypeIdRef tr && ins.I == tr.Id) fl |= IImmTypeId;
                w.Byte((byte)ins.Op); w.U32((uint)ins.L); w.Byte((byte)ins.Kind); w.Byte(ins.Sub);
                w.Byte(fl);
                if ((fl & (IImmSlot | IImmTypeId)) == 0) w.S64(ins.I);
                if ((fl & IFloat) != 0) w.S64(BitConverter.DoubleToInt64Bits(ins.D));
                if ((fl & IRef) != 0) w.Count(t.Refs[ins.X!]);
                if ((fl & IPos) != 0) w.Count(t.Pos[ins.Pos]);
                if ((fl & IInl) != 0) w.Count(t.Inl[ins.Scope]);
                if ((fl & IProbes) != 0) w.U32(ins.Probes);
                if ((fl & ICause) != 0) w.String(ins.Cause <= CountRc.Causes.Count ? CountRc.Causes[ins.Cause - 1] : throw new CacheUnsupportedException($"count cause {ins.Cause}"));
                w.Count(ins.A.Length);
                foreach (var a in ins.A) w.Count(ni[a]);
            }
    }

    static void WriteRef(ref CacheWriter w, SymbolCodec s, WriteTables t, object o)
    {
        switch (o)
        {
            case VK v: w.Byte(RValType); w.Byte((byte)v); break;
            case LowSig ft: w.Byte(RFuncType); WriteFuncType(ref w, ft); break;
            case int[] a: w.Byte(RInts); w.Count(a.Length); foreach (var x in a) w.S32(x); break;
            default:
                t.Map.TryGet(o, out var k);
                w.Byte(RSymbol); Key(ref w, s, k);
                break;
        }
    }

    public static void Key(ref CacheWriter w, SymbolCodec s, SymbolKey k)
    {
        w.Byte((byte)k.Kind);
        s.WriteNullable(ref w, k.Type);
        s.WriteNullable(ref w, k.Method);
        w.String(k.Extra);
    }

    static void WriteFuncType(ref CacheWriter w, LowSig ft)
    {
        w.Count(ft.Params.Length); foreach (var p in ft.Params) w.Byte((byte)p);
        w.Count(ft.Results.Length); foreach (var r in ft.Results) w.Byte((byte)r);
    }

    // ---- reading

    public static void Read(ref CacheReader r, SymbolCodec s, ISymbols into, LowFunction f)
    {
        if (r.Byte() != Version) throw new CacheFormatException("lowered body of another format version");
        var name = r.StringNotNull();
        var type = ReadFuncType(ref r);
        var importModule = r.String(); var importName = r.String();
        int ne = r.Count(1);
        var exports = new List<string>(ne);
        for (int i = 0; i < ne; i++) exports.Add(r.StringNotNull());
        uint flags = r.U32();
        var frameName = r.String(); var family = r.String();
        int fieldStoreSet = r.S32();

        // ref table
        int nr = r.Count(1);
        var refs = new object?[nr + 1];
        for (int i = 1; i <= nr; i++) refs[i] = ReadRef(ref r, s, into, refs, i);
        object? RefAt(ref CacheReader rr, bool nullable)
        {
            int i = rr.Count();
            if (i == 0 && nullable) return null;
            if (i <= 0 || i > nr) throw new CacheFormatException($"ref {i} out of the table of {nr}");
            return refs[i];
        }
        // positions and scopes
        int np = r.Count(2);
        var pos = new int[np + 1]; pos[0] = -1;
        for (int i = 1; i <= np; i++) { var file = r.StringNotNull(); int line = r.S32(); pos[i] = Objects(into).Position(file, line); }
        int ni = r.Count(3);
        var inl = new int[ni + 1];
        for (int i = 1; i <= ni; i++)
        {
            int parent = r.Count(); if (parent >= i) throw new CacheFormatException("scope before its parent");
            var fn = RefAt(ref r, false) as LowFunction ?? throw new CacheFormatException("scope of a non-function");
            int p = r.Count(); if (p > np) throw new CacheFormatException("scope position out of range");
            inl[i] = Objects(into).InlineScope(inl[parent], fn, pos[p]);
        }

        LowFunction? forward = (flags & FForward) != 0 ? RefAt(ref r, false) as LowFunction ?? throw new CacheFormatException("forward to a non-function") : null;
        List<(int, int)>? frameSlots = null;
        if ((flags & FFrameSlots) != 0)
        {
            int n = r.Count(2);
            frameSlots = new(n);
            for (int i = 0; i < n; i++) frameSlots.Add((r.S32(), r.S32()));
        }
        Dictionary<object, object?>? stable = null;
        if ((flags & FStableStatics) != 0)
        {
            int n = r.Count(2);
            stable = new(n);
            for (int i = 0; i < n; i++) { var k = RefAt(ref r, false)!; if (!stable.TryAdd(k, RefAt(ref r, true))) throw new CacheFormatException("repeated stable static"); }
        }

        Body? body = null;
        if (r.Byte() == 1)
        {
            body = new Body { Stage = Stage.Low };
            int nv = r.Count(1);
            for (int i = 0; i < nv; i++) body.Vars.Add(new Var { Kind = ReadValType(ref r) });
            int nrg = r.Count(1);
            var regions = new Region[nrg];
            var regionInfo = new (int parent, int tr, int entry)[nrg];
            for (int i = 0; i < nrg; i++)
            {
                var rg = new Region { Kind = (RegionKind)r.Byte() };
                int parent = r.S32(), tr = r.S32();
                var tag = RefAt(ref r, true);
                rg.Tag = tag as LowTag ?? (tag == null ? null : throw new CacheFormatException("catch of a non-tag"));
                rg.CatchRef = r.Byte() == 1;
                regionInfo[i] = (parent, tr, r.S32());
                if (parent >= i || tr >= i) throw new CacheFormatException("region before its parent");
                regions[i] = rg;
                body.Regions.Add(rg);
            }
            if (nrg == 0 || regions[0].Kind != RegionKind.Root) throw new CacheFormatException("a body without its root region");
            body.Root = regions[0];
            for (int i = 0; i < nrg; i++)
            {
                var (parent, tr, _) = regionInfo[i];
                if (parent >= 0) { regions[i].Parent = regions[parent]; regions[parent].Children.Add(regions[i]); }
                if (tr >= 0) { regions[i].Try = regions[tr]; regions[tr].Handlers.Add(regions[i]); }
            }
            int nblk = r.Count(2);
            var blocks = new Block[nblk];
            for (int i = 0; i < nblk; i++) blocks[i] = new Block { Id = i };
            var shape = new (int phis, int code)[nblk];
            for (int i = 0; i < nblk; i++)
            {
                int rg = r.Count(); if (rg >= nrg) throw new CacheFormatException("block region out of range");
                blocks[i].Region = regions[rg]; regions[rg].Blocks.Add(blocks[i]);
                int np2 = r.Count(1); for (int k = 0; k < np2; k++) { int x = r.Count(); if (x >= nblk) throw new CacheFormatException("pred out of range"); blocks[i].Preds.Add(blocks[x]); }
                int ns = r.Count(1); for (int k = 0; k < ns; k++) { int x = r.Count(); if (x >= nblk) throw new CacheFormatException("succ out of range"); blocks[i].Succs.Add(blocks[x]); }
                shape[i] = (r.Count(1), r.Count(1));
                body.Blocks.Add(blocks[i]);
            }
            for (int i = 0; i < nrg; i++) if (regionInfo[i].entry >= 0) regions[i].Entry = blocks[regionInfo[i].entry];
            var nodes = new List<Node>();
            body.Args = new Node[type.Params.Length];
            for (int i = 0; i < body.Args.Length; i++) { body.Args[i] = new Node { Op = Opc.Arg, Kind = type.Params[i], I = i, Id = body.NextId(), Block = nblk > 0 ? blocks[0] : null! }; nodes.Add(body.Args[i]); }
            var operands = new List<(Node n, int[] a)>();
            for (int bix = 0; bix < nblk; bix++)
                for (int k = 0; k < shape[bix].phis + shape[bix].code; k++)
                {
                    var ins = new Node { Op = (Opc)r.Byte(), L = (LOp)r.U32(), Kind = (VK)r.Byte(), Sub = r.Byte(), Pos = -1, Block = blocks[bix], Id = body.NextId() };
                    byte fl = r.Byte();
                    if ((fl & (IImmSlot | IImmTypeId)) == 0) ins.I = r.S64();
                    if ((fl & IFloat) != 0) ins.D = BitConverter.Int64BitsToDouble(r.S64());
                    if ((fl & IRef) != 0) ins.X = RefAt(ref r, false);
                    if ((fl & IPos) != 0) { int p = r.Count(); if (p <= 0 || p > np) throw new CacheFormatException("position out of range"); ins.Pos = pos[p]; }
                    if ((fl & IInl) != 0) { int p = r.Count(); if (p <= 0 || p > ni) throw new CacheFormatException("scope out of range"); ins.Scope = inl[p]; }
                    if ((fl & IProbes) != 0) { uint p = r.U32(); if (p > ushort.MaxValue) throw new CacheFormatException("probes"); ins.Probes = (ushort)p; }
                    if ((fl & ICause) != 0) ins.Cause = CountRc.CauseOf(r.StringNotNull());
                    if ((fl & IImmSlot) != 0) ins.I = Objects(into).TableSlot(ins.X as LowFunction ?? throw new CacheFormatException("table slot of a non-function"));
                    if ((fl & IImmTypeId) != 0) ins.I = (ins.X as TypeIdRef ?? throw new CacheFormatException("type id without its type")).Id;
                    int na = r.Count(1);
                    var a = new int[na];
                    for (int j = 0; j < na; j++) a[j] = r.Count();
                    operands.Add((ins, a));
                    nodes.Add(ins);
                    if (k < shape[bix].phis) blocks[bix].Phis.Add(ins); else blocks[bix].Code.Add(ins);
                }
            foreach (var (n, a) in operands)
            {
                n.A = new Node[a.Length];
                for (int j = 0; j < a.Length; j++) n.A[j] = a[j] < nodes.Count ? nodes[a[j]] : throw new CacheFormatException("operand out of range");
            }
        }

        // (all read: only now is the function changed, so a malformed entry leaves it as it was)
        f.Name = name;
        if (!f.Sig.Equals(type)) f.Sig = type;
        f.ImportModule = importModule; f.ImportName = importName;
        f.Exports = exports;
        f.InTable |= (flags & FInTable) != 0;
        f.TableRoot = (flags & FTableRoot) != 0; f.IsObjectAlloc = (flags & FObjectAlloc) != 0;
        f.RefFamily = (flags & FRefFamily) != 0; f.ProgramCode = (flags & FProgramCode) != 0; f.LendsLines = (flags & FLendsLines) != 0;
        f.NoFramePromotion = (flags & FNoFramePromotion) != 0; f.InlineHint = (flags & FInlineHint) != 0; f.NoInline = (flags & FNoInline) != 0;
        f.NoFieldHoist = (flags & FNoFieldHoist) != 0; f.NotByName = (flags & FNotByName) != 0;
        f.FrameName = frameName; f.Family = family; f.FieldStoreSet = fieldStoreSet;
        f.ForwardTo = forward; f.FrameSlots = frameSlots; f.StableStatics = stable;
        f.Builder = null;
        f.Body = body;
        if (body != null) body.Function = f;
    }

    static ISymbolObjects Objects(ISymbols into) =>
        into as ISymbolObjects ?? throw new CacheUnsupportedException("the body needs ISymbolObjects, which the reader's ISymbols does not implement");

    static object ReadRef(ref CacheReader r, SymbolCodec s, ISymbols into, object?[] refs, int at)
    {
        object? Earlier(ref CacheReader rr)
        {
            int i = rr.Count();
            if (i >= at) throw new CacheFormatException("ref before what it refers to");
            return refs[i];
        }
        byte kind = r.Byte();
        switch (kind)
        {
            case RValType: return ReadValType(ref r);
            case RFuncType: return ReadFuncType(ref r);
            case RInts: { int n = r.Count(1); var a = new int[n]; for (int i = 0; i < n; i++) a[i] = r.S32(); return a; }
            case RSymbol: return Resolve(into, ReadKey(ref r, s));
            default: throw new CacheFormatException($"bad ref kind {kind}");
        }
    }

    public static SymbolKey ReadKey(ref CacheReader r, SymbolCodec s)
    {
        var kind = (SymbolKind)r.Byte();
        return new SymbolKey(kind, s.ReadNullableType(ref r), s.ReadNullableMethod(ref r), r.String());
    }

    /// <summary>The object a key names in the reading compile.</summary>
    public static object Resolve(ISymbols into, SymbolKey k)
    {
        static T Need<T>(T? x, string what) where T : class => x ?? throw new CacheFormatException($"symbol without its {what}");
        return k.Kind switch
        {
            SymbolKind.Function => into.Function(Need(k.Method, "method")),
            SymbolKind.Dispatch => into.Dispatch(Need(k.Method, "slot")),
            SymbolKind.TypeId => TypeIdRef.Of(into.TypeId(Need(k.Type, "type"))),
            SymbolKind.Literal => into.Literal(Need(k.Extra, "text")),
            SymbolKind.StaticAddress => into.StaticAddress(Need(k.Type, "owner"),
                int.TryParse(k.Extra, NumberStyles.Integer, CultureInfo.InvariantCulture, out int b) ? b : throw new CacheFormatException("static block")),
            SymbolKind.Generated => into.Generated(k),
            _ => Objects(into).Resolve(k),
        };
    }

    static VK ReadValType(ref CacheReader r)
    {
        byte b = r.Byte();
        var v = (VK)b;
        return v is VK.I32 or VK.I64 or VK.F32 or VK.F64 or VK.V128 or VK.Exn ? v : throw new CacheFormatException($"bad value type {b}");
    }

    static LowSig ReadFuncType(ref CacheReader r)
    {
        int np = r.Count(1); var ps = new VK[np]; for (int i = 0; i < np; i++) ps[i] = ReadValType(ref r);
        int nr = r.Count(1); var rs = new VK[nr]; for (int i = 0; i < nr; i++) rs[i] = ReadValType(ref r);
        return new LowSig(ps, rs);
    }
}
