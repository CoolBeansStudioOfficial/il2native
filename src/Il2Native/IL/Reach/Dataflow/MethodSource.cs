#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using Il2Native.IL.Ir;
using Il2Native.IL.Memory;
using Il2Native.IL.Types;
using Internal.TypeSystem;

// The dependency source over today's imports and method summaries: the program
// reached from its roots by the engine, with the facts as cells in the same fixed point.
// - MethodNode: the method's import (IL, SCCP, the import with its decisions) reads the facts through RoundFacts,
//   which reads the engine's cells through the node's view: each read recorded, so that the import is made
//   again when what it read descends. Its dependencies are the calls whose blocks are executable under what it read, the
//   slots it calls, the types it makes and the static constructors it may start; its contributions are what
//   ProgramFacts.Merge records in a round: each call's arguments, each field store, each static written, its return, the
//   types Unsafe.As reinterprets, and Bottom for the arguments of what it reaches other than by a call it saw.
// - ConstructedNode: the type is added to the constructed set ('x' all) and to the set under each of its bases and
//   interfaces ('c'); its finalizer.
// - SlotUseNode: the slot's implementations over the constructed types (dynamic: read from the constructed set, and found
//   again as it grows); each is added to the slot's set ('i'), and its arguments are unknown (a dispatch).
// - InitNode: the static constructor, unless the compiler runs it at compile time (Lower/Preinit): then the objects it
//   leaves are constructed and their stores are field contributions; it is reached after all when a reference static it
//   sets is written by reached code (a read of 'w').
// - RootNode: the entry, the exports, the plugins' and the state exports, string (the runtime's own allocation).
// - GvmUseNode: an instantiated generic virtual slot's use, resolved as a SlotUseNode over the instantiated slot (piece
//   reflect's source may add more, into the same 'i' cell).
// Every source that handles a node runs for it (Engine); the other pieces add to a method's processing through
// IImportFacet (Facets, after the import). A helper a fact-guarded rule (the idioms) put in place of a call is declared
// through IDepSink.Replacement, from its individual import's observations. Lowering is still fed by the rounds (piece needs makes the switch).
// il2native's code.
namespace Il2Native.IL.Reach.Dataflow;

/// <summary>What the method source needs of the compiler beyond IReachHost (Lower/IlCompiler's part in this file).</summary>
public interface IDataflowHost : IReachHost
{
    ProgramFacts ProgramFacts { get; }
    TypeSystemContext TypeSystem { get; }
    internal ImportedMethod? ImportObserved(MethodDesc method) => Import(method);
    /// <summary>The compile-time run of a type's static constructor: the statics it leaves (null: it cannot run at compile time).</summary>
    PreinitStatics? Preinit(MetadataType t);
    /// <summary>The methods code outside the program calls: the entry, the exports, the plugins' and the state exports.</summary>
    IEnumerable<MethodDesc> Roots(MethodDesc? entry);
}

/// <summary>A static constructor run at compile time: each static's value as a fact (null: not one), whether a reference
/// static is set (a later store makes the constructor run after all), and the objects it leaves with their field stores.
/// Refused: the compile refused it since (Lower/Preinit Refuse, by lowering between the engine's runs), so the constructor
/// runs at run time after all; the objects and stores stay declared, so a resumed run keeps what it had.</summary>
public sealed record PreinitStatics(
    IReadOnlyList<(FieldDesc Field, bool Counted)> Statics,
    IReadOnlyList<TypeDesc> Objects,
    IReadOnlyList<(FieldDesc Field, Val Value)> Stores,
    bool Refused = false);

public sealed class MethodSource : IDependencySource
{
    internal static readonly Cell AllConstructed = new('x', "all");
    readonly IDataflowHost _host;
    readonly RoundFacts _view;
    readonly IReadOnlyList<MethodDesc> _roots;
    public int Imports, Hits;
    /// <summary>The other pieces' additions to a method's processing, in a fixed order (needs, reflect, generics), called after
    /// the import on its thread, before the body is dropped.</summary>
    public readonly List<IImportFacet> Facets = [];

    public MethodSource(IDataflowHost host, IReadOnlyList<MethodDesc> roots)
    {

        _host = host;
        _roots = roots;
        var p = host.ProgramFacts;
        // (the engine's view of the facts: every read a cell of the engine, through the node being processed)
        _view = new RoundFacts { Optimistic = true, PreinitValue = p.PreinitStatic, HasPrimitiveReceiverFacts = !DispatchFacts.Off };
        p.Previous = _view;
        // (the idioms run in the engine: their fact-guarded rules are monotone and declare their helpers as replacements)
        p.NoIdioms = false;
    }

    public bool Handles(DepNode n) => n is MethodNode or ConstructedNode or SlotUseNode or SlotSetNode or GvmUseNode or InitNode or RootNode;

    public void Dependencies(DepNode n, IFactView facts, IDepSink sink)
    {
        var before = RoundFacts.Current;
        RoundFacts.Current = facts;
        try
        {
            switch (n)
            {
                case MethodNode { Method: var m }: Method(m, facts, sink); break;
                case ConstructedNode { Type: var t }: Constructed(t, sink); break;
                case SlotUseNode { Slot: var slot }: Slot(slot, facts, sink); break;
                case SlotSetNode { Slot: var slot }: Slot(slot, facts, sink, use: false); break;
                case GvmUseNode { Slot: var def, Inst: var inst }: Slot(_host.TypeSystem.GetInstantiatedMethod(def, inst), facts, sink); break;
                case InitNode { Type: var t }: Init(t, sink); break;
                case RootNode:
                    if (_view.HasPrimitiveReceiverFacts) sink.Contribute(DispatchFacts.PrimitiveReceiverProvider, Val.Of(1));
                    foreach (var m in _roots) { sink.Static(new MethodNode(m), "root"); Unknown(m, sink); }
                    sink.Static(new ConstructedNode(StringType), "the runtime's strings");
                    break;
            }
        }
        finally { RoundFacts.Current = before; }
    }

