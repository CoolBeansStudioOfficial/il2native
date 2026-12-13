#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using Internal.IL;
using Internal.TypeSystem;

namespace Il2Native.IL.Ir;

/// <summary>IL to the SSA IR: basic blocks from the branch targets and region boundaries, exception regions as a tree,
/// the evaluation stack simulated with its types checked (ECMA-335 III.1.5), and SSA built as Braun et al.'s
/// construction does (locals, arguments and the stack slots at block boundaries are its variables). IL locals and
/// arguments written inside a protected region or a finally, fault or filter are variables of their own (VarLd and
/// VarSt): an exception can leave the region between any two instructions, so their value at the handler is the one
/// last written, which no SSA value names. Every other variable keeps its try-entry value in the handlers.</summary>
public sealed partial class Importer
{
    /// <summary>IL2NATIVE_DATAFLOW_CHECK=1 (or log): a no-way branch reports itself before it traps (NoWay).</summary>
    static readonly bool s_noWayReport = Environment.GetEnvironmentVariable("IL2NATIVE_DATAFLOW_CHECK") is "1" or "log";
    /// <summary>A typed hole was lowered in a method outside the core library since the last reset (the tests' "// typed holes:" check).</summary>
    public static bool ProgramTypedHole;

    /// <summary>Environment.FailFast(string), or null.</summary>
    /// <summary>The report a no-way branch's trap makes first under IL2NATIVE_DATAFLOW_CHECK (NoWay): Environment.FailFast, called with
    /// NoWayMessage; null: none. The engine's evaluation declares it where its facts have a no-way branch (Reach/Dataflow/Skeleton.cs).</summary>
    internal static MethodDesc? NoWayReport(TypeSystemContext ctx) =>
        s_noWayReport && ctx.SystemModule.GetType("System"u8, "Environment"u8, throwIfNotFound: false) is MetadataType env ? FailFastOf(env) : null;
    internal static string NoWayMessage(MethodDesc m) => $"dataflow: no-way branch reached in {m} (IL2NATIVE_IL_DUMP shows its blocks)";

    static MethodDesc? FailFastOf(MetadataType env)
    {
        foreach (var x in env.GetMethods()) if (x.GetName() == "FailFast" && x.Signature.IsStatic && x.Signature.Length == 1 && x.Signature[0].IsString) return x;
        return null;
    }

    /// <summary>A call the format lowering may take: <c>string.Format(string, object[, object[, object]])</c>, or a library SR's
    /// <c>SR.Format</c> of that shape whose resource keys are off for good (ResourceStrings.KeysOff).</summary>
    public static bool IsFormatCall(MethodDesc m)
    {
        var sig = m.Signature;
        if (!sig.IsStatic || sig.Length is < 2 or > 4 || m.GetName() != "Format" || !sig.ReturnType.IsString || !sig[0].IsString) return false;
        for (int i = 1; i < sig.Length; i++) if (!sig[i].IsObject) return false;
        return m.OwningType is MetadataType ot && (ot.IsString || ot is Internal.TypeSystem.Ecma.EcmaType et && et.GetName() == "SR" && et.GetNamespace() == "System" && Il2Native.IL.Reach.ResourceStrings.KeysOff(et));
    }

    /// <summary>The format lowering's decision (BlockImporter.PlanFormat), for the engine's evaluation of a kept raw body.</summary>
    internal static (List<object> Pieces, bool[] Nulled, TypeDesc?[] Typed, MethodDesc Concat, MethodDesc? HoleOf, bool ByFacts)? PlanFormat<T>(TypeSystemContext ctx, string fmt, IReadOnlyList<T> args, Il2Native.IL.Reach.Val[]? known, bool optimistic) where T : IIrNode<T>
        => BlockImporter.PlanFormat(ctx, fmt, args, known, optimistic);

    /// <summary>An LdStr's I when its text is an IL literal (ldstr, or string.Empty): string.Intern's pool holds it
    /// (Lower/InternTable.cs). An LdStr the importer folds (a Type's name, a resource string, string.Format) has 0: .NET makes
    /// those strings at run time, outside the pool.</summary>
    public const long LdStrLiteral = 1;

    /// <summary>The method's exception regions, without the finally blocks that do nothing: `foreach` over a List's or a
    /// Dictionary's struct enumerator ends in `finally { enumerator.Dispose(); }` with an empty Dispose. With no region the
    /// locals written in the loop stay SSA values (the planner sees through them), and nothing runs differently: an empty
    /// finally has no effect on either pass of an exception.</summary>
    ILExceptionRegion[]? _regions;
    ILExceptionRegion[] Regions() => _regions ??= FilterRegions();
    ILExceptionRegion[] FilterRegions()
    {
        var all = _il.GetExceptionRegions();
        if (all.Length == 0) return all;
        return all.Where(r => !EmptyFinally(r)).ToArray();
    }

    bool EmptyFinally(ILExceptionRegion r)
    {
        if (r.Kind != ILExceptionRegionKind.Finally) return false;
        // (the handler is `endfinally`, or `ldloca; call instance void T::Dispose(); endfinally` of a method that is `ret`)
        var rd = new ILReader(_code, r.HandlerOffset);
        int end = r.HandlerOffset + r.HandlerLength;
        var op = rd.ReadILOpcode();
        if (op == ILOpcode.endfinally) return rd.Offset == end;
        if (op == ILOpcode.ldloca_s) rd.ReadILByte(); else if (op == ILOpcode.ldloca) rd.ReadILUInt16(); else return false;
        op = rd.ReadILOpcode();
        TypeDesc? constrained = null;
        if (op == ILOpcode.constrained) { constrained = _il.GetObject(rd.ReadILToken()) as TypeDesc; op = rd.ReadILOpcode(); if (constrained == null || !constrained.IsValueType) return false; }
        if (op != ILOpcode.call && !(op == ILOpcode.callvirt && constrained != null)) return false;
        var target = _il.GetObject(rd.ReadILToken()) as MethodDesc;
        if (rd.ReadILOpcode() != ILOpcode.endfinally || rd.Offset != end || target == null) return false;
        // (roslyn's `using`/foreach over a struct: constrained. T callvirt IDisposable.Dispose, T's own method)
        if (constrained != null)
        {
            if (!target.OwningType.IsInterface || target.HasInstantiation) return false;
            target = constrained.ResolveInterfaceMethodToVirtualMethodOnType(target);
            if (target == null || target.OwningType != constrained) return false;
        }
        if (target.Signature.IsStatic || target.Signature.Length != 0) return false;
        if (target.GetTypicalMethodDefinition() is not Internal.TypeSystem.Ecma.EcmaMethod em || em.IsPInvoke || em.IsInternalCall || em.IsAbstract || em.IsSynchronized) return false;
        if (em.HasCustomAttribute("Il2Native.Runtime", "IntrinsicAttribute") || em.HasCustomAttribute("System.Runtime.CompilerServices", "IntrinsicAttribute")) return false;
        var body = EcmaMethodIL.Create(em);
        if (body == null || body.GetExceptionRegions().Length != 0) return false;
        var b = body.GetILBytes();
        return b.Length == 1 && b[0] == (byte)ILOpcode.ret;
    }
    readonly MethodDesc _method;
    readonly MethodIL _il;
    readonly byte[] _code;
    readonly FBody _body;
    readonly TypeSystemContext _ctx;
    readonly int _nArgs, _nLocals;
    readonly TypeDesc[] _argTypes;
    readonly LocalVariableDefinition[] _locals;
    /// <summary>The block that starts at each IL offset (by offset, the code's length included; -1: none).</summary>
    int[] _blockAt = [];
    /// <summary>Each block's IL end (by block index).</summary>
    int[] _blockEnd = [];
    /// <summary>The IL variables (by number) that are VarLd/VarSt variables, with their variable index (-1: none), and those variables in
    /// the order they were given one.</summary>
    int[] _slotOf = [];
    readonly List<int> _slotVars = [];
    // SSA construction, by block index: the values of the variables written in the block (variable to node index), the phis of a block
    // not yet sealed, sealed and filled, the stack's shape at its entry, and whether it is a handler's (or a filter's) entry
    Dictionary<int, int>?[] _cur = [];
    List<(int v, int phi)>?[] _incomplete = [];
    bool[] _sealed = [], _filled = [], _handlerEntry = [];
    List<(VK k, StackType s, TypeDesc? t)>?[] _entryStack = [];
    FBlock _entry;

    /// <summary>What a whole-program analysis proved about this method's code (ImportFacts.cs): branches that go one
    /// way, static calls with a known value. Null: none.</summary>
    readonly ImportFacts? _facts;

    /// <summary>The method's body from its IL, in the flat form (Core/Ir/Flat.cs): built in an arena of the thread; the caller converts
    /// it (FlatToNodes) and releases it, or keeps it.</summary>
    public static FBody Import(MethodDesc method, MethodIL il, ImportFacts? facts = null)
    {
        // (ME-D.1: the start-up trace's last mark, the first body read from IL, once per process)
        if (s_imported == 0 && System.Threading.Interlocked.Exchange(ref s_imported, 1) == 0) Il2Native.IL.Lower.PhaseLog.Startup("first import");
        var imp = new Importer(method, il, facts);
        try { return imp.Run(); }
        catch { imp._body.Release(); throw; }
    }
    static int s_imported;

    /// <summary>(temporary, stages 3-4) The import in the Node form: the flat body converted at once (FlatToNodes), the thread's hash
    /// sequence advanced as the Node import advanced it, the flat body released.</summary>
    public static Body ImportNodes(MethodDesc method, MethodIL il, ImportFacts? facts = null) => FlatToNodes.Take(Import(method, il, facts));

    Importer(MethodDesc method, MethodIL il, ImportFacts? facts)
    {
        _method = method; _il = il; _code = il.GetILBytes(); _ctx = method.Context; _facts = facts;
        var sig = method.Signature;
        bool hasThis = !sig.IsStatic;
        _nArgs = sig.Length + (hasThis ? 1 : 0);
        _argTypes = new TypeDesc[_nArgs];
        if (hasThis) _argTypes[0] = method.OwningType.IsValueType ? method.OwningType.MakeByRefType() : method.OwningType;
        for (int i = 0; i < sig.Length; i++) _argTypes[i + (hasThis ? 1 : 0)] = sig[i];
        _locals = il.GetLocals();
        _nLocals = _locals.Length;
        _body = new FBody(method);
    }

    TypeDesc VarType(int v) => v < _nArgs ? _argTypes[v] : _locals[v - _nArgs].Type;

    FNode NewNode(Opc op, VK kind, FBlock b, params ReadOnlySpan<FNode> a)
    {
        var n = _body.NewNode(op, kind, StackType.None, argCap: a.Length);
        n.Block = b; n.Id = _body.NextId();
        if (a.Length > 0) n.A.AddRange(a);
        return n;
    }

    FBody Run()
    {
        FindBlocks();
        BuildRegions();
        FindSlots();
        LinkBlocks();
        Fill();
        RemoveTrivialPhis();
        _body.Blocks.RemoveAll(b => !_filled[b.Ix]);
        BoolThreading.Run(_body); // (a condition materialized as 0 or 1 and branched on, as a Debug build writes it: BoolThreading.cs)
        ForeachList.Run(_body); // (`foreach` over a List without its enumerator: ForeachList.cs)
        foreach (var b in _body.Blocks) b.Region.Blocks.Add(b);
        var blocks = _body.Blocks;
        for (int i = 0; i < blocks.Count; i++) { var bk = blocks[i]; bk.Id = i; }
        Il2Native.IL.Memory.Idioms.Apply(_body);
        return _body;
    }

    // ---------------------------------------------------------------- blocks

    static bool IsBranch(ILOpcode op) => op is >= ILOpcode.br_s and <= ILOpcode.blt_un or ILOpcode.leave or ILOpcode.leave_s;
    static bool EndsBlock(ILOpcode op) => IsBranch(op) || op is ILOpcode.switch_ or ILOpcode.ret or ILOpcode.throw_ or ILOpcode.rethrow
        or ILOpcode.endfinally or ILOpcode.endfilter or ILOpcode.jmp;

    FBlock BlockAt(int off)
    {
        if ((uint)off > (uint)_code.Length) throw new InvalidProgramException($"{_method}: a branch or region at {off:x} out of the method");
        if (_blockAt[off] < 0) _blockAt[off] = _body.NewBlock(0, off, default).Ix;
        return _body.Block(_blockAt[off]);
    }

    /// <summary>The block that starts at an offset (KeyNotFoundException: none, as the offsets' map gave it).</summary>
    FBlock At(int off) => (uint)off < (uint)_blockAt.Length && _blockAt[off] >= 0 ? _body.Block(_blockAt[off]) : throw new KeyNotFoundException($"{_method}: no block at {off:x}");
    bool HasBlockAt(int off) => (uint)off < (uint)_blockAt.Length && _blockAt[off] >= 0;

    void FindBlocks()
    {
        _blockAt = new int[_code.Length + 1];
        Array.Fill(_blockAt, -1);
        BlockAt(0);
        foreach (var r in Regions())
        {
            BlockAt(r.TryOffset); BlockAt(r.TryOffset + r.TryLength); BlockAt(r.HandlerOffset); BlockAt(r.HandlerOffset + r.HandlerLength);
            if (r.Kind == ILExceptionRegionKind.Filter) BlockAt(r.FilterOffset);
        }
        var rd = new ILReader(_code);
        while (rd.HasNext)
        {
            var op = rd.ReadILOpcode();
            if (IsBranch(op)) BlockAt(rd.ReadBranchDestination(op));
            else if (op == ILOpcode.switch_)
            {
                uint n = rd.ReadILUInt32();
                int baseOff = rd.Offset + (int)n * 4;
                for (uint i = 0; i < n; i++) BlockAt(baseOff + (int)rd.ReadILUInt32());
            }
            else rd.Skip(op);
            if (EndsBlock(op) && rd.HasNext) BlockAt(rd.Offset);
        }
        // (a block at the code's end is made, and dropped: no code starts there)
        _blockAt[_code.Length] = -1;
        _entry = _body.NewBlock(0, -1, default);
        int nb = _body.BlockCount;
        _blockEnd = new int[nb];
        _cur = new Dictionary<int, int>?[nb];
        _incomplete = new List<(int, int)>?[nb];
        _sealed = new bool[nb]; _filled = new bool[nb]; _handlerEntry = new bool[nb];
        _entryStack = new List<(VK, StackType, TypeDesc?)>?[nb];
        var blocks = _body.Blocks;
        blocks.Add(_entry);
        int last = -1;
        for (int off = 0; off < _code.Length; off++)
        {
            if (_blockAt[off] < 0) continue;
            if (last >= 0) _blockEnd[_blockAt[last]] = off;
            last = off;
            blocks.Add(_body.Block(_blockAt[off]));
        }
        if (last >= 0) _blockEnd[_blockAt[last]] = _code.Length;
    }

    // ---------------------------------------------------------------- regions