    TypeDesc StringType => _host.TypeSystem.GetWellKnownType(WellKnownType.String);

    /// <summary>A method reached other than by a call the import saw (a root, a dispatch, a function pointer, a finalizer):
    /// its arguments are not known, and its 'u' cell is Bottom.</summary>
    static void Unknown(MethodDesc m, IDepSink sink)
    {
        sink.Contribute(new Cell('u', m), Val.Bottom);
        DispatchFacts.UnknownReceiver(m, sink);
        int n = m.Signature.Length + (m.Signature.IsStatic ? 0 : 1);
        for (int i = 0; i < n; i++) sink.Contribute(new Cell('a', m, i), Val.Bottom);
    }

    /// <summary>Which of the final body's calls (MethodSummary.Calls) lie in a block its constant propagation found executable:
    /// the first import's, when the final body is the first (no facts to import it again with), else the final body solved
    /// under the facts as they stand. A call no node of an executable block names is out, whether its nodes lie in blocks found
    /// not executable or the final body has none (an earlier import put it there); Generics.New's constructor, which no node
    /// names, is added where its Generics.New call is. Meets: each executable direct call's and constructor call's argument values under
    /// that propagation, in node order (what MethodSummary.ArgMeets records of the first body, here of the final one:
    /// a call's arguments come from the body the call is in).</summary>
    /// Slots: the same for the virtual and interface calls and ldvirtftn (a slot use only in blocks found not executable is out).
    /// Constructs: the same for the types a newobj, newarr or box makes. Initializes: the same for MethodSummary.Initializes. Statics: the same for the static fields
    /// read, written or addressed (StaticsRead, StaticsWritten).
    (Func<MethodDesc, bool> Executable, List<(MethodDesc Callee, Val[] Args)> Meets, Func<MethodDesc, bool> Slots, Func<TypeDesc, bool> Constructs, Func<TypeDesc, bool> Initializes, Func<FieldDesc, bool> Statics) ExecutableCalls(Body body, (Body Body, Sccp Analysis)? first, IFactView facts, IDepSink sink)
    {
        var sccp = first is { } f && ReferenceEquals(f.Body, body) ? f.Analysis : Sccp.Solve(body, _host.ProgramFacts);
        var exec = new HashSet<Block>(sccp.ExecutableBlocks);
        var owner = body.Method.OwningType;
        HashSet<MethodDesc> calls = [], slots = [];
        HashSet<TypeDesc> made = [], inits = [];
        HashSet<FieldDesc> statics = [];
        var meets = new List<(MethodDesc, Val[])>();
        // (what MethodSummary.Edges records, block by block, kept only for the executable blocks: declared means "the final
        // body makes it in executable code", and absent counts as unexecutable.)
        foreach (var b in body.Blocks)
        {
            if (!exec.Contains(b)) continue;
            foreach (var n in b.Code)
            {
                switch (n.Op)
                {
                    case Opc.NewObj when n.X is MethodDesc nm:
                        made.Add(nm.OwningType);
                        if (nm.OwningType is MetadataType { IsBeforeFieldInit: false } ct && !ct.IsString) inits.Add(ct);
                        break;
                    case Opc.NewArr when n.Type is ArrayType at: made.Add(at); break;
                    case Opc.Box when n.X is TypeDesc bt: made.Add(bt.IsNullable ? bt.Instantiation[0] : bt); break;
                    case Opc.LdSFld or Opc.LdSFldA or Opc.StSFld when n.X is FieldDesc sf:
                        statics.Add(sf);
                        if (sf.OwningType != owner) inits.Add(sf.OwningType);
                        break;
                }
                if (n.X is not MethodDesc md) continue;
                calls.Add(md);
                if (n.Op == Opc.NewObj && md.OwningType is not ArrayType) calls.Add(_host.ConstructorTarget(md));
                // A callable name lookup may produce array metadata even when
                // no array of that type can be allocated. Read the actual SSA
                // operand, not the nearest string token in IL.
                if ((n.Op is Opc.Call or Opc.LdFtn) && ArrayTypeNameFacts.IsTypeGetType(md) &&
                    body.Method.OwningType is MetadataType caller && caller.Module != _host.TypeSystem.SystemModule)
                {
                    var name = n.Op == Opc.Call ? sccp.Operand(n, 0) : Val.Bottom;
                    if (name.Obj is string text)
                        foreach (int rank in ArrayTypeNameFacts.NameRanks(text))
                            sink.Static(new ReflectiveArrayRankDemandNode(md, ReflectiveArrayRankUse.Metadata, rank), "a type name's array metadata rank");
                    else if (name.State is not Val.S.Top and not Val.S.Const)
                        sink.Static(new ReflectiveArrayRankDemandNode(md, ReflectiveArrayRankUse.Metadata), "an unknown type name's array metadata rank");
                }
                if ((n.Op is Opc.Call or Opc.LdFtn or Opc.LdVirtFtn) &&
                    ArrayTypeNameFacts.IsMakeArrayType(md) &&
                    body.Method.OwningType is MetadataType rankCaller && rankCaller.Module != _host.TypeSystem.SystemModule)
                {
                    var value = n.Op == Opc.Call ? sccp.Operand(n, 1) : Val.Bottom;
                    var known = n.Op == Opc.Call && sccp.Operand(n, 0).Obj is
                        MetadataType { IsValueType: false, IsGenericDefinition: false, IsByRefLike: false } element &&
                        !element.ContainsSignatureVariables(treatGenericParameterLikeSignatureVariable: true) &&
                        !element.IsCanonicalSubtype(CanonicalFormKind.Any) ? element : null;
                    if (value.IsInt(out long min, out long max))
                    {
                        // Ranks outside this closed range always throw.
                        int firstRank = (int)Math.Clamp(min, 1, ArrayTypeNameFacts.MaxArrayRank + 1);
                        int lastRank = (int)Math.Clamp(max, 0, ArrayTypeNameFacts.MaxArrayRank);
                        for (int rank = firstRank; rank <= lastRank; rank++)
                            sink.Static(new ReflectiveArrayRankDemandNode(md, ReflectiveArrayRankUse.Metadata, rank, known?.MakeArrayType(rank)), "a reachable Type.MakeArrayType rank");
                    }
                    else if (value.State != Val.S.Top)
                        sink.Static(new ReflectiveArrayRankDemandNode(md, ReflectiveArrayRankUse.Metadata), "an unknown Type.MakeArrayType rank");
                }
                if ((n.Op is Opc.Call or Opc.LdFtn) && ArrayTypeNameFacts.IsRankedCreateInstance(md) &&
                    body.Method.OwningType is MetadataType allocationCaller && allocationCaller.Module != _host.TypeSystem.SystemModule)
                    ArrayTypeNameFacts.DeclareAllocationRank(md, n, sccp, sink);
                if (n.Op == Opc.Call && (CallKind)n.Sub != CallKind.Direct || n.Op == Opc.LdVirtFtn)
                    if (n.Op != Opc.Call || n.A.Length == 0 || ProgramFacts.NoExactDevirt ||
                        HasReceiver(body.Method, n.A[0], sccp.Operand(n, 0), facts))
                        slots.Add(md);
                if (n.Op == Opc.Call && (CallKind)n.Sub == CallKind.Direct)
                {
                    // (Generics.New<T..>("Name`n"): no node names the constructor it calls, MethodSummary.NewByName)
                    if (MethodSummary.NewByName(md, n) is { } byName) { calls.Add(byName); made.Add(byName.OwningType); }
                    if (!md.IsStaticConstructor && (md.Signature.IsStatic || md.IsConstructor || md.OwningType.IsValueType) && md.OwningType is MetadataType { IsBeforeFieldInit: false } it) inits.Add(it);
                    var ops = new Val[n.A.Length];
                    for (int i = 0; i < ops.Length; i++) ops[i] = sccp.Operand(n, i);
                    if (ops.Length is >= 2 and <= 4 && ops[0].Obj is TypeDesc &&
                        ArrayTypeNameFacts.KnownReflectiveArrayConstruction(md, ops) is { } reflectiveArray)
                        sink.Replacement(new ConstructedNode(reflectiveArray), "fixed-rank reflective array allocation");
                    if (ops.Length == 2 && ArrayTypeNameFacts.OpenVectorAllocation(md, ops) is { } vectorContext)
                    {
                        if (ArrayTypeNameFacts.CanonicalVectorFamilyEnabled)
                        {
                            InstantiationSource.MadeArrayFamily(vectorContext, sink, "canonical vector for a reachable reflective allocation");
                            // Its unknown represented element can be a runtime-made pointer.
                            // This is an allocation alternative, not a reflection-table use.
                            if (!ArrayTypeNameFacts.MadePointersDisabled)
                                sink.Replacement(new ConstructedNode(vectorContext.CanonType.MakePointerType().MakeArrayType()),
                                    "canonical pointer vector for a reachable reflective allocation");
                        }
                        if (!ArrayTypeNameFacts.UniversalArraysDisabled && IlContext.UniversalActive)
                            sink.Replacement(new ConstructedNode(vectorContext.UniversalCanonType.MakeArrayType()),
                                "universal vector for a reachable reflective allocation");
                    }
                    if (!md.Signature.IsStatic && ops.Length > 0 && body.Method.OwningType is MetadataType lt && lt.GetName() == "LightCompiler" &&
                        (body.Method.GetName(), md.GetName()) is
                            ("TryPushLabelBlock", "GetEnumerator") or ("CompileDebugInfoExpression", "get_FileName") or
                            ("CompileLoopExpression", "GetLabel") or ("CompileListInit", "get_Count") or
                            ("CompileMemberInit", "GetEnumerator") or ("ReferenceLabel", "Reference") || !md.Signature.IsStatic && ops.Length > 1 && md.OwningType is MetadataType dst && dst.GetName() == "LightCompiler" && md.GetName() is "CompileListInit" or "CompileMemberInit" or "ReferenceLabel")
                    {
                        string Describe(Node? node, int depth)
                        {
                            if (node == null) return "-";
                            var v = sccp.ValueOf(node);
                            string desc = $"{node.Id}:{node.Op}({node.X ?? node.I})={v.State}:{v}";
                            if (node.Op == Opc.Arg)
                            {
                                var formal = sccp.ValueOf(node); // no extra Scan subscription
                                // var formal = facts.Value(new Cell('a', body.Method, (int)node.I));
                                desc += $"[formal={formal.State}:{formal}]";
                            }
                            if (node.Op == Opc.Call && node.X is MethodDesc producer)
                            {
                                var ret = sccp.ValueOf(node); // no extra Scan subscription
                                // var ret = facts.Value(new Cell('r', producer));
                                desc += $"[kind={(CallKind)node.Sub}]";
                            }
                            return depth == 0 || node.A.Length == 0 ? desc :
                                desc + "<" + string.Join(",", node.A.Take(4).Select(n => Describe(n, depth - 1))) + ">";
                        }
                        Console.Error.WriteLine($"receiver witness {body.Method} -> {md} at {n.Id}: {ops[0].State}:{ops[0]} {string.Join(" | ", n.A.Take(2).Select(x => Describe(x, 3)))}");
                    }
                    meets.Add((md, ops));
                }
                else if (n.Op == Opc.NewObj)
                {
                    var ops = new Val[n.A.Length + 1];
                    ops[0] = Val.NonNull;
                    for (int i = 0; i < n.A.Length; i++) ops[i + 1] = sccp.Operand(n, i);
                    meets.Add((md, ops));
                }
            }
        }
        return (calls.Contains, meets, slots.Contains, made.Contains, inits.Contains, statics.Contains);
    }

    // SCCP may see Top when the receiver's constructed-class inventory is
    // empty. A live caller's argument still declares the dispatch as possible.
    // This keeps the slot, not a fictitious constructed class or exact target.
    internal static bool HasReceiver(MethodDesc owner, Node operand, Val refined, IFactView facts) =>
        refined.State != Val.S.Top ||
        operand is { Op: Opc.Arg, I: var index } && facts.Value(new Cell('a', owner, (int)index)).State != Val.S.Top;



    /// <summary>An instance method no way in has passed a receiver to yet: its `this` cell is Top.</summary>
    internal static bool NoReceiver(MethodDesc m, IFactView facts) => !m.Signature.IsStatic && facts.Value(new Cell('a', m, 0)).State == Val.S.Top;

    static readonly bool s_noReplacedReturns = Environment.GetEnvironmentVariable("IL2NATIVE_NO_REPLACED_RETURNS") == "1";
    static readonly bool s_noReplacedSlots = Environment.GetEnvironmentVariable("IL2NATIVE_NO_REPLACED_SLOTS") == "1";
    static readonly bool s_noReplacedSlotSets = Environment.GetEnvironmentVariable("IL2NATIVE_NO_REPLACED_SLOT_SETS") == "1";

    /// <summary>IL2NATIVE_CONSTANT_ARGS_BREAK=1 (test switch, the rule broken): a method whose address is taken (ldftn) is
    /// not counted as reached other than by the calls seen, so its arguments are the direct calls' alone.</summary>
    static readonly bool s_constantArgsBreak = Environment.GetEnvironmentVariable("IL2NATIVE_CONSTANT_ARGS_BREAK") == "1";
    static readonly bool s_noThunkArgs = System.Environment.GetEnvironmentVariable("IL2NATIVE_NO_THUNK_ARGS") == "1";