    void BuildRegions()
    {
        var root = _body.NewRegion(RegionKind.Root);
        root.Start = 0; root.End = _code.Length;
        _body.Root = root;
        var all = new List<FRegion>();
        var tries = new Dictionary<(int, int), FRegion>();
        foreach (var c in Regions())
        {
            if (!tries.TryGetValue((c.TryOffset, c.TryLength), out var t))
            {
                t = _body.NewRegion(RegionKind.Try);
                t.Start = c.TryOffset; t.End = c.TryOffset + c.TryLength;
                tries[(c.TryOffset, c.TryLength)] = t;
                all.Add(t);
            }
            var h = _body.NewRegion(c.Kind switch
            {
                ILExceptionRegionKind.Catch => RegionKind.Catch, ILExceptionRegionKind.Filter => RegionKind.Catch,
                ILExceptionRegionKind.Finally => RegionKind.Finally, _ => RegionKind.Fault,
            });
            h.Start = c.HandlerOffset; h.End = c.HandlerOffset + c.HandlerLength; h.Try = t;
            if (c.Kind == ILExceptionRegionKind.Catch) h.CatchType = (TypeDesc)_il.GetObject(c.ClassToken);
            t.Handlers.Add(h);
            all.Add(h);
            if (c.Kind == ILExceptionRegionKind.Filter)
            {
                var f = _body.NewRegion(RegionKind.Filter);
                f.Start = c.FilterOffset; f.End = c.HandlerOffset; f.Try = t;
                h.Filter = f;
                all.Add(f);
            }
        }
        // nesting by containment: outer (earlier start, longer) first
        all.Sort((a, b) => a.Start != b.Start ? a.Start.CompareTo(b.Start) : (b.End - b.Start).CompareTo(a.End - a.Start));
        var stack = new List<FRegion> { root };
        foreach (var r in all)
        {
            while (!(stack[^1].Start <= r.Start && r.End <= stack[^1].End)) stack.RemoveAt(stack.Count - 1);
            if (r.End > stack[^1].End) throw new InvalidProgramException($"{_method}: exception regions overlap");
            r.Parent = stack[^1];
            stack[^1].Children.Add(r);
            stack.Add(r);
        }
        var regions = _body.Regions;
        regions.Add(root);
        foreach (var r in all) regions.Add(r);
        _entry.Region = root;
        foreach (var b in _body.Blocks) if (b != _entry) b.Region = Innermost(b.ILStart);
        foreach (var r in all)
        {
            r.Entry = At(r.Start);
            if (r.Entry.Region != r && !r.Contains(r.Entry.Region)) throw new InvalidProgramException($"{_method}: region at {r.Start:x} has no entry");
        }
        foreach (var r in all) if (r.IsHandler || r.Kind == RegionKind.Filter) _handlerEntry[r.Entry.Ix] = true;
    }

    FRegion Innermost(int off)
    {
        var r = _body.Root;
        for (bool deeper = true; deeper;)
        {
            deeper = false;
            foreach (var c in r.Children) if (c.Start <= off && off < c.End) { r = c; deeper = true; break; }
        }
        return r;
    }

    /// <summary>A variable of the body for the IL variable v (the next index), recorded as its slot.</summary>
    int NewSlot(int v, VK kind, TypeDesc t)
    {
        int si = _body.VarCount;
        _body.NewVar(kind, t);
        _slotOf[v] = si;
        _slotVars.Add(v);
        return si;
    }

    /// <summary>The variables that cannot be SSA values: written inside a try body (an exception can leave it between
    /// any two of its instructions) or inside a finally, fault or filter (they run on paths SSA does not see).</summary>
    void FindSlots()
    {
        _slotOf = new int[_nArgs + _nLocals];
        Array.Fill(_slotOf, -1);
        // struct locals and arguments are variables (in the frame; an argument in the caller's copy)
        for (int v = 0; v < _nArgs + _nLocals; v++)
        {
            if (!Kinds.IsStruct(VarType(v))) continue;
            var x = _body.Var(NewSlot(v, VK.Struct, VarType(v)));
            x.InFrame = v >= _nArgs; x.ArgIndex = v < _nArgs ? v : -1;
        }
        var rd = new ILReader(_code);
        while (rd.HasNext)
        {
            int at = rd.Offset;
            var op = rd.ReadILOpcode();
            int v = -1;
            bool addr = false;
            switch (op)
            {
                case ILOpcode.stloc_0: case ILOpcode.stloc_1: case ILOpcode.stloc_2: case ILOpcode.stloc_3: v = _nArgs + (op - ILOpcode.stloc_0); break;
                case ILOpcode.stloc_s: v = _nArgs + rd.ReadILByte(); break;
                case ILOpcode.stloc: v = _nArgs + rd.ReadILUInt16(); break;
                case ILOpcode.starg_s: v = rd.ReadILByte(); break;
                case ILOpcode.starg: v = rd.ReadILUInt16(); break;
                case ILOpcode.ldloca_s: v = _nArgs + rd.ReadILByte(); addr = true; break;
                case ILOpcode.ldloca: v = _nArgs + rd.ReadILUInt16(); addr = true; break;
                case ILOpcode.ldarga_s: v = rd.ReadILByte(); addr = true; break;
                case ILOpcode.ldarga: v = rd.ReadILUInt16(); addr = true; break;
                default: rd.Skip(op); break;
            }
            if (v < 0) continue;
            if (addr)
            {
                int si = SlotOf(v);
                if (si < 0) si = NewSlot(v, Kinds.Of(VarType(v)), VarType(v));
                if (_body.Var(si).ArgIndex < 0) _body.Var(si).InFrame = true;
                continue;
            }
            bool protectedWrite = false;
            for (var r = Innermost(at); !r.IsNull; r = r.Parent)
                if (r.Kind is RegionKind.Try or RegionKind.Finally or RegionKind.Fault or RegionKind.Filter) { protectedWrite = true; break; }
            if (protectedWrite && SlotOf(v) < 0) NewSlot(v, Kinds.Of(VarType(v)), VarType(v));
        }
        // il-runtime: what a filter uses is in the frame (the filter runs as a function of its own: FilterSlots.cs)
        FilterSlots();
        // il-runtime: a pinned local holds its object (Pinning.cs)
        PinSlots();
    }

    /// <summary>The variable index of IL variable v (-1: an SSA value). An index out of the IL's variables is the dictionary's miss
    /// (KeyNotFoundException where it is read as a slot), as before.</summary>
    int SlotOf(int v) => (uint)v < (uint)_slotOf.Length ? _slotOf[v] : -1;

    // ---------------------------------------------------------------- the control flow graph

    void LinkBlocks()
    {
        static void Edge(FBlock a, FBlock b) { a.Succs.Add(b); b.Preds.Add(a); }
        Edge(_entry, At(0));
        for (int off = 0; off < _code.Length; off++)
        {
            if (_blockAt[off] < 0) continue;
            var b = _body.Block(_blockAt[off]);
            var rd = new ILReader(_code, b.ILStart);
            int end = _blockEnd[b.Ix];
            ILOpcode last = ILOpcode.nop;
            int lastAt = b.ILStart;
            int prevAt = -1;
            while (rd.Offset < end) { prevAt = lastAt; lastAt = rd.Offset; last = rd.ReadILOpcode(); rd.Skip(last); }
            rd.Seek(lastAt);
            rd.ReadILOpcode();
            // (a conditional branch or switch the facts decided: only the way taken)
            if ((IsBranch(last) && last is not (ILOpcode.br or ILOpcode.br_s or ILOpcode.leave or ILOpcode.leave_s) || last == ILOpcode.switch_)
                && _facts?.BranchTo.TryGetValue(b.ILStart, out int to) == true && (to == ImportFacts.NoWay || HasBlockAt(to)))
            {
                // (ImportFacts.NoWay: neither way yet, the block ends in a trap)
                if (to != ImportFacts.NoWay) Edge(b, At(to));
            }
            else if (IsBranch(last))
            {
                var t = At(rd.ReadBranchDestination(last));
                if (last is ILOpcode.br or ILOpcode.br_s or ILOpcode.leave or ILOpcode.leave_s) Edge(b, t);
                else if (last is ILOpcode.brtrue or ILOpcode.brtrue_s or ILOpcode.brfalse or ILOpcode.brfalse_s && prevAt >= b.ILStart && ConstantCallAt(prevAt) is long c)
                {
                    // a branch on a constant getter (IsSupported, IsHardwareAccelerated: CoreLib's substitutions): the
                    // other way is never compiled
                    bool taken = (c != 0) == (last is ILOpcode.brtrue or ILOpcode.brtrue_s);
                    Edge(b, taken ? t : At(end));
                }
                else if (last is ILOpcode.brtrue or ILOpcode.brtrue_s or ILOpcode.brfalse or ILOpcode.brfalse_s && prevAt >= b.ILStart && NonNullBoxAt(prevAt))
                    // a branch on the box of a value type that is not a Nullable: never null (BoxFolds.cs)
                    Edge(b, last is ILOpcode.brtrue or ILOpcode.brtrue_s ? t : At(end));
                else { Edge(b, t); Edge(b, At(end)); }
            }
            else if (last == ILOpcode.switch_)
            {
                uint n = rd.ReadILUInt32();
                int baseOff = rd.Offset + (int)n * 4;
                for (uint i = 0; i < n; i++) Edge(b, At(baseOff + (int)rd.ReadILUInt32()));
                Edge(b, At(end));
            }
            else if (!EndsBlock(last))
            {
                if (end >= _code.Length) throw new InvalidProgramException($"{_method}: control falls off the end of the method");
                Edge(b, At(end));
            }
        }
    }

    MethodIL? _rdIl;
    bool _rdTried;

    /// <summary>For a method of a canonical template: the runtime-determined form of what an IL token names, when it differs (it names a type argument of the
    /// template), as an index for Node.I (RdRegistry); else 0.</summary>
    internal int RdIndexOf(int token)
    {
        if (!_rdTried)
        {
            _rdTried = true;
            bool universal = false;
            UniversalTemplateHook(_method.OwningType, ref universal);
            if ((Il2Native.IL.Types.IlContext.IsCanonTemplate(_method.OwningType) || universal || Il2Native.IL.Types.IlContext.IsCanonStruct(_method.OwningType) || _method.HasInstantiation && _method.IsCanonicalMethod(CanonicalFormKind.Any)) && !_method.IsGenericMethodDefinition && _method.GetTypicalMethodDefinition() is Internal.TypeSystem.Ecma.EcmaMethod em
                && Internal.IL.EcmaMethodIL.Create(em) is { } typicalIl)
                _rdIl = new InstantiatedMethodIL(_method.GetSharedRuntimeFormMethodTarget(), typicalIl);
        }
        if (_rdIl == null) return 0;
        var o = _rdIl.GetObject(token);
        if (o is MethodDesc { HasInstantiation: true } gm)
        {
            bool any = gm.OwningType.IsRuntimeDeterminedSubtype;
            for (int i = 0; i < gm.Instantiation.Length; i++) any |= gm.Instantiation[i].IsRuntimeDeterminedSubtype;
            return any ? RdRegistry.Add(o) : 0;
        }
        return o is TypeDesc { IsRuntimeDeterminedSubtype: true } or MethodDesc { OwningType.IsRuntimeDeterminedSubtype: true } or FieldDesc { OwningType.IsRuntimeDeterminedSubtype: true } ? RdRegistry.Add(o) : 0;
    }

    /// <summary>In shared code, a callee whose owner or instantiation is partly canonical (Span&lt;Holder&lt;__Canon&gt;&gt;.get_Item) is the canonical form's (Span&lt;__Canon&gt;'s), as NativeAOT's
    /// dependency graph keys on canonical forms; the lookups keep the runtime-determined form.</summary>
    internal MethodDesc CanonicalCallee(MethodDesc m)
    {
        if (_rdIl == null || m.IsGenericMethodDefinition || !m.IsCanonicalMethod(CanonicalFormKind.Any)) return m;
        MethodDesc? universal = null;
        UniversalCalleeHook(m, ref universal);
        if (universal != null) return universal;
        var c = m.GetCanonMethodTarget(CanonicalFormKind.Specific);
        return c;
    }

    /// <summary>Universal shared code: whether t is a universal template, whose bodies get
    /// runtime-determined lookups as a __Canon template's do. No implementation yet: never set.</summary>
    partial void UniversalTemplateHook(TypeDesc t, ref bool yes);
    /// <summary>In universal code, the callee with each argument canonicalized on its own, keeping __UniversalCanon
    /// (KeyValuePair&lt;__UniversalCanon,int&gt;); set only when m holds __UniversalCanon. No implementation yet: never set.</summary>
    partial void UniversalCalleeHook(MethodDesc m, ref MethodDesc? callee);

    /// <summary>The value of a call at this offset to a constant getter, or null.</summary>
    long? ConstantCallAt(int at)
    {
        var rd = new ILReader(_code, at);
        if (rd.ReadILOpcode() != ILOpcode.call) return null;
        return _il.GetObject(rd.ReadILToken()) is MethodDesc m ? ConstantGetter(m) : null;
    }

    /// <summary>A static method of no arguments whose body is a constant and ret (what a substitution makes of a feature
    /// switch, IsSupported, IsHardwareAccelerated), on a type whose initializer such a call cannot start: its value.</summary>
    public static long? ConstantGetter(MethodDesc m)
    {
        if (GenericTypeQuery(m) is long gq) return gq;
        if (!m.Signature.IsStatic || m.Signature.Length != 0 || m.HasInstantiation && m.IsCanonicalMethod(CanonicalFormKind.Any)) return null;
        if (Constants.OfIntrinsic(m) is long k) return k;
        if (Constants.Known(m) is long kn) return kn;
        if (!(m.Signature.ReturnType.IsWellKnownType(WellKnownType.Boolean) || m.Signature.ReturnType.IsWellKnownType(WellKnownType.Int32))) return null;
        if (m.OwningType is MetadataType ot && ot.HasStaticConstructor && !ot.IsBeforeFieldInit) return null;
        if (m.GetTypicalMethodDefinition() is not Internal.TypeSystem.Ecma.EcmaMethod em || em.IsPInvoke || em.IsInternalCall || em.IsAbstract) return null;
        if (em.HasCustomAttribute("Il2Native.Runtime", "IntrinsicAttribute")) return null;
        var il = Internal.IL.EcmaMethodIL.Create(em);
        if (il == null) return null;
        var b = il.GetILBytes();
        if (b.Length == 2 && b[1] == (byte)ILOpcode.ret && b[0] >= (byte)ILOpcode.ldc_i4_m1 && b[0] <= (byte)ILOpcode.ldc_i4_8) return b[0] - (byte)ILOpcode.ldc_i4_0;
        if (b.Length == 3 && b[0] == (byte)ILOpcode.ldc_i4_s && b[2] == (byte)ILOpcode.ret) return (sbyte)b[1];
        return null;
    }