    void Method(MethodDesc m, IFactView facts, IDepSink sink)
    {
        // (an intrinsic is expanded where it is called; its own body is never lowered: as the worklist)
        if (_host.LoweredInline(m)) { sink.Contribute(new Cell('r', m), Val.Bottom); return; }
        // (a record's invoke thunk is called only through its table slot, by RuntimeMethodInfo.InternalInvoke and its kin, with
        // arguments no call holds: unknown, as a root's. Lowering makes the thunk for each listed member once the invoker is
        // reached (MemberRecords.InvokerReached), so the member's body runs with whatever Invoke passes; f449: string.ToUpper,
        // listed in string's record and invoked by the expression interpreter, had Top arguments and its ASCII path folded to
        // unreachable. IL2NATIVE_NO_THUNK_ARGS=1: not)
        if (!s_noThunkArgs && m is Il2Native.IL.Lower.ReflectionThunk) Unknown(m, sink);
        // (an instance method runs only on an object: while no way in has passed a receiver (`this` Top) its body cannot run, so
        // it is not imported; it is once the cell descends. A call on null passes Null and imports.
        // Lowering lowers such a method as a trap, Result.NoReceiver.)
        if (NoReceiver(m, facts)) return;
        System.Threading.Interlocked.Increment(ref Imports);
        var imported = _host.ImportObserved(m);
        var observations = imported?.TakeObservations();
        // (not imported, or substituted: no return fact, so callers do not wait on a Top return forever)
        if (imported is not { Summary: { } s } u) { sink.Contribute(new Cell('r', m), Val.Bottom); return; }
        foreach (var f in Facets) f.Imported(m, u, s, facts, sink);
        // (the calls a fact-guarded rule replaced: kept on the summary, which a cache hit gives back without the rule running)
        foreach (var (x, slot) in observations?.Replaced ?? Array.Empty<(MethodDesc, bool)>())
        {
            if (!s.ReplacedCalls.Contains(x)) s.ReplacedCalls.Add(x);
            if (slot && !s.ReplacedSlots.Contains(x)) s.ReplacedSlots.Add(x);
        }
        Func<MethodDesc, bool>? executable = null, executableSlot = null;
        Func<TypeDesc, bool>? executableMade = null, executableInit = null;
        Func<FieldDesc, bool>? executableStatic = null;
        var meets = s.ArgMeets;
        if (u.Body != null) (executable, meets, executableSlot, executableMade, executableInit, executableStatic) =
            ExecutableCalls(u.Body, observations?.FirstAnalysis, facts, sink);
        // (a called method's cells are never left Top: a declared call without arguments recorded here gets Bottom for each)
        var met = new HashSet<MethodDesc>();
        foreach (var x in meets) met.Add(x.Callee);
        u.Body = null;
        // (the calls of the final body, the one lowering lowers, in the blocks its constant propagation found executable,
        // and function pointers; a call the facts introduced counts, one they removed is gone. A helper a
        // fact-guarded rule put in place of a call is a replacement.)
        var declared = new HashSet<MethodDesc>();
        foreach (var c in InCallOrder(observations?.Introduced ?? Array.Empty<MethodDesc>(), s.Calls))
        {
            // (a helper is declared only if the final body calls it in a block its propagation found executable: not one in an
            // unexecutable block (00:54), nor one the final body lacks, because an import that a later one replaced, for
            // example a block pruned by NoWay, put it in place.)
            if (executable != null && !executable(c)) continue;
            if (!declared.Add(c)) continue;
            sink.Replacement(new MethodNode(c), "fact-guarded replacement");
            // (a helper the final body calls in executable code has its arguments met there; one called only in code its
            // propagation found not executable has none: unknown.)
            if (!met.Contains(c)) Unknown(c, sink);
        }
        // (a call of the final body that the first body's executable code does not make (MethodSummary.Direct and the
        // constructors' targets: known on a cache hit too) was introduced by the facts the import read: a devirtualized
        // target, Concat8, a format hole. It is a replacement, as are its argument contributions.)
        var firstCalls = new HashSet<MethodDesc>(s.Direct);
        foreach (var d in s.Direct) if (d.IsConstructor && d.OwningType is not ArrayType) firstCalls.Add(_host.ConstructorTarget(d));
        foreach (var c in s.Calls)
        {
            if (declared.Contains(c)) continue;
            if (executable != null && !executable(c) && !s.FunctionPointers.Contains(c)) continue;
            declared.Add(c);
            if (firstCalls.Contains(c) || s.FunctionPointers.Contains(c)) sink.ManagedDependency(new MethodNode(c), "call");
            else sink.ManagedDependency(new MethodNode(c), "call the facts introduced", replacement: true);
            if (!met.Contains(c)) Unknown(c, sink);
        }
        foreach (var t in s.Initializes) if (executableInit == null || executableInit(t)) sink.Static(new InitNode(t), "static use");
        foreach (var f in s.StaticsRead) if (executableStatic == null || executableStatic(f)) sink.Static(new InitNode(f.OwningType), "static read");
        foreach (var f in s.StaticsWritten) if (executableStatic == null || executableStatic(f)) sink.Static(new InitNode(f.OwningType), "static written");
        foreach (var t in s.Constructs) if (executableMade == null || executableMade(t)) sink.Static(new ConstructedNode(t), "new");
        foreach (var slot in s.Slots)
            if (executableSlot == null || executableSlot(slot))
                sink.Static(slot.HasInstantiation && !slot.IsGenericMethodDefinition ? new GvmUseNode(slot.GetMethodDefinition(), slot.Instantiation) : new SlotUseNode(slot), "callvirt");
        // (once a mark can be set, every destroy calls ObjectMarks.OnDestroy and a finalizable one OnFinalize: Solver.MarksReached)
        if (m.GetName() == "SetAt" && m.OwningType is MetadataType om && om.GetName() == "ObjectMarks" && om.GetNamespace() == "Il2Native.Runtime")
            foreach (var x in om.GetMethods()) if (x.GetName() is "OnDestroy" or "OnFinalize") { sink.ManagedDependency(new MethodNode(x), "object marks"); Unknown(x, sink); }

        // (the facts: what ProgramFacts.Merge records, as contributions to the cells; the arguments from the final body)
        foreach (var (c, args) in meets)
            for (int i = 0; i < args.Length; i++) sink.Contribute(new Cell('a', c, i), args[i]);
        // (each dispatch's arguments, for the slot's implementations: DispatchFacts, values')
        DispatchFacts.Contribute(s, u.Facts, sink, executable);
        // (a P/Invoke the runtime serves: the server is called with the call's arguments, and its return is the call's;
        // ProgramFacts.Merge's native facts, on in the engine)
        if (_host.ProgramFacts.Native is { } native && !ProgramFacts.NoNativeFactsAtAll)
            foreach (var (c, args) in meets)
                if (ProgramFacts.Opaque(c) && native(c) is { } nt && !ProgramFacts.Opaque(nt) && nt.Signature.Length == c.Signature.Length && nt.Signature.IsStatic == c.Signature.IsStatic)
                {
                    sink.Static(new MethodNode(nt), "native server of " + c);
                    for (int i = 0; i < args.Length; i++) sink.Contribute(new Cell('a', nt, i), args[i]);
                }
        foreach (var (f, v, address) in s.FieldStores) sink.Contribute(new Cell('f', f), address ? Val.Bottom : v);
        foreach (var f in s.StaticsWritten)
        {
            sink.Contribute(new Cell('w', f), Val.Bottom);
            sink.Contribute(new Cell('w', f.GetTypicalFieldDefinition()), Val.Bottom);
        }
        if (!s_constantArgsBreak) foreach (var fm in s.FunctionPointers) Unknown(fm, sink);
        foreach (var t in s.Aliased) sink.Add(RoundFacts.AliasedCell, t);
        sink.Contribute(new Cell('r', m), s.Return ?? Val.Bottom);
        sink.Contribute(new Cell('h', m), Val.Bottom);
        // (an intrinsic expanded where it is called is never a MethodNode: its return fact is Bottom, so a caller's code after
        // the call does not wait on a Top return forever)
        foreach (var x in s.Intrinsics) sink.Contribute(new Cell('r', x), Val.Bottom);
        // (a delegate's Invoke is runtime-implemented and never a node either (a call of it calls whatever the delegate holds):
        // its return fact is Bottom, as the rounds read a return no import gave; left Top, a caller that returns what the
        // delegate returns would fold to its other returns, MethodBaseInvoker.InvokeWithNoArgs to null)
        // (a call a fact-guarded rule replaced: its return is Bottom, as no node may have imported it while every call was replaced;
        // left Top, the call that comes back once the guard fails would make the code after it not executable, a lost
        // dependency, StreamWriter.Flush's after the console idiom's _isThrowException went 0 to 0..1; IL2NATIVE_NO_REPLACED_RETURNS=1: not)
        if (!s_noReplacedReturns) foreach (var x in s.ReplacedCalls) sink.Contribute(new Cell('r', x), Val.Bottom);
        // (a virtual call a fact-guarded rule replaced keeps its slot's use declared while the rule holds: when the guard fails, the
        // stock call that comes back devirtualizes over the slot's implementations; with none declared its read finds none, NoWay
        // prunes the code after it, and the node loses dependencies it had (f794's StreamWriter.Flush after the console idiom's
        // _isThrowException went 0 to 0..1). Lead 003729, option (a): a guard that reads the slot cannot stay monotone (c).
        // IL2NATIVE_NO_REPLACED_SLOTS=1: not)
        // (the slot's implementations are needed as facts only, for the read of the stock call that comes back: a slot set, which marks
        // none of them. A slot use marked the stock encoder's whole path live while the rule held, 39 KB of hello. A generic virtual
        // slot keeps its use. IL2NATIVE_NO_REPLACED_SLOT_SETS=1: a slot use, as lead 003729 wrote it)
        if (!s_noReplacedSlots)
            foreach (var x in s.ReplacedSlots)
                sink.Static(x.HasInstantiation && !x.IsGenericMethodDefinition ? new GvmUseNode(x.GetMethodDefinition(), x.Instantiation)
                    : s_noReplacedSlotSets ? new SlotUseNode(x) : new SlotSetNode(x), "slot of a replaced call");
        foreach (var intrinsic in s.Intrinsics)
            if (Il2Native.IL.Lower.IlCompiler.DynamicDelegateStorageKey(intrinsic) is { } storage
                && (executable == null || executable(intrinsic)))
                sink.Static(new KeyNode(storage), "dynamic delegate storage demand");
        foreach (var dt in s.DelegateInvokes)
            foreach (var x in dt.GetMethods())
                if (Il2Native.IL.Lower.IlCompiler.IsDelegateInvoke(x)) sink.Contribute(new Cell('r', x), Val.Bottom);
    }