    /// <summary>RuntimeHelpers.IsReferenceOrContainsReferences&lt;T&gt;() and IsBitwiseEquatable&lt;T&gt;() of a type
    /// argument the instantiation fixes: the value lowering gives them (Lower/Runtime2.cs's upstream intrinsics), known
    /// at import, so the branch they guard (Span's ThrowArgument_TypeContainsReferences, for one) is not imported, as the
    /// JIT and NativeAOT fold them.</summary>
    static long? GenericTypeQuery(MethodDesc m)
    {
        if (!m.HasInstantiation || m.Instantiation.Length != 1 || m.Signature.Length != 0 || !m.Signature.IsStatic) return null;
        if (m.OwningType is not MetadataType ot || ot.GetName() != "RuntimeHelpers" || ot.GetNamespace() != "System.Runtime.CompilerServices") return null;
        var t = m.Instantiation[0];
        if (t.IsCanonicalSubtype(CanonicalFormKind.Any) || t.IsGenericParameter || t.ContainsSignatureVariables(treatGenericParameterLikeSignatureVariable: true)) return null;
        return m.GetName() switch
        {
            "IsReferenceOrContainsReferences" => Kinds.Counted(t) ? 1 : 0,
            "IsBitwiseEquatable" => (t.IsPrimitive || t.IsEnum || t.IsPointer) && t.Category is not (TypeFlags.Single or TypeFlags.Double) ? 1 : 0,
            _ => null,
        };
    }

    /// <summary>Reverse postorder over the flow edges, with each handler entered from its try's entry.</summary>
    List<FBlock> Order()
    {
        var handlerEdges = new List<FBlock>?[_body.BlockCount];
        foreach (var r in _body.Regions)
        {
            if (!(r.IsHandler || r.Kind == RegionKind.Filter)) continue;
            var from = r.Try.Entry;
            var l = handlerEdges[from.Ix] ??= [];
            l.Add(r.Kind == RegionKind.Catch && !r.Filter.IsNull ? r.Filter.Entry : r.Entry);
            if (!r.Filter.IsNull) l.Add(r.Entry);
        }
        var seen = new bool[_body.BlockCount];
        var post = new List<FBlock>();
        var stack = new Stack<(FBlock b, int i)>();
        stack.Push((_entry, 0)); seen[_entry.Ix] = true;
        while (stack.Count > 0)
        {
            var (b, i) = stack.Pop();
            var succs = b.Succs;
            int ns = succs.Count, nh = handlerEdges[b.Ix]?.Count ?? 0;
            if (i < ns + nh)
            {
                stack.Push((b, i + 1));
                var s = i < ns ? succs[i] : handlerEdges[b.Ix]![i - ns];
                if (!seen[s.Ix]) { seen[s.Ix] = true; stack.Push((s, 0)); }
            }
            else post.Add(b);
        }
        post.Reverse();
        return post;
    }

    // ---------------------------------------------------------------- SSA

    int StackVar(int i) => _nArgs + _nLocals + i;

    VK KindOfVar(int v, FBlock b, out StackType st, out TypeDesc? t)
    {
        if (v < _nArgs + _nLocals) { t = VarType(v); st = Kinds.StackOf(t); return Kinds.Of(t); }
        var e = (_entryStack[b.Ix] ?? throw new KeyNotFoundException($"{_method}: no stack at {b}"))[v - _nArgs - _nLocals];
        st = e.s; t = e.t; return e.k;
    }

    void Write(int v, FBlock b, FNode n) => (_cur[b.Ix] ??= Pool.Rent())[v] = n.Ix;

    /// <summary>The value variable v has at the end of block b as written there (default: none).</summary>
    FNode Current(int v, FBlock b) => _cur[b.Ix] is { } d && d.TryGetValue(v, out int n) ? _body.Node(n) : default;

    FNode Read(int v, FBlock b)
    {
        var n = Current(v, b);
        return n.IsNull ? ReadRec(v, b) : n;
    }

    FNode ReadRec(int v, FBlock b)
    {
        FNode val;
        if (_handlerEntry[b.Ix])
        {
            // a handler sees what its try saw on entry (nothing it reads is written inside the try: FindSlots)
            FRegion r = default;
            foreach (var x in _body.Regions) if (x.Entry == b && (x.IsHandler || x.Kind == RegionKind.Filter)) { r = x; break; }
            if (r.IsNull) throw new InvalidOperationException("Sequence contains no matching element");
            val = Read(v, r.Try.Entry);
        }
        else if (b == _entry) val = Initial(v);
        else if (!_sealed[b.Ix])
        {
            val = NewPhi(v, b);
            (_incomplete[b.Ix] ??= []).Add((v, val.Ix));
        }
        else if (b.Preds.Count == 1) val = Read(v, b.Preds[0]);
        else
        {
            val = NewPhi(v, b);
            Write(v, b, val);
            AddPhiOperands(v, val);
        }
        Write(v, b, val);
        return val;
    }

    FNode NewPhi(int v, FBlock b)
    {
        var k = KindOfVar(v, b, out var st, out var t);
        var phi = NewNode(Opc.Phi, k, b);
        phi.SType = st; phi.Type = t;
        b.Phis.Add(phi);
        return phi;
    }

    void AddPhiOperands(int v, FNode phi)
    {
        var b = phi.Block;
        var preds = b.Preds;
        var a = new FNode[preds.Count];
        for (int i = 0; i < a.Length; i++) a[i] = _filled[preds[i].Ix] || preds[i] == _entry ? Read(v, preds[i]) : default;
        phi.SetArgs(a);
    }

    int[]? _initial;
    FNode Initial(int v)
    {
        _initial ??= Fill(new int[_nArgs + _nLocals], -1);
        if ((uint)v < (uint)_initial.Length && _initial[v] >= 0) return _body.Node(_initial[v]);
        FNode n;
        if (v < _nArgs) n = _body.Args[v];
        else if (v < _nArgs + _nLocals) n = Zero(VarType(v), _entry);
        else throw new InvalidProgramException($"{_method}: a stack slot read on entry");
        _initial[v] = n.Ix;
        return n;
    }

    static int[] Fill(int[] a, int x) { Array.Fill(a, x); return a; }

    FNode Zero(TypeDesc t, FBlock b)
    {
        var k = Kinds.Of(t);
        var n = NewNode(k == VK.Ref ? Opc.LdNull : Opc.Const, k, b);
        n.SType = Kinds.StackOf(t); n.Type = t;
        b.Code.Insert(0, n);
        return n;
    }

    void Seal(FBlock b)
    {
        if (_sealed[b.Ix]) return;
        _sealed[b.Ix] = true;
        if (_incomplete[b.Ix] is { } l)
        {
            _incomplete[b.Ix] = null;
            foreach (var (v, phi) in l) AddPhiOperands(v, _body.Node(phi));
        }
    }

    void RemoveTrivialPhis()
    {
        var replaced = Fill(new int[_body.NodeCount], -1);
        int Resolve(int n) { while (n >= 0 && replaced[n] >= 0) n = replaced[n]; return n; }
        for (bool changed = true; changed;)
        {
            changed = false;
            foreach (var b in _body.Blocks)
                foreach (var phi in b.Phis.ToArray())
                {
                    if (replaced[phi.Ix] >= 0) continue;
                    int same = -1;
                    bool trivial = true;
                    foreach (int a0 in phi.A.Ixs)
                    {
                        if (a0 < 0) continue;
                        int a = Resolve(a0);
                        if (a == phi.Ix || a == same) continue;
                        if (same >= 0) { trivial = false; break; }
                        same = a;
                    }
                    if (trivial && same >= 0) { replaced[phi.Ix] = same; b.Phis.Remove(phi); changed = true; }
                }
        }
        foreach (var b in _body.Blocks)
        {
            foreach (var n in b.Phis) ResolveArgs(n, replaced);
            foreach (var n in b.Code) ResolveArgs(n, replaced);
        }
        // (the maps of the blocks go back to the pool: nothing reads them after the phis are settled)
        for (int i = 0; i < _cur.Length; i++) if (_cur[i] is { } d) { _cur[i] = null; Pool.Return(d); }

        void ResolveArgs(FNode n, int[] replaced)
        {
            var a = n.A;
            for (int i = 0, c = a.Count; i < c; i++)
            {
                int x = a.Ixs[i];
                if (x < 0 || replaced[x] < 0) continue;
                a[i] = _body.Node(Resolve(x));
            }
        }
    }

    /// <summary>The maps of variables to values, reused across the imports of a thread.</summary>
    static class Pool
    {
        [ThreadStatic] static Stack<Dictionary<int, int>>? t_free;
        public static Dictionary<int, int> Rent() => t_free is { Count: > 0 } s ? s.Pop() : new Dictionary<int, int>();
        public static void Return(Dictionary<int, int> d) { if (d.Count > 1024) return; d.Clear(); (t_free ??= new()).Push(d); }
    }

    // ---------------------------------------------------------------- filling the blocks

    void Fill()
    {
        // the arguments: values of the entry block
        var args = _body.Args;
        for (int i = 0; i < _nArgs; i++)
        {
            var t = _argTypes[i];
            // (a struct argument is the address of the caller's copy)
            var a = NewNode(Opc.Arg, Kinds.Of(t) == VK.Struct ? VK.Ptr : Kinds.Of(t), _entry);
            a.I = i; a.Type = t; a.SType = Kinds.StackOf(t);
            args.Add(a);
            _entry.Code.Add(a);
        }
        // slot variables start with their argument's value
        foreach (int v in _slotVars)
        {
            int slot = _slotOf[v];
            if (v < _nArgs && _body.Var(slot).ArgIndex < 0) { var st = NewNode(Opc.VarSt, VK.Void, _entry, args[v]); st.I = slot; _entry.Code.Add(st); }
        }
        var br = NewNode(Opc.Br, VK.Void, _entry);
        _entry.Code.Add(br);
        _filled[_entry.Ix] = true; _sealed[_entry.Ix] = true;
        var order = Order();
        var reachable = new bool[_body.BlockCount];
        foreach (var b in order) reachable[b.Ix] = true;
        foreach (var b in _body.Blocks) b.Preds.RemoveAll(p => !reachable[p.Ix]);
        foreach (var b in order)
        {
            if (b == _entry) continue;
            if (AllFilled(b.Preds)) Seal(b);
            FillBlock(b);
            _filled[b.Ix] = true;
            foreach (var s in b.Succs) if (AllFilled(s.Preds)) Seal(s);
        }
        foreach (var b in order) Seal(b);
    }

    bool AllFilled(FList<FBlock> l)
    {
        foreach (int p in l.Ixs) if (!_filled[p]) return false;
        return true;
    }

    void FillBlock(FBlock b)
    {
        var stack = new List<FNode>();
        var reg = b.Region;
        if (_handlerEntry[b.Ix] && reg.Entry == b && reg.Kind is RegionKind.Catch or RegionKind.Filter)
        {
            var cv = NewNode(Opc.CatchVal, VK.Ref, b);
            cv.Type = reg.CatchType ?? _ctx.GetWellKnownType(WellKnownType.Object);
            cv.SType = StackType.ObjRef;
            b.Code.Add(cv);
            stack.Add(cv);
        }
        else if (_entryStack[b.Ix] is { } shape)
            for (int i = 0; i < shape.Count; i++) stack.Add(Read(StackVar(i), b));
        new BlockImporter(this, b, stack).Run();
    }

    /// <summary>The stack at a block's end, handed to its successors as the stack variables.</summary>
    void EndStack(FBlock b, List<FNode> stack, FList<FBlock> succs)
    {
        // (stack slots that meet a wider kind at a join: int32 with native int, float32 with float64, widened first,
        // MergeWidening)
        WidenAtJoins(b, stack, succs);
        for (int i = 0; i < stack.Count; i++) Write(StackVar(i), b, stack[i]);
        foreach (var s in succs)
        {
            var shape = new List<(VK Kind, StackType SType, TypeDesc? Type)>(stack.Count);
            foreach (var n in stack) shape.Add((n.Kind, n.SType, n.Type));
            if (_entryStack[s.Ix] is { } have)
            {
                if (have.Count != shape.Count) throw new InvalidProgramException($"{_method}: stack depths differ at IL_{s.ILStart:x4}");
                for (int i = 0; i < shape.Count; i++)
                {
                    if (have[i].k != shape[i].Kind) throw new InvalidProgramException($"{_method}: stack types differ at IL_{s.ILStart:x4}: {have[i].k} and {shape[i].Kind}");
                    // (a join of two references: their common type is not tracked; object is safe)
                    if (have[i].t != shape[i].Type) have[i] = (have[i].k, have[i].s, have[i].k == VK.Ref ? _ctx.GetWellKnownType(WellKnownType.Object) : have[i].t);
                }
            }
            else _entryStack[s.Ix] = shape;
        }
    }

    /// <summary>The kind two stack slots merge to at a join (ECMA-335 III.1.8.1.3, and as CoreCLR's importer merges them:
    /// int32 with native int is native int; F is one stack type, float32 with float64 is float64), or none.</summary>
    static VK? MergeWidening(VK a, VK b) => (a, b) switch
    {
        (VK.I32, VK.Ptr) or (VK.Ptr, VK.I32) => VK.Ptr,
        (VK.F32, VK.F64) or (VK.F64, VK.F32) => VK.F64,
        _ => null,
    };

    static (StackType s, TypeDesc t) WideOf(VK k, TypeSystemContext ctx) => k == VK.Ptr
        ? (StackType.NativeInt, ctx.GetWellKnownType(WellKnownType.IntPtr))
        : (StackType.Float, ctx.GetWellKnownType(WellKnownType.Double));

    /// <summary>A conversion of v to the wider kind, in block b (before its terminator when it has one).</summary>
    FNode Widened(FBlock b, FNode v, VK to, bool beforeLast)
    {
        var (st, t) = WideOf(to, _ctx);
        var n = NewNode(Opc.Conv, to, b, v);
        n.Sub = (byte)to; n.SType = st; n.Type = t; n.ILOffset = v.ILOffset;
        var code = b.Code;
        if (beforeLast && code.Count > 0) code.Insert(code.Count - 1, n); else code.Add(n);
        return n;
    }

    /// <summary>Before b hands its stack to its successors: a slot whose kind differs from what another predecessor gave a
    /// successor, the two merging to a wider kind (MergeWidening), is widened here; where the other predecessors gave the
    /// narrower one, their values are widened at their ends (the successor not yet filled: nothing has read them).</summary>
    void WidenAtJoins(FBlock b, List<FNode> stack, FList<FBlock> succs)
    {
        foreach (var s in succs)
        {
            if (_entryStack[s.Ix] is not { } have || have.Count != stack.Count) continue;
            for (int i = 0; i < stack.Count; i++)
            {
                if (have[i].k == stack[i].Kind || MergeWidening(have[i].k, stack[i].Kind) is not VK wide) continue;
                if (stack[i].Kind != wide) stack[i] = Widened(b, stack[i], wide, beforeLast: false);
                if (have[i].k == wide) continue;
                // (the predecessors that gave the narrower slot: filled before b, s not yet; each hands its stack to s alone,
                // or to successors not yet filled whose slot is the same narrow kind, widened with it)
                if (_filled[s.Ix]) continue;
                var writers = new List<FBlock>();
                foreach (var p in s.Preds)
                    if (p != b && _filled[p.Ix] && _cur[p.Ix] is { } d && d.ContainsKey(StackVar(i)) && !writers.Contains(p)) writers.Add(p);
                bool ok = true;
                foreach (var p in writers)
                    foreach (var o in p.Succs)
                        if (o != s && (_filled[o.Ix] || _entryStack[o.Ix] is not { } oh || oh.Count <= i || oh[i].k != have[i].k)) ok = false;
                if (!ok) continue;
                var (wst, wt) = WideOf(wide, _ctx);
                foreach (var p in writers)
                {
                    Write(StackVar(i), p, Widened(p, Current(StackVar(i), p), wide, beforeLast: true));
                    foreach (var o in p.Succs) { var oh = _entryStack[o.Ix]!; oh[i] = (wide, wst, wt); }
                }
                have[i] = (wide, wst, wt);
            }
        }
    }