    void Constructed(TypeDesc t, IDepSink sink)
    {
        sink.Add(AllConstructed, t);
        for (TypeDesc? b = t; b != null; b = b.BaseType) sink.Add(new Cell('c', b), t);
        foreach (var i in t.RuntimeInterfaces) sink.Add(new Cell('c', i), t);
        foreach (var m in _host.TypeEdges(t)) { sink.ManagedDependency(new MethodNode(m), "type edge"); Unknown(m, sink); }
    }

    // (a slot's implementations found so far and how far into the constructed list it looked: the list only grows, so the
    // next processing looks at the new types only, and declares the ones before again)
    readonly Dictionary<MethodDesc, (int UpTo, List<(TypeDesc Type, MethodDesc Impl)> Impls)> _slots = new();
    readonly List<TypeDesc> _constructed = [];
    Il2Native.IL.Lower.DispatchIndex? _index;

    /// <summary>The introduced helpers in the order of the summary's calls, the ones it doesn't call last by name (a stable
    /// sort: equal keys keep the set's order).</summary>
    static List<MethodDesc> InCallOrder(IReadOnlyCollection<MethodDesc> introduced, List<MethodDesc> calls)
    {
        var keyed = new List<(int At, string Name, int Pos, MethodDesc M)>(introduced.Count);
        foreach (var x in introduced) keyed.Add((calls.IndexOf(x) is var i and >= 0 ? i : int.MaxValue, x.ToString()!, keyed.Count, x));
        keyed.Sort(static (a, b) => a.At != b.At ? a.At.CompareTo(b.At) : string.CompareOrdinal(a.Name, b.Name) is var c && c != 0 ? c : a.Pos.CompareTo(b.Pos));
        var l = new List<MethodDesc>(keyed.Count);
        foreach (var k in keyed) l.Add(k.M);
        return l;
    }

    static readonly bool s_noCanonSlots = Environment.GetEnvironmentVariable("IL2NATIVE_NO_CANON_SLOTS") == "1";

    /// <summary>A canonical slot's implementations on an exact type: the slot on each of its bases (interfaces, for an interface
    /// owner) of the owner's definition and canonical form (Memory/Solver.cs CanonDispatch's rule).</summary>
    List<MethodDesc> CanonImpls(TypeDesc x, MethodDesc slot, InstantiatedType owner)
    {
        var r = new List<MethodDesc>();
        if (x.IsCanonicalSubtype(CanonicalFormKind.Any)) return r;
        var kind = owner.IsCanonicalSubtype(CanonicalFormKind.Universal) ? CanonicalFormKind.Universal : CanonicalFormKind.Specific;
        var def = owner.GetTypeDefinition();
        var canon = owner.ConvertToCanonForm(kind);
        void Try(TypeDesc c)
        {
            if (c is not InstantiatedType it || c == owner || c.GetTypeDefinition() != def || c.ConvertToCanonForm(kind) != canon) return;
            var sl = c.Context.GetMethodForInstantiatedType(slot.GetTypicalMethodDefinition(), it);
            if (slot.HasInstantiation) sl = c.Context.GetInstantiatedMethod(sl, slot.Instantiation);
            if (_host.Resolve(x, sl) is { } m && !r.Contains(m)) r.Add(m);
        }
        if (owner.IsInterface) foreach (var i in x.RuntimeInterfaces) Try(i);
        else for (var b = x.BaseType; b != null; b = b.BaseType) Try(b);
        return r;
    }