    // ---------------------------------------------------------------- one block's instructions

    sealed partial class BlockImporter
    {
        readonly Importer I;
        readonly FBlock B;
        readonly List<FNode> S;
        readonly TypeSystemContext Ctx;
        TypeDesc? _constrained;
        /// <summary>readonly. before an ldelema: the address is not written through, so no exact-type check.</summary>
        bool _readonly, _volatile;

        public BlockImporter(Importer imp, FBlock b, List<FNode> stack) { I = imp; B = b; S = stack; Ctx = imp._ctx; }

        FNode Pop()
        {
            if (S.Count == 0) throw new InvalidProgramException($"{I._method}: stack underflow at IL_{_at:x4}");
            var n = S[^1]; S.RemoveAt(S.Count - 1); return n;
        }
        void Push(FNode n) => S.Add(n);
        /// <summary>A typeof a fold consumed: removed when nothing else uses it (it is pure; left in, it was a
        /// Type.FromId call and a release per test, 62% of ListSort's count operations through GenericArraySortHelper).</summary>
        void DropFolded(FNode n)
        {
            if (n.Op is not (Opc.TypeOf or Opc.Box or Opc.LdStr) || !Unused(n)) return;
            B.Code.Remove(n);
        }

        /// <summary>Nothing uses the value made in this block: not on the stack, not an operand, not in a variable
        /// (all its uses so far are these; a value of another block may have uses this importer does not see).</summary>
        bool Unused(FNode n)
        {
            if (n.Block != B || S.Contains(n)) return false;
            foreach (var x in B.Code) foreach (int o in x.A.Ixs) if (o == n.Ix) return false;
            if (I._cur[B.Ix] is { } vars && vars.ContainsValue(n.Ix)) return false;
            return true;
        }
        int _at;

        int _rdPending;
        FNode Add(Opc op, VK k, StackType st, TypeDesc? t, params ReadOnlySpan<FNode> a)
        {
            var n = I.NewNode(op, k, B, a);
            if (_rdPending != 0 && op is Opc.CastClass or Opc.IsInst or Opc.TypeOf or Opc.NewArr or Opc.NewObj or Opc.LdSFld or Opc.StSFld or Opc.LdSFldA or Opc.Call or Opc.LdFtn) { n.I = _rdPending; _rdPending = 0; }
            n.SType = st; n.Type = t; n.ILOffset = _at;
            // (the volatile. prefix: on the access it prefixes)
            if (_volatile && op is Opc.LdFld or Opc.StFld or Opc.LdSFld or Opc.StSFld or Opc.LdInd or Opc.StInd or Opc.LdObj) { n.Volatile = true; _volatile = false; }
            B.Code.Add(n);
            return n;
        }

        FNode AddOfType(Opc op, TypeDesc t, params ReadOnlySpan<FNode> a) => Add(op, Kinds.Of(t), Kinds.StackOf(t), t, a);

        FNode Const(VK k, long v) => Add(Opc.Const, k, k == VK.I64 ? StackType.Int64 : StackType.Int32, Ctx.GetWellKnownType(k == VK.I64 ? WellKnownType.Int64 : WellKnownType.Int32)).WithI(v);
        FNode ConstF(VK k, double v) { var n = Add(Opc.Const, k, StackType.Float, Ctx.GetWellKnownType(k == VK.F32 ? WellKnownType.Single : WellKnownType.Double)); n.D = v; return n; }

        FNode LoadVar(int v)
        {
            int slot = I.SlotOf(v);
            if (slot >= 0) { var n = AddOfType(Opc.VarLd, I.VarType(v)); n.I = slot; return n; }
            return I.Read(v, B);
        }

        FNode Address(int v)
        {
            var t = I.VarType(v);
            var n = Add(Opc.LocA, VK.Ptr, StackType.ByRef, t.MakeByRefType());
            int slot = I.SlotOf(v);
            n.I = slot >= 0 ? slot : throw new KeyNotFoundException($"{I._method}: IL variable {v} has no variable");
            return n;
        }

        void StoreVar(int v, FNode val)
        {
            val = Coerce(val, I.VarType(v));
            Pin(v, val); // il-runtime: Pinning.cs
            int slot = I.SlotOf(v);
            if (slot >= 0) { var n = Add(Opc.VarSt, VK.Void, StackType.None, null, val); n.I = slot; return; }
            I.Write(v, B, val);
        }

        /// <summary>A stored value as the destination's type holds it (int32 and native int are both i32 here; a
        /// float's precision is the destination's).</summary>
        FNode Coerce(FNode val, TypeDesc to)
        {
            var k = Kinds.Of(to);
            if (val.Kind == k || (k is VK.I32 or VK.Ptr && val.Kind is VK.I32 or VK.Ptr)) return val;
            if (k is VK.F32 or VK.F64 && val.Kind is VK.F32 or VK.F64) return Conv(val, k, 0, false, false, false);
            // (an int32 or native int stored as an int64, sign-extended, and an int64 stored as an int32 or native int,
            // truncated: CoreCLR's importer converts them implicitly)
            if (k == VK.I64 && val.Kind is VK.I32 or VK.Ptr) return Conv(val, VK.I64, 0, false, false, false);
            if (k is VK.I32 or VK.Ptr && val.Kind == VK.I64) return Conv(val, k, 0, false, false, false);
            if (k == VK.Ref && val.Op == Opc.LdNull) return val;
            throw new InvalidProgramException($"{I._method}: a {val.Kind} value stored as {to} at IL_{_at:x4}");
        }

        FNode Conv(FNode v, VK to, byte small, bool unsignedTarget, bool fromUnsigned, bool ovf)
        {
            var st = to switch { VK.I64 => StackType.Int64, VK.F32 or VK.F64 => StackType.Float, VK.Ptr => StackType.NativeInt, _ => StackType.Int32 };
            var n = Add(Opc.Conv, to == VK.Ptr ? VK.Ptr : to, st, null, v);
            n.Sub = (byte)to; n.Small = small; n.Unsigned = unsignedTarget; n.I = fromUnsigned ? 1 : 0; n.Ovf = ovf;
            return n;
        }

        /// <summary>conv.r4. An unsigned integer converted by conv.r.un (to F) and then conv.r4 is one conversion to a single
        /// (C#'s (float)ulong): through the double it would round twice, which the CLR's JIT does not do.</summary>
        FNode ConvToSingle(FNode v)
        {
            if (v.Op == Opc.Conv && v.Sub == (byte)VK.F64 && v.I == 1 && v.A.Count == 1 && v.A[0].Kind is VK.I32 or VK.I64)
                return Conv(v.A[0], VK.F32, 0, false, true, false);
            return Conv(v, VK.F32, 0, false, false, false);
        }

        void Terminate(Opc op, params ReadOnlySpan<FNode> a)
        {
            var n = I.NewNode(op, VK.Void, B, a);
            n.ILOffset = _at;
            B.Code.Add(n);
        }

        public void Run()
        {
            var rd = new ILReader(I._code, B.ILStart);
            int end = I._blockEnd[B.Ix];
            while (rd.Offset < end)
            {
                _at = rd.Offset;
                var op = rd.ReadILOpcode();
                if (!One(ref rd, op)) return;
            }
            // fell through to the next block
            I.EndStack(B, S, B.Succs);
            Terminate(Opc.Br);
        }