    void Slot(MethodDesc slot, IFactView facts, IDepSink sink, bool use = true)
    {
        var all = facts.Set(AllConstructed);
        if (_constructed.Count < all.Count)
        {
            int skip = _constructed.Count, k = 0;
            foreach (TypeDesc t in all) if (k++ >= skip) _constructed.Add(t);
        }
        int n = all.Count;
        if (!_slots.TryGetValue(slot, out var st)) st = (0, []);
        if (st.UpTo < n)
        {
            _index ??= new Il2Native.IL.Lower.DispatchIndex(_host.DispatchDefs);
            HashSet<TypeDesc>? found = null;
            foreach (int i in _index.Candidates(_constructed, slot.OwningType, st.UpTo, n))
                if (_host.Resolve(_constructed[i], slot) is { } impl) { st.Impls.Add((_constructed[i], impl)); (found ??= []).Add(_constructed[i]); }
            // (a slot whose owner is canonical (shared code's Base<__Canon>.Hit, ISink<__Canon>.Put) is called on objects of exact
            // types (Sub<R3>) that no CanCastTo takes to it: the slot as each of the type's own bases or interfaces with the same
            // canonical form has it, as the memory solve takes it (Memory/Solver.cs CanonDispatch; f598: the calls had no
            // implementations, their returns were folded and long.ToString read its small-number table out of range).
            // IL2NATIVE_NO_CANON_SLOTS=1: not)
            if (!s_noCanonSlots && slot.OwningType is InstantiatedType ow && ow.IsCanonicalSubtype(CanonicalFormKind.Any))
                for (int i = st.UpTo; i < n; i++)
                    if (found == null || !found.Contains(_constructed[i]))
                        foreach (var impl in CanonImpls(_constructed[i], slot, ow)) st.Impls.Add((_constructed[i], impl));
            st = (n, st.Impls);
            _slots[slot] = st;
        }
        foreach (var (t, impl) in st.Impls)
        {
            // (a slot set: the implementations as facts only, nothing calls them through it)
            if (!use) { sink.Add(new Cell('i', slot), impl); continue; }
            sink.ManagedDependency(new MethodNode(impl), "implementation on " + t);
            sink.Add(new Cell('i', slot), impl);
            // (the calls' arguments while every dispatch of the slot is a call the imports saw: DispatchFacts, values')
            if (DispatchFacts.Arguments(slot, impl, t, facts, sink)) sink.Contribute(new Cell('u', impl), Val.Bottom);
            else Unknown(impl, sink);
        }
    }

    void Init(TypeDesc t, IDepSink sink)
    {
        if (t is not MetadataType { HasStaticConstructor: true } mt || mt.GetStaticConstructor() is not { } cctor) return;
        if (_host.Preinit(mt) is { } pre)
        {
            // (the objects it leaves and their stores are there whether or not it runs at compile time in the end: declared
            // always, so the dependencies only grow when a store below makes it run after all)
            foreach (var o in pre.Objects) sink.Static(new ConstructedNode(o), "preinitialized by " + mt);
            foreach (var (f, v) in pre.Stores) sink.Contribute(new Cell('f', f), v);
            // (refused since, or a reference static it sets that reached code also writes: it runs at run time after all)
            bool written = pre.Refused;
            if (!written) foreach (var (f, counted) in pre.Statics) if (counted && _view.Written(f)) { written = true; break; }
            if (!written) return;
        }
        sink.ManagedDependency(new MethodNode(cctor), "cctor");
        Unknown(cctor, sink);
    }