        /// <summary>One instruction; false when it ended the block.</summary>
        bool One(ref ILReader rd, ILOpcode op)
        {
            _rdPending = 0;
            switch (op)
            {
                case ILOpcode.nop: case ILOpcode.break_: return true;
                case ILOpcode.volatile_: _volatile = true; return true;
                case ILOpcode.tail: return true;
                case ILOpcode.readonly_: _readonly = true; return true;
                case ILOpcode.unaligned: rd.ReadILByte(); return true;
                case ILOpcode.no: rd.ReadILByte(); return true;
                case ILOpcode.constrained: _constrained = (TypeDesc)I._il.GetObject(rd.ReadILToken()); return true;

                case ILOpcode.ldarg_0: case ILOpcode.ldarg_1: case ILOpcode.ldarg_2: case ILOpcode.ldarg_3: Push(LoadVar(op - ILOpcode.ldarg_0)); return true;
                case ILOpcode.ldarg_s: Push(LoadVar(rd.ReadILByte())); return true;
                case ILOpcode.ldarg: Push(LoadVar(rd.ReadILUInt16())); return true;
                case ILOpcode.ldarga_s: Push(Address(rd.ReadILByte())); return true;
                case ILOpcode.ldarga: Push(Address(rd.ReadILUInt16())); return true;
                case ILOpcode.ldloca_s: Push(Address(I._nArgs + rd.ReadILByte())); return true;
                case ILOpcode.ldloca: Push(Address(I._nArgs + rd.ReadILUInt16())); return true;
                case ILOpcode.starg_s: StoreVar(rd.ReadILByte(), Pop()); return true;
                case ILOpcode.starg: StoreVar(rd.ReadILUInt16(), Pop()); return true;
                case ILOpcode.ldloc_0: case ILOpcode.ldloc_1: case ILOpcode.ldloc_2: case ILOpcode.ldloc_3: Push(LoadVar(I._nArgs + (op - ILOpcode.ldloc_0))); return true;
                case ILOpcode.ldloc_s: Push(LoadVar(I._nArgs + rd.ReadILByte())); return true;
                case ILOpcode.ldloc: Push(LoadVar(I._nArgs + rd.ReadILUInt16())); return true;
                case ILOpcode.stloc_0: case ILOpcode.stloc_1: case ILOpcode.stloc_2: case ILOpcode.stloc_3: StoreVar(I._nArgs + (op - ILOpcode.stloc_0), Pop()); return true;
                case ILOpcode.stloc_s: StoreVar(I._nArgs + rd.ReadILByte(), Pop()); return true;
                case ILOpcode.stloc: StoreVar(I._nArgs + rd.ReadILUInt16(), Pop()); return true;

                case ILOpcode.ldnull: Push(Add(Opc.LdNull, VK.Ref, StackType.ObjRef, Ctx.GetWellKnownType(WellKnownType.Object))); return true;
                case ILOpcode.ldc_i4_m1: case ILOpcode.ldc_i4_0: case ILOpcode.ldc_i4_1: case ILOpcode.ldc_i4_2: case ILOpcode.ldc_i4_3:
                case ILOpcode.ldc_i4_4: case ILOpcode.ldc_i4_5: case ILOpcode.ldc_i4_6: case ILOpcode.ldc_i4_7: case ILOpcode.ldc_i4_8:
                    Push(Const(VK.I32, op - ILOpcode.ldc_i4_0)); return true;
                case ILOpcode.ldc_i4_s: Push(Const(VK.I32, (sbyte)rd.ReadILByte())); return true;
                case ILOpcode.ldc_i4: Push(Const(VK.I32, (int)rd.ReadILUInt32())); return true;
                case ILOpcode.ldc_i8: Push(Const(VK.I64, (long)rd.ReadILUInt64())); return true;
                case ILOpcode.ldc_r4: Push(ConstF(VK.F32, rd.ReadILFloat())); return true;
                case ILOpcode.ldc_r8: Push(ConstF(VK.F64, rd.ReadILDouble())); return true;
                case ILOpcode.ldstr: Push(Add(Opc.LdStr, VK.Ref, StackType.ObjRef, Ctx.GetWellKnownType(WellKnownType.String)).WithX(I._il.GetObject(rd.ReadILToken())).WithI(LdStrLiteral)); return true;
                case ILOpcode.dup: { var v = Pop(); Push(v); Push(v); return true; }
                case ILOpcode.pop: Pop(); return true;

                case ILOpcode.add: case ILOpcode.sub: case ILOpcode.mul: case ILOpcode.div: case ILOpcode.div_un: case ILOpcode.rem: case ILOpcode.rem_un:
                case ILOpcode.and: case ILOpcode.or: case ILOpcode.xor:
                    Binary((BinOp)(op - ILOpcode.add), false); return true;
                case ILOpcode.shl: case ILOpcode.shr: case ILOpcode.shr_un: Shift((BinOp)((int)BinOp.Shl + (op - ILOpcode.shl))); return true;
                case ILOpcode.add_ovf: Binary(BinOp.Add, true); return true;
                case ILOpcode.add_ovf_un: Binary(BinOp.Add, true, true); return true;
                case ILOpcode.sub_ovf: Binary(BinOp.Sub, true); return true;
                case ILOpcode.sub_ovf_un: Binary(BinOp.Sub, true, true); return true;
                case ILOpcode.mul_ovf: Binary(BinOp.Mul, true); return true;
                case ILOpcode.mul_ovf_un: Binary(BinOp.Mul, true, true); return true;
                case ILOpcode.neg: case ILOpcode.not:
                {
                    var v = Pop();
                    if (v.SType is not (StackType.Int32 or StackType.Int64 or StackType.NativeInt or StackType.Float) || (op == ILOpcode.not && v.SType == StackType.Float))
                        throw Invalid($"{op} of a {v.SType}");
                    var n = Add(Opc.Un, v.Kind, v.SType, v.Type, v); n.Sub = (byte)(op == ILOpcode.neg ? UnOp.Neg : UnOp.Not); Push(n); return true;
                }
                case ILOpcode.ceq: Compare(CmpOp.Eq); return true;
                case ILOpcode.cgt: Compare(CmpOp.Gt); return true;
                case ILOpcode.cgt_un: Compare(CmpOp.GtUn); return true;
                case ILOpcode.clt: Compare(CmpOp.Lt); return true;
                case ILOpcode.clt_un: Compare(CmpOp.LtUn); return true;
                case ILOpcode.ckfinite: { var v = Pop(); Push(Add(Opc.CheckFinite, v.Kind, v.SType, v.Type, v)); return true; }

                case ILOpcode.conv_i1: Push(Conv(Pop(), VK.I32, 1, false, false, false)); return true;
                case ILOpcode.conv_i2: Push(Conv(Pop(), VK.I32, 2, false, false, false)); return true;
                case ILOpcode.conv_i4: Push(Conv(Pop(), VK.I32, 4, false, false, false)); return true;
                case ILOpcode.conv_i8: Push(Conv(Pop(), VK.I64, 8, false, false, false)); return true;
                case ILOpcode.conv_u1: Push(Conv(Pop(), VK.I32, 1, true, false, false)); return true;
                case ILOpcode.conv_u2: Push(Conv(Pop(), VK.I32, 2, true, false, false)); return true;
                case ILOpcode.conv_u4: Push(Conv(Pop(), VK.I32, 4, true, false, false)); return true;
                case ILOpcode.conv_u8: Push(Conv(Pop(), VK.I64, 8, true, false, false)); return true;
                case ILOpcode.conv_i: Push(Conv(Pop(), VK.Ptr, 4, false, false, false)); return true;
                case ILOpcode.conv_u: Push(Conv(Pop(), VK.Ptr, 4, true, false, false)); return true;
                case ILOpcode.conv_r4: Push(ConvToSingle(Pop())); return true;
                case ILOpcode.conv_r8: Push(Conv(Pop(), VK.F64, 0, false, false, false)); return true;
                case ILOpcode.conv_r_un: Push(Conv(Pop(), VK.F64, 0, false, true, false)); return true;
                case ILOpcode.conv_ovf_i1: Push(Conv(Pop(), VK.I32, 1, false, false, true)); return true;
                case ILOpcode.conv_ovf_i2: Push(Conv(Pop(), VK.I32, 2, false, false, true)); return true;
                case ILOpcode.conv_ovf_i4: Push(Conv(Pop(), VK.I32, 4, false, false, true)); return true;
                case ILOpcode.conv_ovf_i8: Push(Conv(Pop(), VK.I64, 8, false, false, true)); return true;
                case ILOpcode.conv_ovf_u1: Push(Conv(Pop(), VK.I32, 1, true, false, true)); return true;
                case ILOpcode.conv_ovf_u2: Push(Conv(Pop(), VK.I32, 2, true, false, true)); return true;
                case ILOpcode.conv_ovf_u4: Push(Conv(Pop(), VK.I32, 4, true, false, true)); return true;
                case ILOpcode.conv_ovf_u8: Push(Conv(Pop(), VK.I64, 8, true, false, true)); return true;
                case ILOpcode.conv_ovf_i: Push(Conv(Pop(), VK.Ptr, 4, false, false, true)); return true;
                case ILOpcode.conv_ovf_u: Push(Conv(Pop(), VK.Ptr, 4, true, false, true)); return true;
                case ILOpcode.conv_ovf_i1_un: Push(Conv(Pop(), VK.I32, 1, false, true, true)); return true;
                case ILOpcode.conv_ovf_i2_un: Push(Conv(Pop(), VK.I32, 2, false, true, true)); return true;
                case ILOpcode.conv_ovf_i4_un: Push(Conv(Pop(), VK.I32, 4, false, true, true)); return true;
                case ILOpcode.conv_ovf_i8_un: Push(Conv(Pop(), VK.I64, 8, false, true, true)); return true;
                case ILOpcode.conv_ovf_u1_un: Push(Conv(Pop(), VK.I32, 1, true, true, true)); return true;
                case ILOpcode.conv_ovf_u2_un: Push(Conv(Pop(), VK.I32, 2, true, true, true)); return true;
                case ILOpcode.conv_ovf_u4_un: Push(Conv(Pop(), VK.I32, 4, true, true, true)); return true;
                case ILOpcode.conv_ovf_u8_un: Push(Conv(Pop(), VK.I64, 8, true, true, true)); return true;
                case ILOpcode.conv_ovf_i_un: Push(Conv(Pop(), VK.Ptr, 4, false, true, true)); return true;
                case ILOpcode.conv_ovf_u_un: Push(Conv(Pop(), VK.Ptr, 4, true, true, true)); return true;

                case ILOpcode.br: case ILOpcode.br_s: case ILOpcode.leave: case ILOpcode.leave_s:
                {
                    int to = rd.ReadBranchDestination(op);
                    bool leave = op is ILOpcode.leave or ILOpcode.leave_s;
                    if (leave) S.Clear();
                    // (a leave out of no region that is left, the regions of empty finally blocks being dropped: a branch)
                    if (leave && I.Regions().Length != I._il.GetExceptionRegions().Length)
                    {
                        bool exits = false;
                        for (var r = I.Innermost(_at); !r.IsNull && r.Kind != RegionKind.Root; r = r.Parent)
                            if (!(r.Start <= to && to < r.End)) exits = true;
                        leave = exits;
                    }
                    I.EndStack(B, S, B.Succs);
                    Terminate(leave ? Opc.Leave : Opc.Br);
                    return false;
                }
                case ILOpcode.brfalse: case ILOpcode.brfalse_s: case ILOpcode.brtrue: case ILOpcode.brtrue_s:
                {
                    rd.ReadBranchDestination(op);
                    var v = Pop();
                    FNode cond = v;
                    if (op is ILOpcode.brfalse or ILOpcode.brfalse_s) cond = CompareWith(CmpOp.Eq, v, ZeroOf(v));
                    else if (v.Kind is not (VK.I32 or VK.Ptr)) cond = CompareWith(CmpOp.Ne, v, ZeroOf(v));
                    I.EndStack(B, S, B.Succs);
                    // (a branch on a constant getter or a box that is never null: LinkBlocks kept only the way taken)
                    if (B.Succs.Count == 0) NoWay();
                    else if (B.Succs.Count == 1) { if (v.Op == Opc.Box) DropFolded(v); Terminate(Opc.Br); }
                    else Terminate(Opc.BrIf, cond);
                    return false;
                }
                case >= ILOpcode.beq_s and <= ILOpcode.blt_un_s: case >= ILOpcode.beq and <= ILOpcode.blt_un:
                {
                    rd.ReadBranchDestination(op);
                    int k = op >= ILOpcode.beq ? op - ILOpcode.beq : op - ILOpcode.beq_s;
                    var cmp = k switch
                    {
                        0 => CmpOp.Eq, 1 => CmpOp.Ge, 2 => CmpOp.Gt, 3 => CmpOp.Le, 4 => CmpOp.Lt,
                        5 => CmpOp.Ne, 6 => CmpOp.GeUn, 7 => CmpOp.GtUn, 8 => CmpOp.LeUn, _ => CmpOp.LtUn,
                    };
                    var b2 = Pop(); var a2 = Pop();
                    var cond = CompareWith(cmp, a2, b2);
                    I.EndStack(B, S, B.Succs);
                    // (a branch the facts decided: LinkBlocks kept only the way taken)
                    if (B.Succs.Count == 0) NoWay();
                    else if (B.Succs.Count == 1) Terminate(Opc.Br);
                    else Terminate(Opc.BrIf, cond);
                    return false;
                }
                case ILOpcode.switch_:
                {
                    uint n = rd.ReadILUInt32();
                    for (uint i = 0; i < n; i++) rd.ReadILUInt32();
                    var v = Pop();
                    if (v.SType is not (StackType.Int32 or StackType.NativeInt)) throw Invalid("switch on a " + v.SType);
                    I.EndStack(B, S, B.Succs);
                    if (B.Succs.Count == 0) NoWay();
                    else if (B.Succs.Count == 1) Terminate(Opc.Br);
                    else Terminate(Opc.Switch, v);
                    return false;
                }
                case ILOpcode.ret:
                {
                    var rt = I._method.Signature.ReturnType;
                    if (rt.IsVoid) { if (S.Count != 0) throw Invalid("ret with values on the stack"); Terminate(Opc.Ret); }
                    else { var v = Coerce(Pop(), rt); if (S.Count != 0) throw Invalid("ret with values on the stack"); Terminate(Opc.Ret, v); }
                    return false;
                }
                case ILOpcode.throw_:
                {
                    var v = Pop();
                    if (v.Kind != VK.Ref) throw Invalid("throw of a " + v.Kind);
                    Terminate(Opc.Throw, v);
                    return false;
                }
                case ILOpcode.rethrow: Terminate(Opc.Rethrow); return false;
                case ILOpcode.jmp:
                {
                    // (ECMA-335 III.3.37: control goes to the method, with this method's arguments; its value is this
                    // method's. Imported as a call of it with every argument, then a return of its value, as the JIT
                    // does where it cannot reuse the frame)
                    int jtok = rd.ReadILToken();
                    var jm = (MethodDesc)I._il.GetObject(jtok);
                    if (S.Count != 0) throw Invalid("jmp with values on the stack");
                    if (jm.Signature.Length != I._method.Signature.Length || jm.Signature.IsStatic != I._method.Signature.IsStatic) throw Invalid("jmp to a method of another signature");
                    for (int i = 0; i < I._nArgs; i++) Push(LoadVar(i));
                    _rdPending = I.RdIndexOf(jtok);
                    Call(I.CanonicalCallee(jm), false);
                    var jrt = I._method.Signature.ReturnType;
                    if (jrt.IsVoid) { S.Clear(); Terminate(Opc.Ret); }
                    else { var jv = Coerce(Pop(), jrt); Terminate(Opc.Ret, jv); }
                    return false;
                }
                case ILOpcode.endfinally: S.Clear(); Terminate(Opc.EndFinally); return false;
                case ILOpcode.endfilter: Terminate(Opc.EndFilter, Pop()); return false;

                case ILOpcode.call: case ILOpcode.callvirt: { int ktok = rd.ReadILToken(); var km = (MethodDesc)I._il.GetObject(ktok); _rdPending = I.RdIndexOf(ktok); Call(I.CanonicalCallee(km), op == ILOpcode.callvirt); return true; }
                case ILOpcode.newobj:
                {
                    int ntok = rd.ReadILToken();
                    var nctor = (MethodDesc)I._il.GetObject(ntok);
                    // (a delegate over a static method of shared canonical code: its target is the instance's context, which lowering stores; the analyses must not take it for the
                    // null the program wrote, so the null is replaced by a value they know nothing of)
                    if (nctor.OwningType.IsDelegate && nctor.Signature.Length == 2 && S.Count >= 2 && S[^1].Op == Opc.LdFtn && S[^1].I != 0 && S[^2].Op == Opc.LdNull
                        && Ctx.SystemModule.GetType("Il2Native.Runtime"u8, "DynTypes"u8, throwIfNotFound: false) is { } dyn)
                    {
                        var ftn = Pop(); Pop();
                        Call(dyn.GetMethods().First(x => x.GetName() == "TargetPlaceholder"), false);
                        Push(ftn);
                    }
                    _rdPending = I.RdIndexOf(ntok);
                    NewObj(I.CanonicalCallee(nctor));
                    return true;
                }
                case ILOpcode.newarr:
                {
                    int atok = rd.ReadILToken();
                    var et = (TypeDesc)I._il.GetObject(atok);
                    _rdPending = I.RdIndexOf(atok);
                    var len = Pop();
                    if (len.SType is not (StackType.Int32 or StackType.NativeInt)) throw Invalid("newarr length of a " + len.SType);
                    var at = et.MakeArrayType();
                    Push(Add(Opc.NewArr, VK.Ref, StackType.ObjRef, at, len).WithX(et));
                    return true;
                }
                case ILOpcode.ldlen:
                {
                    var a = Pop();
                    if (a.Kind != VK.Ref) throw Invalid("ldlen of a " + a.Kind);
                    Push(Add(Opc.LdLen, VK.Ptr, StackType.NativeInt, Ctx.GetWellKnownType(WellKnownType.IntPtr), a));
                    return true;
                }
                case >= ILOpcode.ldelem_i1 and <= ILOpcode.ldelem_ref:
                {
                    var idx = Pop(); var arr = Pop();
                    TypeDesc et = op switch
                    {
                        ILOpcode.ldelem_i1 => Ctx.GetWellKnownType(WellKnownType.SByte), ILOpcode.ldelem_u1 => Ctx.GetWellKnownType(WellKnownType.Byte),
                        ILOpcode.ldelem_i2 => Ctx.GetWellKnownType(WellKnownType.Int16), ILOpcode.ldelem_u2 => Ctx.GetWellKnownType(WellKnownType.UInt16),
                        ILOpcode.ldelem_i4 => Ctx.GetWellKnownType(WellKnownType.Int32), ILOpcode.ldelem_u4 => Ctx.GetWellKnownType(WellKnownType.UInt32),
                        ILOpcode.ldelem_i8 => Ctx.GetWellKnownType(WellKnownType.Int64), ILOpcode.ldelem_i => Ctx.GetWellKnownType(WellKnownType.IntPtr),
                        ILOpcode.ldelem_r4 => Ctx.GetWellKnownType(WellKnownType.Single), ILOpcode.ldelem_r8 => Ctx.GetWellKnownType(WellKnownType.Double),
                        _ => arr.Type is ArrayType { IsSzArray: true } at && !at.ElementType.IsValueType ? at.ElementType : Ctx.GetWellKnownType(WellKnownType.Object),
                    };
                    Push(LdElem(arr, idx, et));
                    return true;
                }
                case ILOpcode.ldelema:
                {
                    var et = (TypeDesc)I._il.GetObject(rd.ReadILToken());
                    var idx = Pop(); var arr = Pop();
                    if (arr.Kind != VK.Ref || idx.SType is not (StackType.Int32 or StackType.NativeInt)) throw Invalid("ldelema");
                    var ea = Add(Opc.LdElemA, VK.Ptr, StackType.ByRef, et.MakeByRefType(), arr, idx).WithX(et);
                    // (an address of an element of a reference type: the array must be exactly an array of it,
                    // ArrayTypeMismatchException otherwise, unless readonly. says it is only read; ECMA-335 III.4.10)
                    ea.Ovf = !_readonly && !et.IsValueType && !(et is MetadataType { IsSealed: true } && !et.IsInterface) && !et.IsGenericParameter;
                    _readonly = false;
                    Push(ea);
                    return true;
                }
                case ILOpcode.ldelem: { var et = (TypeDesc)I._il.GetObject(rd.ReadILToken()); var idx = Pop(); var arr = Pop(); Push(LdElem(arr, idx, et)); return true; }
                case >= ILOpcode.stelem_i and <= ILOpcode.stelem_ref:
                {
                    var val = Pop(); var idx = Pop(); var arr = Pop();
                    TypeDesc et = op switch
                    {
                        ILOpcode.stelem_i => Ctx.GetWellKnownType(WellKnownType.IntPtr), ILOpcode.stelem_i1 => Ctx.GetWellKnownType(WellKnownType.SByte),
                        ILOpcode.stelem_i2 => Ctx.GetWellKnownType(WellKnownType.Int16), ILOpcode.stelem_i4 => Ctx.GetWellKnownType(WellKnownType.Int32),
                        ILOpcode.stelem_i8 => Ctx.GetWellKnownType(WellKnownType.Int64), ILOpcode.stelem_r4 => Ctx.GetWellKnownType(WellKnownType.Single),
                        ILOpcode.stelem_r8 => Ctx.GetWellKnownType(WellKnownType.Double), _ => Ctx.GetWellKnownType(WellKnownType.Object),
                    };
                    StElem(arr, idx, val, et, op == ILOpcode.stelem_ref);
                    return true;
                }
                case ILOpcode.stelem: { var et = (TypeDesc)I._il.GetObject(rd.ReadILToken()); var val = Pop(); var idx = Pop(); var arr = Pop(); StElem(arr, idx, val, et, !et.IsValueType); return true; }

                // ldfld, stfld and ldflda naming a static field (C# never emits them; IL generators such as Avalonia's XAML
                // compiler do): the object is dropped unread, never null-checked, and the static is accessed (its type's
                // .cctor first), as CoreCLR does
                case ILOpcode.ldfld:
                {
                    int ftok = rd.ReadILToken();
                    var f = (FieldDesc)I._il.GetObject(ftok);
                    var o = Pop();
                    if (f.IsStatic) { _rdPending = I.RdIndexOf(ftok); Push(AddOfType(Opc.LdSFld, f.FieldType).WithX(f)); return true; }
                    o = AsAddress(o); if (o.Kind is not (VK.Ref or VK.Ptr or VK.Struct)) throw Invalid("ldfld of a " + o.Kind);
                    o = InPlace(o); // (a struct just loaded: its field read where it is, StructReads.cs)
                    Push(AddOfType(Opc.LdFld, f.FieldType, o).WithX(f));
                    return true;
                }
                case ILOpcode.stfld:
                {
                    int ftok = rd.ReadILToken();
                    var f = (FieldDesc)I._il.GetObject(ftok);
                    var v = Pop(); var o = Pop();
                    if (f.IsStatic) { _rdPending = I.RdIndexOf(ftok); Add(Opc.StSFld, VK.Void, StackType.None, null, Coerce(v, f.FieldType)).WithX(f); return true; }
                    o = AsAddress(o); if (o.Kind != VK.Ref && o.Kind != VK.Ptr) throw Invalid("stfld on a " + o.Kind);
                    Add(Opc.StFld, VK.Void, StackType.None, null, o, Coerce(v, f.FieldType)).WithX(f);
                    return true;
                }
                case ILOpcode.ldflda:
                {
                    int ftok = rd.ReadILToken();
                    var f = (FieldDesc)I._il.GetObject(ftok);
                    var o = Pop();
                    if (f.IsStatic) { _rdPending = I.RdIndexOf(ftok); Push(Add(Opc.LdSFldA, VK.Ptr, StackType.ByRef, f.FieldType.MakeByRefType()).WithX(f)); return true; }
                    Push(Add(Opc.LdFldA, VK.Ptr, StackType.ByRef, f.FieldType.MakeByRefType(), o).WithX(f));
                    return true;
                }
                case ILOpcode.ldsfld when I._il.GetObject(new ILReader(I._code, rd.Offset).ReadILToken()) is FieldDesc { OwningType.IsString: true } fe && fe.GetName() == "Empty":
                    // string.Empty: [Intrinsic], never initialized by its type (the runtime's empty string, as the JIT
                    // and NativeAOT treat it): the literal ""
                    rd.ReadILToken();
                    Push(Add(Opc.LdStr, VK.Ref, StackType.ObjRef, Ctx.GetWellKnownType(WellKnownType.String)).WithX("").WithI(LdStrLiteral));
                    return true;
                case ILOpcode.ldsfld: { int ftok = rd.ReadILToken(); var f = (FieldDesc)I._il.GetObject(ftok); _rdPending = I.RdIndexOf(ftok); Push(AddOfType(Opc.LdSFld, f.FieldType).WithX(f)); return true; }
                case ILOpcode.stsfld: { int ftok = rd.ReadILToken(); var f = (FieldDesc)I._il.GetObject(ftok); _rdPending = I.RdIndexOf(ftok); Add(Opc.StSFld, VK.Void, StackType.None, null, Coerce(Pop(), f.FieldType)).WithX(f); return true; }
                case ILOpcode.ldsflda: { int ftok = rd.ReadILToken(); var f = (FieldDesc)I._il.GetObject(ftok); _rdPending = I.RdIndexOf(ftok); Push(Add(Opc.LdSFldA, VK.Ptr, StackType.ByRef, f.FieldType.MakeByRefType()).WithX(f)); return true; }

                case >= ILOpcode.ldind_i1 and <= ILOpcode.ldind_ref:
                {
                    var addr = Pop();
                    TypeDesc t = op switch
                    {
                        ILOpcode.ldind_i1 => Ctx.GetWellKnownType(WellKnownType.SByte), ILOpcode.ldind_u1 => Ctx.GetWellKnownType(WellKnownType.Byte),
                        ILOpcode.ldind_i2 => Ctx.GetWellKnownType(WellKnownType.Int16), ILOpcode.ldind_u2 => Ctx.GetWellKnownType(WellKnownType.UInt16),
                        ILOpcode.ldind_i4 => Ctx.GetWellKnownType(WellKnownType.Int32), ILOpcode.ldind_u4 => Ctx.GetWellKnownType(WellKnownType.UInt32),
                        ILOpcode.ldind_i8 => Ctx.GetWellKnownType(WellKnownType.Int64), ILOpcode.ldind_i => Ctx.GetWellKnownType(WellKnownType.IntPtr),
                        ILOpcode.ldind_r4 => Ctx.GetWellKnownType(WellKnownType.Single), ILOpcode.ldind_r8 => Ctx.GetWellKnownType(WellKnownType.Double),
                        _ => addr.Type is ByRefType br && !br.ParameterType.IsValueType ? br.ParameterType : Ctx.GetWellKnownType(WellKnownType.Object),
                    };
                    addr = AsAddress(addr); if (addr.Kind != VK.Ptr) throw Invalid("ldind through a " + addr.Kind);
                    Push(AddOfType(Opc.LdInd, t, addr));
                    return true;
                }
                case ILOpcode.stind_ref: case ILOpcode.stind_i1: case ILOpcode.stind_i2: case ILOpcode.stind_i4: case ILOpcode.stind_i8:
                case ILOpcode.stind_r4: case ILOpcode.stind_r8: case ILOpcode.stind_i:
                {
                    var v = Pop(); var addr = Pop();
                    TypeDesc t = op switch
                    {
                        ILOpcode.stind_i1 => Ctx.GetWellKnownType(WellKnownType.SByte), ILOpcode.stind_i2 => Ctx.GetWellKnownType(WellKnownType.Int16),
                        ILOpcode.stind_i4 => Ctx.GetWellKnownType(WellKnownType.Int32), ILOpcode.stind_i8 => Ctx.GetWellKnownType(WellKnownType.Int64),
                        ILOpcode.stind_r4 => Ctx.GetWellKnownType(WellKnownType.Single), ILOpcode.stind_r8 => Ctx.GetWellKnownType(WellKnownType.Double),
                        ILOpcode.stind_i => Ctx.GetWellKnownType(WellKnownType.IntPtr), _ => Ctx.GetWellKnownType(WellKnownType.Object),
                    };
                    addr = AsAddress(addr); if (addr.Kind != VK.Ptr) throw Invalid("stind through a " + addr.Kind);
                    Add(Opc.StInd, VK.Void, StackType.None, t, addr, Coerce(v, t));
                    return true;
                }

                case ILOpcode.castclass: case ILOpcode.isinst:
                {
                    int ctok = rd.ReadILToken();
                    var t = (TypeDesc)I._il.GetObject(ctok);
                    _rdPending = I.RdIndexOf(ctok);
                    var o = Pop();
                    if (o.Kind != VK.Ref) throw Invalid($"{op} of a {o.Kind}");
                    if (CastOfBox(o, t)) { Push(o); return true; } // (BoxFolds.cs)
                    // (`value is IFormattable` of a generic T that is int: a box of a value type is a T and what T converts to
                    // to the type system, so the test is known: the box itself, or for isinst, null)
                    if (BoxCastKnown(o, t) is { } known)
                    {
                        if (known) { Push(o); return true; }
                        if (op == ILOpcode.isinst) { DropFolded(o); Push(Add(Opc.LdNull, VK.Ref, StackType.ObjRef, Ctx.GetWellKnownType(WellKnownType.Object))); return true; }
                    }
                    Push(Add(op == ILOpcode.castclass ? Opc.CastClass : Opc.IsInst, VK.Ref, StackType.ObjRef, t, o).WithX(t));
                    return true;
                }
                case ILOpcode.box:
                {
                    var t = (TypeDesc)I._il.GetObject(rd.ReadILToken());
                    var v = Pop();
                    if (!t.IsValueType) { Push(v); return true; }
                    Push(Add(Opc.Box, VK.Ref, StackType.ObjRef, t, Coerce(v, t)).WithX(t));
                    return true;
                }
                case ILOpcode.unbox_any:
                {
                    int utok = rd.ReadILToken();
                    var t = (TypeDesc)I._il.GetObject(utok);
                    _rdPending = I.RdIndexOf(utok);
                    var o = Pop();
                    // (of a reference type: castclass, folded as castclass is: the engine's facts prove it at this offset as one (Sccp.Facts' Casts),
                    // and the scan reads a proved cast as one the specialised body does not keep (Evaluation.CastRemoved: no type test declared))
                    if (!t.IsValueType)
                    {
                        if (CastOfBox(o, t) || BoxCastKnown(o, t) == true) { Push(o); return true; }
                        Push(Add(Opc.CastClass, VK.Ref, StackType.ObjRef, t, o).WithX(t));
                        return true;
                    }
                    if (UnboxOfBox(o, t) is { IsNull: false } boxed) { Push(boxed); return true; } // (BoxFolds.cs)
                    Push(AddOfType(Opc.UnboxAny, t, o).WithX(t));
                    return true;
                }

                case ILOpcode.ldobj:
                {
                    var t = (TypeDesc)I._il.GetObject(rd.ReadILToken());
                    var addr = Pop();
                    addr = AsAddress(addr); if (addr.Kind != VK.Ptr) throw Invalid("ldobj through a " + addr.Kind);
                    Push(AddOfType(Kinds.IsStruct(t) ? Opc.LdObj : Opc.LdInd, t, addr).WithX(t));
                    return true;
                }
                case ILOpcode.stobj:
                {
                    var t = (TypeDesc)I._il.GetObject(rd.ReadILToken());
                    var v = Pop(); var addr = Pop();
                    addr = AsAddress(addr); if (addr.Kind != VK.Ptr) throw Invalid("stobj through a " + addr.Kind);
                    Add(Opc.StInd, VK.Void, StackType.None, t, addr, Coerce(v, t));
                    return true;
                }
                case ILOpcode.cpobj:
                {
                    var t = (TypeDesc)I._il.GetObject(rd.ReadILToken());
                    var src = Pop(); var dst = Pop();
                    var v = AddOfType(Kinds.IsStruct(t) ? Opc.LdObj : Opc.LdInd, t, src).WithX(t);
                    Add(Opc.StInd, VK.Void, StackType.None, t, dst, v);
                    return true;
                }
                case ILOpcode.initobj:
                {
                    var t = (TypeDesc)I._il.GetObject(rd.ReadILToken());
                    var addr = Pop();
                    addr = AsAddress(addr); if (addr.Kind != VK.Ptr) throw Invalid("initobj through a " + addr.Kind);
                    Add(Opc.InitObj, VK.Void, StackType.None, t, addr).WithX(t);
                    return true;
                }
                case ILOpcode.unbox:
                {
                    var t = (TypeDesc)I._il.GetObject(rd.ReadILToken());
                    var o = Pop();
                    Push(Add(Opc.Unbox, VK.Ptr, StackType.ByRef, t.MakeByRefType(), o).WithX(t));
                    return true;
                }
                case ILOpcode.sizeof_:
                {
                    var t = (TypeDesc)I._il.GetObject(rd.ReadILToken());
                    // (a universal T's size is its descriptor's, known at run time; the lowering answers Opc.SizeOf from it)
                    if (Kinds.IsUniversal(t)) { Push(Add(Opc.SizeOf, VK.I32, StackType.Int32, null).WithX(t)); return true; }
                    Push(Const(VK.I32, Kinds.Of(t) == VK.Struct ? ((DefType)t).InstanceFieldSize.AsInt : Kinds.SizeOf(t)));
                    return true;
                }
                case ILOpcode.ldftn:
                {
                    int ftk = rd.ReadILToken();
                    var fm = (MethodDesc)I._il.GetObject(ftk);
                    if ((fm.Signature.IsStatic || fm.HasInstantiation) && _constrained == null) _rdPending = I.RdIndexOf(ftk);
                    if (_constrained != null)
                    {
                        // constrained. T ldftn: a static virtual's implementation on T (a delegate of T.M)
                        var ct = _constrained;
                        _constrained = null;
                        fm = ResolveOn(ct, fm, fm.Signature.IsStatic) ?? throw new InvalidProgramException($"{I._method}: {ct} does not implement {fm}");
                    }
                    Push(Add(Opc.LdFtn, VK.Ptr, StackType.NativeInt, Ctx.GetWellKnownType(WellKnownType.IntPtr)).WithX(fm));
                    return true;
                }
                case ILOpcode.ldvirtftn:
                {
                    var fm = (MethodDesc)I._il.GetObject(rd.ReadILToken());
                    var o = Pop();
                    Push(Add(Opc.LdVirtFtn, VK.Ptr, StackType.NativeInt, Ctx.GetWellKnownType(WellKnownType.IntPtr), o).WithX(fm));
                    return true;
                }
                case ILOpcode.calli:
                {
                    var csig = (MethodSignature)I._il.GetObject(rd.ReadILToken());
                    var fp = Pop();
                    int n = csig.Length + (csig.IsStatic ? 0 : 1);
                    var args = new FNode[n + 1];
                    for (int i = n - 1; i >= 0; i--) args[i] = Pop();
                    for (int i = 0; i < csig.Length; i++) args[i + (csig.IsStatic ? 0 : 1)] = Coerce(args[i + (csig.IsStatic ? 0 : 1)], csig[i]);
                    args[n] = fp;
                    var rt = csig.ReturnType;
                    var c = rt.IsVoid ? Add(Opc.CallI, VK.Void, StackType.None, null, args) : AddOfType(Opc.CallI, rt, args);
                    c.X = csig;
                    if (!rt.IsVoid) Push(c);
                    return true;
                }
                case ILOpcode.mkrefany:
                {
                    // a TypedReference: the address and its type
                    var t = (TypeDesc)I._il.GetObject(rd.ReadILToken());
                    var addr = Pop();
                    addr = AsAddress(addr); if (addr.Kind != VK.Ptr) throw Invalid("mkrefany of a " + addr.Kind);
                    Push(AddOfType(Opc.MkRefAny, Ctx.GetWellKnownType(WellKnownType.TypedReference), addr).WithX(t));
                    return true;
                }
                case ILOpcode.refanyval:
                {
                    var t = (TypeDesc)I._il.GetObject(rd.ReadILToken());
                    var tr = Pop();
                    Push(Add(Opc.RefAnyVal, VK.Ptr, StackType.ByRef, t.MakeByRefType(), tr).WithX(t));
                    return true;
                }
                case ILOpcode.refanytype:
                {
                    var tr = Pop();
                    Push(AddOfType(Opc.RefAnyType, Ctx.SystemModule.GetType("System"u8, "RuntimeTypeHandle"u8), tr));
                    return true;
                }
                case ILOpcode.initblk: case ILOpcode.cpblk:
                {
                    // (address, value or source, size): memory.fill and memory.copy
                    var size = Pop(); var v = Pop(); var addr = Pop();
                    addr = AsAddress(addr); if (addr.Kind != VK.Ptr || size.SType is not (StackType.Int32 or StackType.NativeInt)) throw Invalid(op.ToString());
                    Add(op == ILOpcode.initblk ? Opc.InitBlk : Opc.CpBlk, VK.Void, StackType.None, null, addr, v, size);
                    return true;
                }
                case ILOpcode.localloc:
                {
                    var size = Pop();
                    if (S.Count != 0) throw Invalid("localloc with values on the stack");
                    I._body.UsesLocAlloc = true;
                    Push(Add(Opc.LocAlloc, VK.Ptr, StackType.NativeInt, Ctx.GetWellKnownType(WellKnownType.IntPtr), size));
                    return true;
                }
                case ILOpcode.ldtoken:
                {
                    int ltok = rd.ReadILToken();
                    var tok = I._il.GetObject(ltok);
                    // typeof(T): ldtoken T, call Type.GetTypeFromHandle; known types compared with == fold to a constant
                    if (tok is TypeDesc tt && rd.HasNext && rd.PeekILOpcode() == ILOpcode.call)
                    {
                        int back = rd.Offset;
                        rd.ReadILOpcode();
                        if (I._il.GetObject(rd.ReadILToken()) is MethodDesc gth && gth.GetName() == "GetTypeFromHandle")
                        {
                            _rdPending = I.RdIndexOf(ltok);
                            Push(Add(Opc.TypeOf, VK.Ref, StackType.ObjRef, Ctx.SystemModule.GetType("System"u8, "Type"u8)).WithX(tt));
                            return true;
                        }
                        rd.Seek(back);
                    }
                    if (tok is FieldDesc fd && rd.HasNext && rd.PeekILOpcode() == ILOpcode.call)
                    {
                        // RuntimeHelpers.InitializeArray(array, field) and CreateSpan<T>(field): the field's data
                        int back = rd.Offset;
                        rd.ReadILOpcode();
                        if (I._il.GetObject(rd.ReadILToken()) is MethodDesc init)
                        {
                            if (init.GetName() == "InitializeArray")
                            {
                                var arr = Pop();
                                Add(Opc.InitArray, VK.Void, StackType.None, null, arr).WithX(fd);
                                return true;
                            }
                            if (init.GetName() == "CreateSpan")
                            {
                                Push(AddOfType(Opc.CreateSpan, init.Signature.ReturnType).WithX(fd).WithI(Kinds.SizeOf(init.Instantiation[0])));
                                return true;
                            }
                        }
                        rd.Seek(back);
                    }
                    // a handle: RuntimeTypeHandle, RuntimeFieldHandle, RuntimeMethodHandle
                    var ht = Ctx.SystemModule.GetType("System"u8, tok switch { TypeDesc => "RuntimeTypeHandle"u8, FieldDesc => "RuntimeFieldHandle"u8, _ => "RuntimeMethodHandle"u8 });
                    Push(AddOfType(Opc.LdToken, ht).WithX(tok));
                    return true;
                }
                default: throw new NotSupportedException($"{I._method}: IL {op} at IL_{_at:x4} is not imported yet");
            }
        }

        Exception Invalid(string what) => new InvalidProgramException($"{I._method}: {what} at IL_{_at:x4}");

        FNode ZeroOf(FNode v) => v.Kind switch
        {
            VK.Ref => Add(Opc.LdNull, VK.Ref, StackType.ObjRef, Ctx.GetWellKnownType(WellKnownType.Object)),
            VK.I64 => Const(VK.I64, 0),
            VK.F32 => ConstF(VK.F32, 0), VK.F64 => ConstF(VK.F64, 0),
            _ => Const(VK.I32, 0),
        };

        /// <summary>An int32 used as an address (ldind, stind, ldobj, ldfld and the like): a native int, as CoreCLR's importer
        /// takes it (the same value on a 32-bit target).</summary>
        FNode AsAddress(FNode v) => v.Kind == VK.I32 && v.SType == StackType.Int32 ? Conv(v, VK.Ptr, 0, false, false, false) : v;

        /// <summary>Operands ECMA-335's table III.2 does not pair but CoreCLR's importer does (impGetByRefResultType): an int64
        /// with an int32 or a native int (the narrower one widened, zero-extended for an unsigned operation), and a byref with an
        /// int64 (the int64 narrowed to the target's native int).</summary>
        (FNode, FNode) LenientOperands(FNode a, FNode b, bool un)
        {
            if (a.SType == StackType.Int64 && b.SType is StackType.Int32 or StackType.NativeInt) b = Conv(b, VK.I64, 0, false, un, false);
            else if (b.SType == StackType.Int64 && a.SType is StackType.Int32 or StackType.NativeInt) a = Conv(a, VK.I64, 0, false, un, false);
            else if (a.SType == StackType.ByRef && b.SType == StackType.Int64) b = Conv(b, VK.Ptr, 0, false, false, false);
            else if (b.SType == StackType.ByRef && a.SType == StackType.Int64) a = Conv(a, VK.Ptr, 0, false, false, false);
            return (a, b);
        }