    /// <summary>The non-fact configuration an import depends on, as text (EngineOptions.ImportConfig): every
    /// IL2NATIVE_ switch that is not an output or a trace, the threads and checked builds, and each plugin's path and content
    /// hash.</summary>
    public static string ImportConfig(bool threads, bool isChecked, IEnumerable<string> pluginPaths)
    {
        var parts = new List<string> { "threads=" + threads, "checked=" + isChecked };
        foreach (System.Collections.DictionaryEntry e in Environment.GetEnvironmentVariables())
        {
            var k = (string)e.Key;
            if (!k.StartsWith("IL2NATIVE_", StringComparison.Ordinal) || k.EndsWith("_FILE", StringComparison.Ordinal) || k.EndsWith("_GRAPH", StringComparison.Ordinal)
                || k.EndsWith("_TRACE", StringComparison.Ordinal) || k.EndsWith("_DUMP", StringComparison.Ordinal) || k.EndsWith("_REACH", StringComparison.Ordinal)
                || k is "IL2NATIVE_NAMES" or "IL2NATIVE_SHARD" or "IL2NATIVE_IL_CHECKED") continue;
            parts.Add(k + "=" + e.Value);
        }
        foreach (var p in pluginPaths)
        {
            string hash = System.IO.File.Exists(p) ? Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.IO.File.ReadAllBytes(p))) : "missing";
            parts.Add("plugin " + p + " " + hash);
        }
        parts.Sort(StringComparer.Ordinal);
        return string.Join("\n", parts);
    }

    /// <summary>IL2NATIVE_DATAFLOW=1: the program reached by the engine from the compiler's roots, beside today's rounds, which
    /// still make the module (piece needs switches lowering over). Prints what it marked and how long it took;
    /// IL2NATIVE_DATAFLOW_GRAPH=file writes the graph. sources: the other pieces' sources, after this one; facets: their
    /// additions to each import, in order. options: the engine's, as given (the tests'); else from the
    /// environment, a violation counted rather than thrown.</summary>
    public static Result Probe(IReachHost host, IEnumerable<MethodDesc> roots, IEnumerable<IDependencySource>? sources = null, IEnumerable<IImportFacet>? facets = null, EngineOptions? options = null)
    {
        var sw = Stopwatch.StartNew();
        var h = (IDataflowHost)host;
        MethodDesc? firstRoot = null;
        foreach (var m in roots) { firstRoot = m; break; }
        var rootList = new List<MethodDesc>();
        var rootSet = new HashSet<MethodDesc>();
        foreach (var m in h.Roots(firstRoot)) if (rootSet.Add(m)) rootList.Add(m);
        foreach (var m in roots) if (rootSet.Add(m)) rootList.Add(m);
        // (the import cache, across the imports the engine makes again: its key is the reads' answers)
        using var ownedImports = ImportCache.On && h.ProgramFacts.Cache == null
            ? new ImportCache(h.ProgramFacts.Substitutions.FeatureKey, h.ProgramFacts.Substitutions.IntrinsicInputs) : null;
        if (ownedImports != null) h.ProgramFacts.Cache = ownedImports;
        var src = new MethodSource(h, rootList);
        if (facets != null) src.Facets.AddRange(facets);
        var o = options ?? new EngineOptions();
        o.ImportConfig = h is Il2Native.IL.Lower.IlCompiler c ? c.DataflowImportConfig() : "";
        // (the probe's module is still the rounds': a violation is counted and named, not a failed compile, until lowering reads
        // the engine (piece needs); IL2NATIVE_DATAFLOW_CHECK=log prints each)
        if (options == null && o.Check) { o.CheckLog = true; o.CheckPrint = Environment.GetEnvironmentVariable("IL2NATIVE_DATAFLOW_CHECK") == "log"; }
        var e = new Engine([src, .. sources ?? []], o);
        e.Root(new RootNode("program"), "roots");
        var r = e.Run();
        int methods = 0, constructedTypes = 0, slotUses = 0, initNodes = 0, liveMethods = 0;
        foreach (var n in r.Nodes)
            switch (n)
            {
                case MethodNode: methods++; break;
                case ConstructedNode: constructedTypes++; break;
                case SlotUseNode: slotUses++; break;
                case InitNode: initNodes++; break;
            }
        foreach (var n in r.LiveNodes) if (n is MethodNode) liveMethods++;
        var cache = h.ProgramFacts.Cache;
        Console.Error.WriteLine($"dataflow: {methods} methods ({liveMethods} live), {constructedTypes} constructed types, {slotUses} slots, {initNodes} initializers marked; {src.Imports} imports{(cache != null ? $" ({cache.Hits} kept, {cache.Misses} made)" : "")}, {e.Processed} processed, {e.Redone} redone, {e.Cutoffs} cut off, {e.Batches} batches{(o.Check ? $", {e.ViolationsOf.Count} nodes not monotone, {e.ValueRises} value rises" : "")}; {sw.ElapsedMilliseconds} ms");
        if (e.ViolationsOf.Count > 0) Console.Error.WriteLine("dataflow: not monotone: " + string.Join("; ", e.ViolationsOf.GetRange(0, Math.Min(20, e.ViolationsOf.Count))) + (e.ViolationsOf.Count > 20 ? "; ..." : ""));
        // (IL2NATIVE_DATAFLOW_READS=text: each marked node whose name contains text, its arguments' cells and its last reads)
        if (Environment.GetEnvironmentVariable("IL2NATIVE_DATAFLOW_READS") is { Length: > 0 } rt)
            foreach (var n in r.Nodes)
                if (n.ToString()!.Contains(rt, StringComparison.Ordinal))
                {
                    var argTexts = new List<string>();
                    if (n is MethodNode { Method: var mm })
                        for (int i = 0; i < mm.Signature.Length + (mm.Signature.IsStatic ? 0 : 1); i++) argTexts.Add(r.Value(new Cell('a', mm, i)).ToString());
                    var args = string.Join(", ", argTexts);
                    Console.Error.WriteLine($"dataflow reads: {n}{(r.IsLive(n) ? "" : " (not live)")} args({args}) :: {string.Join(" | ", r.Reads(n))}");
                }
        if (Environment.GetEnvironmentVariable("IL2NATIVE_DATAFLOW_GRAPH") is { Length: > 0 } g)
        {
            using var w = new System.IO.StreamWriter(g);
            r.WriteGraph(w);
        }
        return r;
    }
}