        /// <summary>The result type of a binary numeric operation (ECMA-335 III.1.5, table III.2), or None.</summary>
        static StackType Numeric(StackType a, StackType b, bool addSub)
        {
            if (a == StackType.Int32 && b == StackType.Int32) return StackType.Int32;
            if (a == StackType.Int64 && b == StackType.Int64) return StackType.Int64;
            if (a == StackType.Float && b == StackType.Float) return StackType.Float;
            if (a is StackType.Int32 or StackType.NativeInt && b is StackType.Int32 or StackType.NativeInt) return StackType.NativeInt;
            if (addSub && a == StackType.ByRef && b is StackType.Int32 or StackType.NativeInt) return StackType.ByRef;
            if (addSub && b == StackType.ByRef && a is StackType.Int32 or StackType.NativeInt) return StackType.ByRef;
            if (addSub && a == StackType.ByRef && b == StackType.ByRef) return StackType.NativeInt;
            return StackType.None;
        }

        void Binary(BinOp op, bool ovf, bool un = false)
        {
            var b = Pop(); var a = Pop();
            (a, b) = LenientOperands(a, b, un);
            var st = Numeric(a.SType, b.SType, op is BinOp.Add or BinOp.Sub);
            if (st == StackType.None || (st == StackType.Float && op is BinOp.And or BinOp.Or or BinOp.Xor or BinOp.DivUn or BinOp.RemUn))
                throw Invalid($"{op} of {a.SType} and {b.SType}");
            VK k = st switch { StackType.Int64 => VK.I64, StackType.Int32 => VK.I32, StackType.Float => a.Kind == VK.F64 || b.Kind == VK.F64 ? VK.F64 : VK.F32, _ => VK.Ptr };
            if (k is VK.F32 or VK.F64) { if (a.Kind != k) a = Conv(a, k, 0, false, false, false); if (b.Kind != k) b = Conv(b, k, 0, false, false, false); }
            var n = Add(Opc.Bin, k, st, st == StackType.ByRef ? (a.SType == StackType.ByRef ? a.Type : b.Type) : null, a, b);
            n.Sub = (byte)op; n.Ovf = ovf; n.Unsigned = un;
            Push(n);
        }

        void Shift(BinOp op)
        {
            var b = Pop(); var a = Pop();
            // (a 64-bit shift amount: its low bits, as CoreCLR's importer narrows it)
            if (b.SType == StackType.Int64 && a.SType is StackType.Int32 or StackType.Int64 or StackType.NativeInt) b = Conv(b, VK.I32, 0, false, false, false);
            if (a.SType is not (StackType.Int32 or StackType.Int64 or StackType.NativeInt) || b.SType is not (StackType.Int32 or StackType.NativeInt))
                throw Invalid($"{op} of {a.SType} by {b.SType}");
            var n = Add(Opc.Bin, a.Kind, a.SType, null, a, b);
            n.Sub = (byte)op;
            Push(n);
        }

        void Compare(CmpOp op) { var b = Pop(); var a = Pop(); Push(CompareWith(op, a, b)); }

        FNode CompareWith(CmpOp op, FNode a, FNode b)
        {
            // (typeof(A) and typeof(B) compared as references: the same Type object exactly when the same type)
            if (a.Op == Opc.TypeOf && b.Op == Opc.TypeOf && a.I == 0 && b.I == 0 && op is CmpOp.Eq or CmpOp.Ne) return Const(VK.I32, (op == CmpOp.Eq) == (a.X == b.X) ? 1 : 0);
            if (CompareBoxWithNull(op, a, b) is { IsNull: false } boxCmp) return boxCmp; // (BoxFolds.cs)
            bool ok = a.SType == b.SType && a.SType != StackType.None
                || a.SType is StackType.Int32 or StackType.NativeInt && b.SType is StackType.Int32 or StackType.NativeInt
                || a.SType is StackType.ByRef or StackType.NativeInt && b.SType is StackType.ByRef or StackType.NativeInt
                // (an object reference with a native int or an int32, most often a null made as ldc.i4.0/conv.i: CoreCLR's
                // importer compares them as addresses)
                || (a.SType == StackType.ObjRef && b.SType is StackType.NativeInt or StackType.Int32 || b.SType == StackType.ObjRef && a.SType is StackType.NativeInt or StackType.Int32)
                // (a byref with an int32, as Roslyn compares a ref with ldc.i4.0: the int32 is a native int here)
                || (a.SType == StackType.ByRef && b.SType == StackType.Int32 || b.SType == StackType.ByRef && a.SType == StackType.Int32);
            if (!ok) throw Invalid($"{op} of {a.SType} and {b.SType}");
            if (a.SType == StackType.ObjRef && b.SType == StackType.ObjRef && op is not (CmpOp.Eq or CmpOp.Ne or CmpOp.GtUn or CmpOp.LtUn)) throw Invalid($"{op} of object references");
            if (a.Kind is VK.F32 or VK.F64 && a.Kind != b.Kind) { a = Conv(a, VK.F64, 0, false, false, false); b = Conv(b, VK.F64, 0, false, false, false); }
            var n = Add(Opc.Cmp, VK.I32, StackType.Int32, Ctx.GetWellKnownType(WellKnownType.Boolean), a, b);
            n.Sub = (byte)op;
            return n;
        }

        FNode LdElem(FNode arr, FNode idx, TypeDesc et)
        {
            if (arr.Kind != VK.Ref || idx.SType is not (StackType.Int32 or StackType.NativeInt)) throw Invalid("ldelem");
            return AddOfType(Opc.LdElem, et, arr, idx).WithX(et);
        }

        void StElem(FNode arr, FNode idx, FNode val, TypeDesc et, bool checkType)
        {
            if (arr.Kind != VK.Ref || idx.SType is not (StackType.Int32 or StackType.NativeInt)) throw Invalid("stelem");
            var n = Add(Opc.StElem, VK.Void, StackType.None, null, arr, idx, Coerce(val, et)).WithX(et);
            n.Ovf = checkType;
        }

        /// <summary>A branch the engine's constant propagation left undecided (ImportFacts.NoWay): neither way yet, the block ends
        /// in a trap. At the fixed point a condition is Top only behind code that never completes, so the trap is never reached;
        /// under IL2NATIVE_DATAFLOW_CHECK=1 it reports itself first (Environment.FailFast with the method), so a contribution a
        /// source failed to make shows by name in the dataflow-mode suites. The report is the rule's replacement: the import loses it once the branch is decided. One message per method,
        /// not per branch: the message is the call's argument, a contribution, and a literal that changed as the method's
        /// branches are decided one by one would not be monotone (it would go from one literal to another).</summary>
        void NoWay()
        {
            if (s_noWayReport && Ctx.SystemModule.GetType("System"u8, "Environment"u8, throwIfNotFound: false) is MetadataType env
                && FailFastOf(env) is { } ff)
            {
                Push(Add(Opc.LdStr, VK.Ref, StackType.ObjRef, Ctx.GetWellKnownType(WellKnownType.String)).WithX(NoWayMessage(I._method)));
                Call(ff, false);
            }
            Terminate(Opc.Unreachable);
        }

        /// <summary>Format lowering:
        /// <c>string.Format(fmt, a[, b[, c]])</c>, and a library SR's <c>SR.Format</c> whose resource keys are off for good
        /// (ResourceStrings.KeysOff), with a constant format of plain holes (<c>{n}</c>, <c>{{</c>, <c>}}</c>: no alignment, no
        /// format string) and every argument a string (or null): string.Concat8 of the pieces. Exact: a string argument
        /// formats as itself and a null one as nothing, there is no provider (so no custom formatter), and Concat8 makes one
        /// new string, or Empty, as the formatter's builder does. A format .NET would refuse is left to the call, which
        /// throws.</summary>
        bool LowerFormat(MethodDesc m)
        {
            var sig = m.Signature;
            if (!IsFormatCall(m)) return false;
            if (S.Count < sig.Length || S[^sig.Length] is not { Op: Opc.LdStr, X: string fmt }) return false;
            int argc = sig.Length - 1;
            var holes = new FNode[argc];
            for (int i = 0; i < argc; i++) holes[i] = S[S.Count - argc + i];
            Il2Native.IL.Reach.Val[]? known = null;
            I._facts?.FormatArgs.TryGetValue(_at, out known);
            if (PlanFormat(Ctx, fmt, holes, known, Il2Native.IL.Reach.RoundFacts.Current != null) is not { } plan) return false;
            var (pieces, nulled, typed, concat, holeOf, byFacts) = plan;
            bool anyTyped = false;
            foreach (var t in typed) if (t != null) { anyTyped = true; break; }
            for (int i = 0; i < argc; i++) Pop();
            DropFolded(Pop());
            for (int i = 0; i < argc; i++) if (nulled[i]) holes[i] = Add(Opc.LdNull, VK.Ref, StackType.ObjRef, Ctx.GetWellKnownType(WellKnownType.Object));
            if (anyTyped && I._method.OwningType is MetadataType { Module: var mod } && mod != Ctx.SystemModule) ProgramTypedHole = true;
            // (each typed hole once, in argument order: FormatHole.Of<T>, the value's ToString() or null)
            for (int i = 0; i < argc; i++)
                if (typed[i] is { } ht && pieces.Contains(i))
                {
                    Push(holes[i]);
                    var inst = Ctx.GetInstantiatedMethod(holeOf!, new Instantiation(ht));
                    Call(inst, false);
                    holes[i] = Pop();
                }
            foreach (var p in pieces)
                Push(p is int idx ? holes[idx] : Add(Opc.LdStr, VK.Ref, StackType.ObjRef, Ctx.GetWellKnownType(WellKnownType.String)).WithX((string)p));
            for (int i = pieces.Count; i < 8; i++) Push(Add(Opc.LdNull, VK.Ref, StackType.ObjRef, Ctx.GetWellKnownType(WellKnownType.Object)));
            Call(concat, false);
            return true;
        }

        /// <summary>The format lowering's decision for a format call (the import's LowerFormat and the engine's evaluation of a kept raw body,
        /// Reach/Dataflow/Skeleton.cs, both call it: what the evaluation declares is what the specialised import makes): its pieces
        /// (literal text, or an argument's index), the arguments proven null, the typed holes (the value type T whose ToString() the hole
        /// is, for an argument that is null or a boxed T), string.Concat8 and FormatHole.Of, and whether a fact decided it (ByFacts: the
        /// raw import, which reads none, did not lower it); null: not lowered. args: the argument nodes after the format; known: the
        /// constant propagation's values of them (ImportFacts.FormatArgs). Inside the dataflow engine and its final view (optimistic) the
        /// argument values are cells still descending, read optimistically: Top (no value yet) and null are a null hole, which formats as
        /// nothing, so the lowering only gains code as a value goes Top, null, a boxed T, and is given up only at Bottom.</summary>
        internal static (List<object> Pieces, bool[] Nulled, TypeDesc?[] Typed, MethodDesc Concat, MethodDesc? HoleOf, bool ByFacts)? PlanFormat<T>(TypeSystemContext ctx, string fmt, IReadOnlyList<T> args, Il2Native.IL.Reach.Val[]? known, bool optimistic) where T : IIrNode<T>
        {
            int argc = args.Count;
            var typed = new TypeDesc?[argc];
            // (an argument proven null: its piece is null, the argument itself still evaluated where it is)
            var nulled = new bool[argc];
            bool byFacts = false;
            for (int i = 0; i < argc; i++)
            {
                var a = args[i];
                if (a.Op == Opc.LdNull || a.Type is { IsString: true }) continue;
                if (optimistic && known != null && known[i].State is Il2Native.IL.Reach.Val.S.Top || optimistic && known != null && known[i].Equals(Il2Native.IL.Reach.Val.Null))
                {
                    nulled[i] = true;
                    byFacts = true;
                    continue;
                }
                // (a box of T here, or the constant propagation's value of the argument: null or exactly a boxed T)
                var t = a.Op == Opc.Box && a.X is TypeDesc bt ? bt
                    : known != null && known[i] is { State: Il2Native.IL.Reach.Val.S.NonNull or Il2Native.IL.Reach.Val.S.Typed, Obj: null, Type: { } kt } ? kt : null;
                if (t == null || !HoleIsToString(t)) return null;
                if (a.Op != Opc.Box) byFacts = true;
                typed[i] = t;
            }
            MethodDesc? holeOf = null;
            if (ctx.SystemModule.GetType("Il2Native.Runtime"u8, "FormatHole"u8, throwIfNotFound: false) is MetadataType holes0)
                foreach (var x in holes0.GetMethods()) if (x.GetName() == "Of") { holeOf = x; break; }
            bool anyTyped = false;
            foreach (var t in typed) if (t != null) { anyTyped = true; break; }
            if (holeOf == null && anyTyped) return null;
            // the pieces: literal text, or an argument's index
            var pieces = new List<object>();
            var lit = new StringBuilder();
            for (int i = 0; i < fmt.Length; i++)
            {
                char ch = fmt[i];
                if (ch == '{')
                {
                    if (i + 1 < fmt.Length && fmt[i + 1] == '{') { lit.Append('{'); i++; continue; }
                    int j = i + 1, idx = 0;
                    while (j < fmt.Length && fmt[j] >= '0' && fmt[j] <= '9' && j - i <= 6) { idx = idx * 10 + (fmt[j] - '0'); j++; }
                    if (j == i + 1 || j >= fmt.Length || fmt[j] != '}' || idx >= argc) return null;
                    if (lit.Length > 0) { pieces.Add(lit.ToString()); lit.Clear(); }
                    pieces.Add(idx);
                    i = j;
                }
                else if (ch == '}')
                {
                    if (i + 1 < fmt.Length && fmt[i + 1] == '}') { lit.Append('}'); i++; continue; }
                    return null;
                }
                else lit.Append(ch);
            }
            if (lit.Length > 0) pieces.Add(lit.ToString());
            if (pieces.Count > 8) return null;
            var concat = ((MetadataType)ctx.GetWellKnownType(WellKnownType.String)).GetMethods().FirstOrDefault(x => x.GetName() == "Concat8" && x.Signature.IsStatic && x.Signature.Length == 8);
            if (concat == null) return null;
            return (pieces, nulled, typed, concat, holeOf, byFacts);
        }

        /// <summary>A value type whose hole in a composite format (no provider, no alignment, no item format) writes what its
        /// ToString() gives: the integer primitives and char, whose ISpanFormattable.TryFormat with an empty format and a
        /// null provider writes the decimal digits with the current culture's negative sign (the char itself), as ToString().</summary>
        static bool HoleIsToString(TypeDesc t) => t.Category is TypeFlags.SByte or TypeFlags.Byte or TypeFlags.Int16 or TypeFlags.UInt16
            or TypeFlags.Int32 or TypeFlags.UInt32 or TypeFlags.Int64 or TypeFlags.UInt64 or TypeFlags.Char && t is MetadataType { IsEnum: false };

        void Call(MethodDesc m, bool virt)
        {
            if (_constrained == null && Importer.ConstantGetter(m) is long cv) { Push(Const(VK.I32, cv)); return; }
            // (a call the constant propagation proved gives a known object: GetType of an exact type, a Type's name)
            // (a constrained call too: the propagation's value is the raw node's, the call as the constraint resolved it; ImportFacts.Folds)
            if (I._facts?.Objects.TryGetValue(_at, out var knownObj) == true)
            {
                _constrained = null;
                for (int i = 0; i < m.Signature.Length + (m.Signature.IsStatic ? 0 : 1); i++) Pop();
                if (knownObj is TypeDesc kt) Push(Add(Opc.TypeOf, VK.Ref, StackType.ObjRef, Ctx.SystemModule.GetType("System"u8, "Type"u8)).WithX(kt));
                else Push(Add(Opc.LdStr, VK.Ref, StackType.ObjRef, Ctx.GetWellKnownType(WellKnownType.String)).WithX((string)knownObj));
                return;
            }
            // (a static call the facts prove pure under its constant arguments: its value, or nothing for a void one)
            // (a static virtual's constrained call too: its value is the constrained type's implementation's, as the raw node calls it)
            if (m.Signature.IsStatic && I._facts?.Calls.TryGetValue(_at, out var cf) == true)
            {
                _constrained = null;
                for (int i = 0; i < m.Signature.Length; i++) Pop();
                if (cf.Kind != VK.Void) Push(Const(cf.Kind, cf.Value));
                return;
            }
            // typeof(T).IsValueType and its kind: known for the instantiation (as the JIT and NativeAOT fold it)
            if (S.Count > 0 && S[^1].Op == Opc.TypeOf && S[^1].I == 0 && !m.Signature.IsStatic && m.Signature.Length == 0 && m.OwningType is MetadataType { Name: var _ } tt0 && tt0.GetName() == "Type"
                && S[^1].X is TypeDesc known && TypeQuery(m.GetName(), known) is bool q)
            {
                DropFolded(Pop());
                Push(Const(VK.I32, q ? 1 : 0));
                return;
            }
            // typeof(A) == typeof(B), both known: a constant (as NativeAOT and ILLink fold it)
            if (m.GetName() is "op_Equality" or "op_Inequality" && m.OwningType is MetadataType ot && ot.GetName() == "Type" && S.Count >= 2
                && S[^1].Op == Opc.TypeOf && S[^2].Op == Opc.TypeOf && S[^1].I == 0 && S[^2].I == 0)
            {
                var b2 = Pop(); var a2 = Pop();
                bool same = a2.X == b2.X;
                DropFolded(b2); DropFolded(a2);
                Push(Const(VK.I32, (m.GetName() == "op_Equality") == same ? 1 : 0));
                return;
            }
            // a stock library's SR.GetResourceString of a constant key: the neutral resource string (Reach/ResourceStrings.cs);
            // the (key, default) form gives the default when the string is the key, as its body does
            if (_constrained == null && Il2Native.IL.Reach.ResourceStrings.IsGetResourceString(m) && S.Count >= m.Signature.Length
                && S[^m.Signature.Length] is { Op: Opc.LdStr, X: string key } && (m.Signature.Length == 1 || S[^1].Op == Opc.LdStr)
                && Il2Native.IL.Reach.ResourceStrings.Value(m, key) is string text)
            {
                var dflt = m.Signature.Length == 2 ? Pop() : default;
                var k = Pop();
                if (!dflt.IsNull && text == key) { DropFolded(k); Push(dflt); return; }
                if (!dflt.IsNull) DropFolded(dflt);
                DropFolded(k);
                Push(Add(Opc.LdStr, VK.Ref, StackType.ObjRef, Ctx.GetWellKnownType(WellKnownType.String)).WithX(text));
                return;
            }
            if (_constrained == null && LowerFormat(m)) return;
            var sig = m.Signature;
            int n = sig.Length + (sig.IsStatic ? 0 : 1);
            var args = new FNode[n];
            for (int i = n - 1; i >= 0; i--) args[i] = Pop();
            for (int i = 0; i < sig.Length; i++) args[i + (sig.IsStatic ? 0 : 1)] = Coerce(args[i + (sig.IsStatic ? 0 : 1)], sig[i]);
            // (`((ISpanFormattable)value).TryFormat(...)` of a generic T that is a value type: a box made for one call, the
            // JIT's and NativeAOT's box-then-interface-call: the value's own method, on a copy of the value in the frame)
            if (_constrained == null && virt && !sig.IsStatic && args[0].Op == Opc.Box && args[0].X is TypeDesc cbt
                && cbt.IsValueType && !cbt.IsNullable && m.IsVirtual && !cbt.ContainsSignatureVariables(treatGenericParameterLikeSignatureVariable: true) && !cbt.IsCanonicalSubtype(CanonicalFormKind.Any) && Unused(args[0]))
            {
                var impl = ResolveOn(cbt, m, false);
                if (impl != null && impl.OwningType == cbt && !impl.Signature.IsStatic && impl.Signature.Length == sig.Length)
                {
                    var box = args[0];
                    int slot = I._body.VarCount;
                    I._body.NewVar(Kinds.Of(cbt), cbt).InFrame = true;
                    var st = Add(Opc.VarSt, VK.Void, StackType.None, null, box.A[0]); st.I = slot;
                    var la = Add(Opc.LocA, VK.Ptr, StackType.ByRef, cbt.MakeByRefType()); la.I = slot;
                    DropFolded(box);
                    args[0] = la; m = impl; virt = false; sig = m.Signature;
                }
            }
            if (_constrained != null)
            {
                var ct = _constrained;
                _constrained = null;
                if (sig.IsStatic)
                {
                    // a static virtual (an interface's static abstract member): the constrained type's own
                    m = ResolveOn(ct, m, true) ?? throw new InvalidProgramException($"{I._method}: {ct} does not implement {m}");
                    virt = false;
                }
                else if (!ct.IsValueType)
                {
                    // (a reference type: the byref this is dereferenced, then a normal virtual call)
                    args[0] = AddOfType(Opc.LdInd, ct, args[0]);
                }
                else
                {
                    var impl = ResolveOn(ct, m, false);
                    if (impl != null && impl.OwningType == ct) { m = impl; virt = false; }
                    else
                    {
                        // the value boxed, and the call made on the box
                        var v = Kinds.IsStruct(ct) ? AddOfType(Opc.LdObj, ct, args[0]).WithX(ct) : AddOfType(Opc.LdInd, ct, args[0]);
                        args[0] = Add(Opc.Box, VK.Ref, StackType.ObjRef, ct, v).WithX(ct);
                    }
                }
            }
            if (!sig.IsStatic && args[0].Kind != VK.Ref && args[0].Kind != VK.Ptr) throw Invalid("a call's this of a " + args[0].Kind);
            var kind = CallKind.Direct;
            if (virt && m.IsVirtual && !m.IsFinal && !(m.OwningType is MetadataType { IsSealed: true }))
                kind = m.OwningType.IsInterface ? CallKind.Interface : CallKind.Virtual;
            // (a receiver of one exact class: its implementation, called directly; the null check stays, Ovf below. Reach/ProgramFacts.cs Devirtualize)
            if (kind != CallKind.Direct && _constrained == null && I._facts?.Devirt.TryGetValue(_at, out var exactImpl) == true) { m = exactImpl; kind = CallKind.Direct; }
            var rt = sig.ReturnType;
            var c = rt.IsVoid ? Add(Opc.Call, VK.Void, StackType.None, null, args) : AddOfType(Opc.Call, rt, args);
            c.X = m; c.Sub = (byte)kind; c.Ovf = virt && !sig.IsStatic;
            if (!rt.IsVoid) Push(c);
        }

        static bool? TypeQuery(string getter, TypeDesc t) => getter switch
        {
            "get_IsValueType" => t.IsValueType,
            "get_IsEnum" => t.IsEnum,
            "get_IsPrimitive" => t.IsPrimitive && !t.IsEnum,
            "get_IsInterface" => t.IsInterface,
            "get_IsArray" => t.IsArray,
            "get_IsByRef" => t.IsByRef,
            "get_IsPointer" => t.IsPointer,
            "get_IsClass" => !t.IsValueType && !t.IsInterface,
            _ => null,
        };

        /// <summary>The method a constrained call reaches on the type (a generic method instantiated as called).</summary>
        MethodDesc? ResolveOn(TypeDesc ct, MethodDesc m, bool isStatic)
        {
            var def = m.HasInstantiation ? m.GetMethodDefinition() : m;
            var algo = Ctx.GetVirtualMethodAlgorithmForType(ct);
            MethodDesc? r;
            if (isStatic)
            {
                r = algo.ResolveInterfaceMethodToStaticVirtualMethodOnType(def, ct) ?? algo.ResolveVariantInterfaceMethodToStaticVirtualMethodOnType(def, ct);
                if (r == null && algo.ResolveInterfaceMethodToDefaultImplementationOnType(def, ct, out var dim) == DefaultInterfaceMethodResolution.DefaultImplementation) r = dim;
            }
            else
            {
                r = def.OwningType.IsInterface ? ct.ResolveInterfaceMethodToVirtualMethodOnType(def) ?? ct.ResolveVariantInterfaceMethodToVirtualMethodOnType(def) : ct.FindVirtualFunctionTargetMethodOnObjectType(def);
                if (r == null && def.OwningType.IsInterface && algo.ResolveInterfaceMethodToDefaultImplementationOnType(def, ct, out var dim) == DefaultInterfaceMethodResolution.DefaultImplementation) r = dim;
            }
            if (r != null && m.HasInstantiation) r = Ctx.GetInstantiatedMethod(r.GetMethodDefinition(), m.Instantiation);
            return r;
        }

        void NewObj(MethodDesc ctor)
        {
            var t = ctor.OwningType;

            var sig = ctor.Signature;
            if (t.IsArray)
            {
                // a multi-dimensional array: its lengths (or lower bounds and lengths) are the constructor's arguments
                var dims = new FNode[sig.Length];
                for (int i = sig.Length - 1; i >= 0; i--) dims[i] = Coerce(Pop(), sig[i]);
                Push(Add(Opc.NewObj, VK.Ref, StackType.ObjRef, t, dims).WithX(ctor));
                return;
            }
            var args = new FNode[sig.Length];
            for (int i = sig.Length - 1; i >= 0; i--) args[i] = Coerce(Pop(), sig[i]);
            if (t.IsValueType) { Push(AddOfType(Opc.NewObj, t, args).WithX(ctor)); return; }
            Push(Add(Opc.NewObj, VK.Ref, StackType.ObjRef, t, args).WithX(ctor));
        }
    }
}

static class NodeExt
{
    public static FNode WithI(this FNode n, long i) { n.I = i; return n; }
    public static FNode WithX(this FNode n, object? x) { n.X = x; return n; }
}
