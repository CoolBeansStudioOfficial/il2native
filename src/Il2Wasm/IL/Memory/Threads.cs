#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using Il2Wasm.IL.Ir;
using Internal.TypeSystem;

namespace Il2Wasm.IL.Memory;

/// <summary>Thread escape (docs/MEMORY-IR.md 2.4, 6.2; slice S3), by type: the constructed types whose objects another
/// thread than the one that made them may reach, and the statics worker code touches. A count of an object of no such
/// type is plain (rt.retain_plain), and a slot of an object of no such type, or a static no worker touches, is read and
/// stored plainly; everything else keeps the threaded build's atomic counts and locked loads and stores
/// (Lower/Threads.cs).
/// <para>The roots are found from the IL, with no name lists (6.2):</para>
/// <list type="number">
/// <item>the Thread every Threads.SpawnCore call starts (the cone of Thread): its start delegate, the delegate's
/// target, what that captured, by the closure below;</item>
/// <item>the statics code a worker can run reads, takes the address of or stores: the methods reachable from
/// Threads.Run (the worker's start) by the reach phase's call graph (direct calls, a slot call's implementations over
/// the constructed types its receiver admits, every delegate's method at a delegate invoke or calli, every static
/// constructor a use may start, every finalizer: they run inline on whichever thread lets go). The thread pool's queues
/// are such statics, so Task.Run, ThreadPool.QueueUserWorkItem and timers publish what they enqueue by the same rule.
/// The core methods lowering calls by itself (Memory/LoweringCalls.cs) are reached too, though no summary names their calls:
/// Type.FromId from each method with a typeof, ldtoken or Object.GetType (and from an indirect call, which may run an attribute's
/// factory), the rest as roots, since any thread may run the code that makes them;</item>
/// <item>the closure: a shared type's instance fields' type sets (an array's elements', a struct field's own fields',
/// a delegate's targets as its construction sites made them; a set the type sets do not know is the cone of the
/// field's declared type over the constructed types).</item>
/// </list>
/// <para>[ThreadStatic] statics and the runtime's [Intrinsic] statics are each thread's own and never roots. Without
/// solved type sets (the first round) every object may be shared. Context-insensitive and by type (6.3's allocation
/// sites with context are a refinement this does not make yet). IL2WASM_NO_THREAD_ESCAPE=1: every object may be shared
/// (the threaded build's conservative start).</para></summary>
public sealed class ThreadEscape
{
    static readonly bool s_nothing = Environment.GetEnvironmentVariable("IL2WASM_EXPERIMENT_NOTHING_SHARED") == "1";
    static readonly bool s_off = Environment.GetEnvironmentVariable("IL2WASM_NO_THREAD_ESCAPE") == "1";
    static readonly bool s_noFreshTakes = Environment.GetEnvironmentVariable("IL2WASM_NO_FRESH_TAKES") == "1";
    static readonly bool s_noEmpty = Environment.GetEnvironmentVariable("IL2WASM_NO_EMPTY_ARRAY_STATICS") == "1";
    static readonly bool s_noImmortalEmpty = Environment.GetEnvironmentVariable("IL2WASM_NO_IMMORTAL_EMPTY") == "1";
    static readonly bool s_trace = Environment.GetEnvironmentVariable("IL2WASM_IL_THREADS_TRACE") == "1";

    /// <summary>Every object may be shared and every static is a worker's (no precision).</summary>
    public readonly bool All;
    readonly HashSet<TypeDesc> _shared = [];
    readonly HashSet<FieldDesc> _workerStatics = [];
    /// <summary>Types shared for their counts only (the empty array a static readonly holds): their elements are not.</summary>
    readonly HashSet<TypeDesc> _open = [];
    /// <summary>The struct types (by definition) that sit in a slot of a shared container or a worker's static.</summary>
    readonly HashSet<TypeDesc> _sharedStructs = [];
    HashSet<FieldDesc>? _workerStaticDefs;
    readonly Dictionary<FieldDesc, bool> _emptyArrayStatic = new();
    readonly Dictionary<MethodDesc, MethodDesc?> _parent = new();
    static readonly string? s_why = Environment.GetEnvironmentVariable("IL2WASM_IL_THREADS_WHY") is { Length: > 0 } y ? y : null;
    static readonly bool s_noLoweringRoots = Environment.GetEnvironmentVariable("IL2WASM_NO_LOWERING_ROOTS") == "1";
    /// <summary>Object.GetType, whose call lowering makes a call of Type.FromId.</summary>
    static bool IsGetType(MethodDesc m) => m.GetName() == "GetType" && m.Signature.Length == 0 && !m.Signature.IsStatic && m.OwningType.IsObject;
    readonly Dictionary<TypeDesc, string> _why = new();
    readonly ProgramSolution _sol;
    readonly TypeDesc[] _constructed;
    public int WorkerMethods { get; private set; }
    /// <summary>The allocation-site tokens that may be reached by two threads (ProgramSolution.SolveSiteTokens), once the closure over
    /// them is done; null: the answer is by type.</summary>
    HashSet<int>? _sharedTokens;

    internal ThreadEscape(ProgramSolution sol)
    {
        _sol = sol;
        _constructed = sol.Threaded ? sol.Constructed.ToArray() : [];
        if (!sol.Threaded) return;
        if (s_off || !sol.TypeSetsSolved) { All = true; Trace(s_off ? "off (IL2WASM_NO_THREAD_ESCAPE=1)" : "no type sets yet: every object may be shared"); return; }
        All = !Solve();
    }

    void Trace(string s) { if (s_trace) Console.Error.WriteLine("threads: " + s); }

    /// <summary>The objects of these types (exact types; null: the declared type's cone) may be reached by two threads.</summary>
    public bool MayShare(IEnumerable<TypeDesc>? exact, TypeDesc? declared)
    {
        if (!_sol.Threaded || s_nothing) return false;
        if (All) return true;
        // (a value of declared type D is a D: the types a set holds that are not, an alias's, are not it)
        if (exact != null) { foreach (var t in exact) if (_shared.Contains(t) && (declared == null || t.CanCastTo(declared))) return true; return false; }
        if (declared == null) return true;
        if (declared.IsValueType && !declared.IsNullable) return false;
        foreach (var t in _shared) if (t.CanCastTo(declared)) return true;
        return false;
    }

    readonly Dictionary<TypeDesc, bool> _groupLocal = new();
    /// <summary>Lowering's answer for a cycle-capable type: its component's arenas are local to one thread (no lock), for the tests.</summary>
    public void NoteGroupLocal(TypeDesc t, bool local) => _groupLocal[t] = local;
    /// <summary>What lowering said of a type's group (null: not asked).</summary>
    public bool? GroupLocal(TypeDesc t) => _groupLocal.TryGetValue(t, out var l) ? l : null;

    /// <summary>The value of a node of a method (its token set, when the token solve has one) may be reached by two threads.</summary>
    public bool MayShareNode(MethodDesc m, Node v)
    {
        if (!_sol.Threaded || s_nothing) return false;
        if (All) return true;
        if (_sharedTokens != null && _sol.TryTokensOfNode(m, v.Id, out var set) && set is { } ids) return AnyShared(ids, v.Type);
        return MayShare(_sol.ExactTypes(m, v), v.Type);
    }

    /// <summary>For a trace: the shared tokens of a node's set.</summary>
    public string DescribeShared(MethodDesc m, Node v)
    {
        if (_sharedTokens == null) return "(no tokens: the closure was not made)";
        if (!_sol.TryTokensOfNode(m, v.Id, out var set)) return "(no tokens: no set for the node)";
        if (set is not { } ids) return "(Top: the cone of " + v.Type + ")";
        return ids.Count + " tokens, shared: " + string.Join("; ", ids.Items.ToArray().Where(i => _sharedTokens.Contains(i)).Take(6).Select(i => _sol.TokenName(i)));
    }

    bool AnyShared(IdSet ids, TypeDesc? declared)
    {
        foreach (int i in ids.Items) if (_sharedTokens!.Contains(i) && (declared == null || _sol.TokenType(i).CanCastTo(declared))) return true;
        return false;
    }

    /// <summary>What a field (or static) holds, of declared type t, may be reached by two threads.</summary>
    public bool MayShareField(FieldDesc f, TypeDesc t)
    {
        if (!_sol.Threaded || s_nothing) return false;
        if (All) return true;
        if (_sharedTokens != null && _sol.TokFieldHolds(f) is { } ids) return AnyShared(ids, t);
        return MayShare(_sol.FieldHolds(f), t);
    }

    /// <summary>What the elements of arrays of an element type hold (exact: those of an array of exactly that type), declared type t, may be shared.</summary>
    public bool MayShareElements(TypeDesc elementType, bool exact, TypeDesc t)
    {
        if (!_sol.Threaded || s_nothing) return false;
        if (All) return true;
        if (_sharedTokens != null && (exact ? _sol.TokElementsHoldExact(elementType) : _sol.TokElementsHold(elementType)) is { } ids) return AnyShared(ids, t);
        return MayShare(exact ? _sol.ElementsHoldExact(elementType) : _sol.ElementsHold(elementType), t);
    }

    /// <summary>A struct (by definition) sits in a slot of a shared container or a worker's static, or is boxed as a shared object.</summary>
    public bool StructMayBeShared(TypeDesc st)
    {
        if (!_sol.Threaded || s_nothing) return false;
        if (All) return true;
        var def = st.GetTypeDefinition();
        return _sharedStructs.Contains(def) || _shared.Any(t => t.IsValueType && t.GetTypeDefinition() == def);
    }

    /// <summary>A memory location (the key a byref parameter may point at) may be in memory another thread can reach: a frame
    /// variable never is; a field of a type whose objects may be shared (a struct: one that sits in a shared container), an
    /// element of an array type that may be shared, a worker's static; anything the solve does not place is.</summary>
    public bool KeyMayBeShared(MemKey k)
    {
        if (!_sol.Threaded || s_nothing) return false;
        if (All) return true;
        switch (k.Kind)
        {
            case KeyKind.Var: return false;
            case KeyKind.Static:
            {
                // (the statics of shared canonical code are those of every instance a worker may reach: always shared)
                if (Il2Wasm.IL.Types.IlContext.CanonEnabled && ((FieldDesc)k.Target!).OwningType.IsCanonicalSubtype(Internal.TypeSystem.CanonicalFormKind.Any)) return true;
                _workerStaticDefs ??= new HashSet<FieldDesc>(_workerStatics.Select(f => f.GetTypicalFieldDefinition()));
                return _workerStaticDefs.Contains(((FieldDesc)k.Target!).GetTypicalFieldDefinition());
            }
            case KeyKind.Field:
            {
                var def = ((FieldDesc)k.Target!).OwningType.GetTypeDefinition();
                if (def.IsValueType) return _sharedStructs.Contains(def) || _shared.Any(t => t.IsValueType && t.GetTypeDefinition() == def);
                foreach (var t in _shared)
                    for (var c = t; c != null; c = c.BaseType)
                        if (c.GetTypeDefinition() == def) return true;
                return false;
            }
            case KeyKind.Elem:
            {
                var e = (TypeDesc)k.Target!;
                foreach (var t in _shared)
                    if (t is ArrayType at && (e.IsValueType ? at.ElementType == e : !at.ElementType.IsValueType && (at.ElementType.CanCastTo(e) || e.CanCastTo(at.ElementType)))) return true;
                return false;
            }
            default: return true;
        }
    }

    /// <summary>The static may be read or stored by a worker thread.</summary>
    public bool WorkerStatic(FieldDesc f) => _sol.Threaded && !s_nothing && (All || Il2Wasm.IL.Types.IlContext.CanonEnabled && f.OwningType.IsCanonicalSubtype(Internal.TypeSystem.CanonicalFormKind.Any) || _workerStatics.Contains(f)); // (the statics of shared canonical code are those of every instance a worker may reach: always shared)

    IEnumerable<TypeDesc> Cone(TypeDesc t)
    {
        if (t.IsObject) return _constructed;
        return _constructed.Where(c => c.CanCastTo(t));
    }

    static bool IsThreadLocalStatic(FieldDesc f) => f.IsThreadStatic
        || f.GetTypicalFieldDefinition() is Internal.TypeSystem.Ecma.EcmaField ef && ef.HasCustomAttribute("Il2Wasm.Runtime", "IntrinsicAttribute");

    /// <summary>A delegate made at a site (newobj over ldftn).</summary>
    readonly record struct Site(MethodDesc Caller, int Node, TypeDesc Delegate, MethodDesc Target, int TargetNode, TypeDesc? TargetType);

    /// <summary>Where a value may end up: in a slot of an object (the container's node in its method), in a static, or
    /// somewhere the walk does not follow (Unknown).</summary>
    readonly record struct Sink(int Kind, MethodDesc? Method, int Node, TypeDesc? Declared, FieldDesc? Static)
    {
        public static readonly Sink Unknown = new(0, null, -1, null, null);
    }

    bool Solve()
    {
        var methods = _sol.Methods.Items;
        MethodDesc? run = null;
        var sites = new List<Site>();
        var functionPointers = new HashSet<MethodDesc>();
        var finalizers = new List<MethodDesc>();
        foreach (var m in methods)
        {
            if (m.GetName() == "Run" && m.OwningType is MetadataType t && t.GetName() == "Threads" && t.GetNamespace() == "Il2Wasm.Runtime") run = m;
            if (m.GetName() == "Finalize" && m.Signature.Length == 0 && !m.Signature.IsStatic) finalizers.Add(m);
            if (_sol.Summary(m) is not { } s) continue;
            foreach (var d in s.Delegates) sites.Add(new Site(m, d.Node, d.Delegate, d.Target, d.TargetNode, d.TargetType));
            foreach (var fp in s.FunctionPointers) functionPointers.Add(fp);
        }
        if (run == null) { Trace("Threads.Run not reached: every object may be shared"); return false; }
        // (the methods lowering imported late in an earlier round, seeds now: the summaries have no call to them, so the call graph
        // gets an edge from each requester; a seed asked for by no method is called from anywhere: a worker runs it)
        var calledBy = new Dictionary<MethodDesc, List<MethodDesc>>();
        var anywhere = new List<MethodDesc>();
        if (_sol.SeedNeeds is { } sn)
            foreach (var (lm, reqs) in sn)
            {
                if (_sol.Summary(lm) == null) continue;
                if (reqs == null) { anywhere.Add(lm); continue; }
                foreach (var r in reqs) { if (!calledBy.TryGetValue(r, out var l)) calledBy[r] = l = []; l.Add(lm); }
            }
        // (a delegate made by reflection calls a method no construction site names: any delegate may call anything)
        if (methods.Any(m => m.GetName() is "CreateDelegate" or "CreateDelegateInternal" && m.OwningType is MetadataType dt && dt.GetNamespace() is "System" or "System.Reflection"))
        { Trace("delegates made by reflection: every object may be shared"); return false; }
        // (the core methods lowering calls by itself, Memory/LoweringCalls.cs: no summary names those calls, so the closure below would
        // not reach them from the code that makes them; any thread may run that code: a worker's roots, as the finalizers)
        // Type.FromId has known requesters, so it gets edges instead: a typeof or ldtoken (Summary.TypeObjects; a shared generic's typeof of a
        // type argument is one too, CanonicalLookups) and Object.GetType (Runtime2) lower to its call; an attribute's factory makes the
        // Type values of its arguments with it (Assemblies.AttributeValue), and Meta runs the factories through the table: an indirect call's.
        // IL2WASM_NO_LOWERING_ROOTS=1: none of this, as before (the escape of what lowering's calls run is then missed)
        var lowering = s_noLoweringRoots ? [] : methods.Where(LoweringCalls.Contains).ToList();
        var fromId = lowering.FirstOrDefault(m => m.GetName() == "FromId" && m.OwningType is MetadataType ft && ft.GetName() == "Type" && ft.GetNamespace() == "System");
        if (fromId != null)
        {
            lowering.Remove(fromId);
            foreach (var m in methods)
                if (_sol.Summary(m) is { } s && (s.TypeObjects.Count > 0 || s.Calls.Any(IsGetType) || s.Intrinsics.Any(IsGetType)))
                { if (!calledBy.TryGetValue(m, out var l)) calledBy[m] = l = []; l.Add(fromId); }
        }
        Trace($"lowering's calls: {lowering.Count} roots{(fromId != null ? ", and Type.FromId by its requesters" : "")}");
        var thread = run.Context.SystemModule.GetType("System.Threading"u8, "Thread"u8, throwIfNotFound: false);
        var takes = new List<TypeDesc>();
        foreach (var m in methods)
            if (_sol.Summary(m) is { } s)
                foreach (var i in s.Intrinsics)
                    if (i.GetName() is "Take" && i.HasInstantiation && !i.Instantiation[0].IsObject && i.OwningType is MetadataType rt && rt.GetName() == "Rt" && !FreshTakes(m, i))
                        takes.Add(i.Instantiation[0]);

        Trace("Rt.Take roots: " + string.Join(", ", takes.Select(x => x.ToString()).Distinct()));
        // the delegates a worker can invoke: those made by worker code, and those whose value may land in a slot another
        // thread can reach (a fixed point with the methods a worker runs and the types it can reach)
        var invokable = new HashSet<int>();
        var w = new HashSet<MethodDesc>();
        bool saturated = false;
        for (int round = 0; ; round++)
        {
            // the methods a worker can run
            w.Clear();
            var q = new Queue<MethodDesc>();
            MethodDesc? cur = null;
            void Add(MethodDesc m) { if (w.Add(m)) { q.Enqueue(m); if (s_why != null) _parent[m] = cur; } }
            Add(run);
            foreach (var f in finalizers) Add(f);
            foreach (var lm in anywhere) Add(lm);
            foreach (var lm in lowering) Add(lm);
            bool pointersSeen = false;
            var invoked = new HashSet<TypeDesc>();
            while (q.Count > 0)
            {
                var m = q.Dequeue(); cur = m;
                if (_sol.Summary(m) is not { } s) continue;
                foreach (var c in s.Calls) Add(c);
                if (calledBy.TryGetValue(m, out var lates)) foreach (var lm in lates) Add(lm);
                foreach (var (slot, receiver, _) in s.SlotCalls) foreach (var t in _sol.Targets(slot, receiver)) Add(t);
                foreach (var it in s.Initializes) if (it.GetStaticConstructor() is { } cc) Add(cc);
                // (a delegate's Invoke: the methods of the delegates a worker can reach of a type that converts to it,
                // variance included)
                foreach (var dt in s.DelegateInvokes) invoked.Add(dt);
                if (s.CallsIndirect && !pointersSeen) { pointersSeen = true; foreach (var fp in functionPointers) Add(fp); if (fromId != null) Add(fromId); }
                if (q.Count == 0)
                    for (int k = 0; k < sites.Count; k++)
                        if (invokable.Contains(k) && invoked.Any(dt => sites[k].Delegate == dt || sites[k].Delegate.CanCastTo(dt))) Add(sites[k].Target);
            }
            for (int k = 0; k < sites.Count; k++) if (w.Contains(sites[k].Caller)) invokable.Add(k);
            _workerStatics.Clear();
            foreach (var m in w)
                if (_sol.Summary(m) is { } s)
                    foreach (var f in s.StaticsRead) if (!IsThreadLocalStatic(f)) _workerStatics.Add(f);

            // the shared types: the roots, then what their slots hold
            _shared.Clear(); _open.Clear(); _sharedStructs.Clear(); _workerStaticDefs = null;
            saturated = false;
            var work = new Queue<TypeDesc>();
            string via = "root";
            void Share(TypeDesc t) { if (_shared.Add(t) || _open.Remove(t)) { work.Enqueue(t); if (s_trace) _why[t] = via; } }
            void ShareAll(IEnumerable<TypeDesc>? exact, TypeDesc declared)
            {
                if (exact == null)
                {
                    if (declared.IsObject) { if (!saturated) Trace("saturated by " + via); saturated = true; }
                    foreach (var c in Cone(declared)) Share(c);
                    return;
                }
                // (static types are truthful: a slot of declared type D holds only what casts to D, as a read of it filters)
                foreach (var t in exact) if (declared == null || t.CanCastTo(declared)) Share(t);
            }
            void ShareStruct(TypeDesc st)
            {
                if (!_sharedStructs.Add(st.GetTypeDefinition())) return;
                foreach (var f in st.GetFields())
                {
                    if (f.IsStatic || !Kinds.Counted(f.FieldType)) continue;
                    if (Kinds.Of(f.FieldType) == VK.Ref) { via = f.ToString(); ShareAll(_sol.FieldHolds(f), f.FieldType); }
                    else ShareStruct(f.FieldType);
                }
            }
            if (thread != null) foreach (var c in Cone(thread)) Share(c);
            if (thread?.Context.SystemModule.GetType("System"u8, "RuntimeType"u8, throwIfNotFound: false) is { } rtypeObj)
            {
                foreach (var c in Cone(rtypeObj)) Share(c);
                // (what its fields can hold, whatever the stores the analysis saw: its caches are made by a compare-exchange through an address)
                foreach (var f in rtypeObj.GetFields()) if (!f.IsStatic && Kinds.Of(f.FieldType) == VK.Ref) { via = f.ToString(); ShareAll(null, f.FieldType); }
            }
            // (an object made from an address, Rt.Take<T>: its address may have come from another thread, a thread
            // start's, which no type set follows: every T so made is shared)
            foreach (var t in takes) ShareAll(null, t);
            foreach (var f in _workerStatics)
            {
                if (f.IsLiteral || f.HasRva || !Kinds.Counted(f.FieldType)) continue;
                if (Kinds.Of(f.FieldType) == VK.Ref && EmptyArrayStatic(f))
                {
                    // (immortal in the threaded build: its count word is never written, so every thread may count it plainly and
                    // its type is not shared for that; ImmortalEmptyStatic, the store's lowering)
                    if (!s_noImmortalEmpty) continue;
                    // (the one empty array a static readonly holds: counted by every thread, but it has no elements to share)
                    foreach (var t in _sol.FieldHolds(f) ?? Cone(f.FieldType)) if (_shared.Add(t)) { _open.Add(t); if (s_trace) _why[t] = "empty array of " + f; }
                    continue;
                }
                if (Kinds.Of(f.FieldType) == VK.Ref) { via = f.ToString(); ShareAll(_sol.FieldHolds(f), f.FieldType); }
                else ShareStruct(f.FieldType);
            }
            while (work.Count > 0)
            {
                var t = work.Dequeue();
                if (t is ArrayType at)
                {
                    var et = at.ElementType;
                    if (!Kinds.Counted(et)) continue;
                    if (Kinds.Of(et) == VK.Ref) { via = "elements of " + t; ShareAll(_sol.ElementsHoldExact(et), et); }
                    else ShareStruct(et);
                    continue;
                }
                if (t.IsDelegate)
                {
                    // (its target: what the sites a worker can reach gave; its invocation list: delegates of its type)
                    for (int k = 0; k < sites.Count; k++)
                    {
                        if (!invokable.Contains(k) || !(sites[k].Delegate == t || sites[k].Delegate.CanCastTo(t) || t.CanCastTo(sites[k].Delegate))) continue;
                        var exact = _sol.ExactTypesById(sites[k].Caller, sites[k].TargetNode);
                        via = "target of " + sites[k].Delegate + " made in " + sites[k].Caller;
                        if (exact != null || sites[k].TargetType != null) ShareAll(exact, sites[k].TargetType!);
                    }
                    foreach (var c in _constructed) if (c is ArrayType { ElementType: var e } && e.IsObject) Share(c);
                    continue;
                }
                if (t.IsValueType) { ShareStruct(t); continue; }
                for (var c = t; c != null; c = c.BaseType)
                {
                    if (c is MetadataType mt && mt.GetNamespace() == "System" && mt.GetName() is "Delegate" or "MulticastDelegate") break;
                    foreach (var f in c.GetFields())
                    {
                        if (f.IsStatic || !Kinds.Counted(f.FieldType)) continue;
                        if (Kinds.Of(f.FieldType) == VK.Ref) { via = f.ToString(); ShareAll(_sol.FieldHolds(f), f.FieldType); }
                        else ShareStruct(f.FieldType);
                    }
                }
            }

            // the sites whose value can now land where a worker reads
            int before = invokable.Count;
            for (int k = 0; k < sites.Count; k++)
            {
                if (invokable.Contains(k)) continue;
                foreach (var sink in SinksOf(sites[k].Caller, sites[k].Node))
                {
                    bool shared = sink.Kind switch
                    {
                        1 => _workerStatics.Contains(sink.Static!),
                        2 => MayShare(_sol.ExactTypesById(sink.Method!, sink.Node), sink.Declared),
                        _ => true,
                    };
                    if (shared) { invokable.Add(k); break; }
                }
            }
            if (invokable.Count == before)
            {
                Trace($"{w.Count} methods a worker can run, {_workerStatics.Count} statics they touch, {_shared.Count} of {_constructed.Length} constructed types shared, {invokable.Count} of {sites.Count} delegate sites a worker can invoke ({round + 1} rounds){(saturated ? " (a slot of declared type object with no type set: every type)" : "")}");
                break;
            }
        }
        WorkerMethods = w.Count;
        if (_sol.SiteTokensSolved) SolveTokens(thread, takes, sites, invokable);
        if (s_why != null)
            foreach (var f in _workerStatics.Where(f => f.ToString().Contains(s_why)))
                foreach (var m in w)
                    if (_sol.Summary(m) is { } su && su.StaticsRead.Contains(f))
                    {
                        var chain = new List<string>();
                        for (MethodDesc? c = m; c != null && chain.Count < 30; c = _parent.GetValueOrDefault(c)) chain.Add(c.ToString()!);
                        Console.Error.WriteLine("threads: why " + f + " is a worker's: " + string.Join(" <- ", chain));
                        break;
                    }
        if (s_trace)
        {
            foreach (var t in _shared.Select(x => x.ToString() + " (" + _why.GetValueOrDefault(x) + ")").OrderBy(x => x, StringComparer.Ordinal)) Console.Error.WriteLine("threads:   shared " + t);
            foreach (var f in _workerStatics.Select(x => x.ToString()).OrderBy(x => x, StringComparer.Ordinal)) Console.Error.WriteLine("threads:   worker static " + f);
            for (int k = 0; k < sites.Count; k++) if (invokable.Contains(k) && sites[k].Caller.OwningType is MetadataType ct && ct.Module != ct.Context.SystemModule) Console.Error.WriteLine($"threads:   invokable {sites[k].Delegate} -> {sites[k].Target} (in {sites[k].Caller})");
        }
        return true;
    }

    /// <summary>The same closure as Solve does, over the site tokens (docs/MEMORY-IR.md 6.3): the roots (the Thread, the Rt.Take types, the
    /// statics a worker touches), then what the slots of a shared object hold, by the token solve's sets. The worker methods, the
    /// worker statics and the delegate sites a worker invokes are the type-level fixed point's (it shares at least what this does, so
    /// they are a superset). When it is done the shared types are those with a shared token: a refinement of the type-level answer,
    /// which the field and element queries use. IL2WASM_NO_SITE_TOKENS=1: the type-level answer.</summary>
    void SolveTokens(TypeDesc? thread, List<TypeDesc> takes, List<Site> sites, HashSet<int> invokable)
    {
        var shared = new HashSet<int>();
        var work = new Queue<int>();
        var structs = new HashSet<TypeDesc>();
        var sharedStructs = new HashSet<TypeDesc>();
        string cause = ""; bool saidString = false;
        bool Share(int t) { if (!shared.Add(t)) return false; if (!saidString && s_trace && !_sol.IsSiteToken(t) && _sol.TokenType(t).IsString) { saidString = true; Trace("the unknown string is shared by " + cause); } if (s_trace && Environment.GetEnvironmentVariable("IL2WASM_SHARE_WHY") is { Length: > 0 } sw && _sol.TokenName(t).Contains(sw)) Trace("token " + _sol.TokenName(t) + " is shared by " + cause); work.Enqueue(t); return true; }
        void ShareSet(IdSet? set, TypeDesc? declared)
        {
            if (set is not { } ids) { if (declared != null) foreach (int c in _sol.TokenCone(declared)) Share(c); return; }
            foreach (int i in ids.Items) if (declared == null || _sol.TokenType(i).CanCastTo(declared)) Share(i);
        }
        void ShareStruct(TypeDesc st)
        {
            var def = st.GetTypeDefinition();
            if (!structs.Add(st)) return;
            sharedStructs.Add(def);
            foreach (var f in st.GetFields())
            {
                if (f.IsStatic || !Kinds.Counted(f.FieldType)) continue;
                if (Kinds.Of(f.FieldType) == VK.Ref) ShareSet(_sol.TokFieldHolds(f), f.FieldType);
                else ShareStruct(f.FieldType);
            }
        }
        if (thread != null) foreach (int c in _sol.TokenCone(thread)) Share(c);
        // (the type objects: every thread reaches any of them by typeof, Object.GetType or Type.GetType, and what their caches hold; no code the analysis follows publishes them)
        if (thread?.Context.SystemModule.GetType("System"u8, "RuntimeType"u8, throwIfNotFound: false) is { } rtype)
        {
            foreach (int c in _sol.TokenCone(rtype)) Share(c);
            foreach (var f in rtype.GetFields()) if (!f.IsStatic && Kinds.Of(f.FieldType) == VK.Ref) ShareSet(null, f.FieldType);
        }
        foreach (var t in takes) ShareSet(null, t);
        foreach (var f in _workerStatics)
        {
            if (f.IsLiteral || f.HasRva || !Kinds.Counted(f.FieldType)) continue;
            if (Kinds.Of(f.FieldType) == VK.Ref && EmptyArrayStatic(f))
            {
                if (!s_noImmortalEmpty) continue;
                // (counted by every thread, but with no elements to share: its tokens are shared for their counts only)
                foreach (int c in _sol.TokFieldHolds(f)?.Items.ToArray() ?? _sol.TokenCone(f.FieldType)) shared.Add(c);
                continue;
            }
            cause = "worker static " + f;
            if (Kinds.Of(f.FieldType) == VK.Ref) ShareSet(_sol.TokFieldHolds(f), f.FieldType);
            else ShareStruct(f.FieldType);
        }
        while (work.Count > 0)
        {
            int tok = work.Dequeue();
            cause = "a slot of shared " + _sol.TokenType(tok) + (_sol.IsSiteToken(tok) ? " (site token)" : " (unknown)");
            var t = _sol.TokenType(tok);
            if (t is ArrayType at)
            {
                var et = at.ElementType;
                if (!Kinds.Counted(et)) continue;
                if (Kinds.Of(et) == VK.Ref) { if (_sol.TokSlotHolds(tok, MemKey.Elem(et), out var eh)) ShareSet(eh, et); else ShareSet(_sol.TokElementsHoldExact(et), et); }
                else ShareStruct(et);
                continue;
            }
            if (t.IsDelegate)
            {
                for (int k = 0; k < sites.Count; k++)
                {
                    if (!invokable.Contains(k) || !(sites[k].Delegate == t || sites[k].Delegate.CanCastTo(t) || t.CanCastTo(sites[k].Delegate))) continue;
                    if (_sol.TryTokensOfNode(sites[k].Caller, sites[k].TargetNode, out var target)) ShareSet(target, sites[k].TargetType);
                    else if (sites[k].TargetType != null) ShareSet(null, sites[k].TargetType);
                }
                foreach (var c in _constructed)
                    if (c is ArrayType { ElementType: var e } && e.IsObject && _sol.TypeIndexOf(c) is var ci and >= 0)
                        foreach (int x in _sol.TokensOfType(ci)) Share(x);
                continue;
            }
            if (t.IsValueType) { ShareStruct(t); continue; }
            for (var c = t; c != null; c = c.BaseType)
            {
                if (c is MetadataType mt && mt.GetNamespace() == "System" && mt.GetName() is "Delegate" or "MulticastDelegate") break;
                foreach (var f in c.GetFields())
                {
                    if (f.IsStatic || !Kinds.Counted(f.FieldType)) continue;
                    if (Kinds.Of(f.FieldType) == VK.Ref) { cause = "field " + f + " of shared " + _sol.TokenType(tok) + " " + _sol.TokenName(tok); var fh = _sol.TokSlotHolds(tok, new MemKey(KeyKind.Field, f), out var sh) ? sh : _sol.TokFieldHolds(f); if (f.FieldType.IsString && s_trace && f.GetName() == "_message" && Environment.GetEnvironmentVariable("IL2WASM_SHARE_WHY") != null) Trace("slot " + f + " of " + _sol.TokenName(tok) + ": " + (fh == null ? "TOP" : fh.Value.Items.Length + " tokens") + (ReferenceEquals(sh, null) ? "" : " (site)")); if (f.FieldType.IsString && s_trace && (fh == null || fh.Value.Items.ToArray().Any(i => !_sol.IsSiteToken(i) && _sol.TokenType(i).IsString))) Trace((fh == null ? "Top" : "unknown-string") + " field " + f + " of shared " + t); ShareSet(fh, f.FieldType); }
                    else ShareStruct(f.FieldType);
                }
            }
        }
        // (the types with a shared token, and the structs in a shared slot: the refined type-level answer)
        var types = new HashSet<TypeDesc>();
        foreach (int tok in shared) types.Add(_sol.TokenType(tok));
        int before = _shared.Count;
        _sharedTokens = shared;
        _shared.Clear();
        foreach (var t in types) _shared.Add(t);
        _sharedStructs.Clear();
        foreach (var d in sharedStructs) _sharedStructs.Add(d);
        Trace($"site tokens: {shared.Count} shared of {_sol.SiteTokenTime.Tokens} sites and {_constructed.Length} types; shared types {before} -> {_shared.Count}");
    }

    readonly System.Collections.Concurrent.ConcurrentDictionary<MethodDesc, bool> _plainCounts = new();
    /// <summary>Lowering gave the method a plain (non-atomic) count, for the tests (IlCompiler.KeepEscape).</summary>
    internal void NotePlainCount(MethodDesc m) => _plainCounts.TryAdd(m, true);
    /// <summary>The method has a plain count: its lowering took one of its values, frame variables or replaced slot values for no
    /// other thread's (with IlCompiler.KeepEscape; the threaded build).</summary>
    public bool PlainCountIn(MethodDesc m) => _plainCounts.ContainsKey(m);

    /// <summary>The site tokens of a class (by definition) that may be shared and how many it has, for the tests: (shared, total).</summary>
    public (int Shared, int Total) TokenReport(TypeDesc def)
    {
        var (total, ids) = _sol.SiteTokensOfDefinition(def);
        return (_sharedTokens == null ? total : ids.Count(i => _sharedTokens.Contains(i)), total);
    }

    /// <summary>The static holds the one empty array its type's static constructor makes (List's, Dictionary's, Array.Empty's):
    /// the threaded build makes that array immortal (count -1) where it stores it, so counting it takes no lock or atomic
    /// instruction on any thread. IL2WASM_NO_IMMORTAL_EMPTY=1: its type is shared for counts instead.</summary>
    public bool ImmortalEmptyStatic(FieldDesc f) => _sol.Threaded && !s_noImmortalEmpty && EmptyArrayStatic(f);

    /// <summary>A static readonly array whose every store, in its type's static constructor, is a new array of length 0
    /// (Array.Empty's, List's and Dictionary's shared empty arrays): the object has no element another thread could reach.
    /// IL2WASM_NO_EMPTY_ARRAY_STATICS=1: off.</summary>
    public bool EmptyArrayStatic(FieldDesc f)
    {
        if (s_noEmpty) return false;
        f = f.GetTypicalFieldDefinition();
        if (_emptyArrayStatic.TryGetValue(f, out var r)) return r;
        r = false;
        try
        {
            if (f.IsStatic && f.IsInitOnly && !f.IsThreadStatic && f.FieldType is ArrayType { Rank: 1 })
            {
                bool any = true;
                foreach (var m in _sol.StaticsWrittenByOf(f))
                {
                    if (!m.IsStaticConstructor || m.OwningType.GetTypeDefinition() != f.OwningType.GetTypeDefinition()) { any = false; break; }
                    var body = _sol.HeldBody(m) ?? _sol.BodyOf(m);
                    int stores = 0;
                    foreach (var b in body.Blocks)
                        foreach (var n in b.Code)
                            if (n.Op == Opc.StSFld && n.X is FieldDesc sf && sf.GetTypicalFieldDefinition() == f)
                            {
                                stores++;
                                var v = n.A[0];
                                if (!(v.Op == Opc.NewArr && v.A.Length == 1 && v.A[0].Op == Opc.Const && v.A[0].I == 0)) any = false;
                            }
                    if (stores == 0) any = false;
                }
                r = any;
            }
        }
        catch (Exception) { r = false; }
        return _emptyArrayStatic[f] = r;
    }

    static bool IsRtAlloc(Node? a) =>
        a is { Op: Opc.Call, X: MethodDesc am } && am.OwningType is MetadataType at && at.GetName() == "Rt" && am.GetName().StartsWith("Alloc", StringComparison.Ordinal);

    /// <summary>A frame variable that is stored only Rt.Alloc* results and whose address is never taken (Rt.StringOf: `int a = AllocString(n);
    /// ...; Take&lt;string&gt;(a)`): its value is a fresh allocation's address at every load.</summary>
    static bool VarOnlyAllocs(Body body, int slot)
    {
        bool any = false;
        foreach (var b in body.Blocks)
            foreach (var n in b.Code)
            {
                if (n.Op == Opc.LocA && (int)n.I == slot) return false;
                if (n.Op == Opc.VarSt && (int)n.I == slot) { if (!IsRtAlloc(n.A.Length > 0 ? n.A[0] : null)) return false; any = true; }
            }
        return any && body.Vars[slot].ArgIndex < 0;
    }

    /// <summary>Every Rt.Take of the method is of a fresh allocation (the argument is a call of Rt.Alloc*: AllocString,
    /// AllocArray, AllocObject): no other thread has its address. Only a Take of an address that came from elsewhere (a
    /// thread's start) makes the type shared. IL2WASM_NO_FRESH_TAKES=1: every Take is a root.</summary>
    bool FreshTakes(MethodDesc m, MethodDesc take)
    {
        if (s_noFreshTakes) return false;
        try
        {
            var body = _sol.HeldBody(m) ?? _sol.BodyOf(m);
            if (body == null) return false;
            bool any = false;
            foreach (var b in body.Blocks)
                foreach (var n in b.Code)
                    if (n.Op == Opc.Call && n.X is MethodDesc cm && cm == take)
                    {
                        any = true;
                        var a = n.A.Length > 0 ? n.A[0] : null;
                        if (!(IsRtAlloc(a) || a is { Op: Opc.VarLd } && VarOnlyAllocs(body, (int)a.I))) return false;
                    }
            return any;
        }
        catch (Exception) { return false; }
    }

    // ---- where a value goes (the delegate sites' flow): within its method, through phis, variables and casts, into
    // the slots it is stored in and the parameters of the methods it is passed to; a return, a virtual call, an
    // intrinsic or a body not at hand is Unknown

    readonly Dictionary<(MethodDesc, int), List<Sink>> _sinks = new();
    readonly HashSet<(MethodDesc, int)> _walking = [];
    readonly Dictionary<MethodDesc, (Body Body, Dictionary<Node, List<Node>> Users)?> _bodies = new();

    (Body Body, Dictionary<Node, List<Node>> Users)? BodyUsers(MethodDesc m)
    {
        if (_bodies.TryGetValue(m, out var r)) return r;
        Body? b = null;
        try { b = _sol.HeldBody(m) ?? _sol.BodyOf(m); } catch { b = null; }
        if (b == null) return _bodies[m] = null;
        var users = new Dictionary<Node, List<Node>>();
        foreach (var bl in b.Blocks)
            foreach (var n in bl.Phis.Concat(bl.Code))
                foreach (var a in n.A)
                {
                    if (!users.TryGetValue(a, out var l)) users[a] = l = [];
                    l.Add(n);
                }
        return _bodies[m] = (b, users);
    }

    /// <summary>The sinks of a node's value (by id) in its method; the method's parameter i is the node id -1 - i.</summary>
    List<Sink> SinksOf(MethodDesc m, int nodeId)
    {
        if (_sinks.TryGetValue((m, nodeId), out var known)) return known;
        if (!_walking.Add((m, nodeId))) return [Sink.Unknown];
        var result = new List<Sink>();
        var bu = BodyUsers(m);
        if (bu is not { } x) result.Add(Sink.Unknown);
        else
        {
            var (body, users) = x;
            Node? start = null;
            if (nodeId < 0) { int i = -1 - nodeId; start = i < body.Args.Length ? body.Args[i] : null; }
            else foreach (var bl in body.Blocks) { foreach (var n in bl.Phis.Concat(bl.Code)) if (n.Id == nodeId) { start = n; break; } if (start != null) break; }
            if (start == null) result.Add(Sink.Unknown);
            else
            {
                var seen = new HashSet<Node>();
                var todo = new Stack<Node>();
                todo.Push(start);
                void Alias(Node a) { if (seen.Add(a)) todo.Push(a); }
                while (todo.Count > 0 && result.All(s => s.Kind != 0))
                {
                    var v = todo.Pop();
                    if (!users.TryGetValue(v, out var us)) continue;
                    foreach (var u in us)
                    {
                        switch (u.Op)
                        {
                            case Opc.Phi: case Opc.CastClass: case Opc.IsInst: Alias(u); break;
                            case Opc.VarSt:
                                foreach (var bl in body.Blocks) foreach (var ld in bl.Code) if (ld.Op == Opc.VarLd && ld.I == u.I) Alias(ld);
                                break;
                            case Opc.StFld when u.A.Length > 1 && u.A[1] == v:
                                result.Add(u.A[0].Kind == VK.Ref ? new Sink(2, m, u.A[0].Id, u.A[0].Type, null) : Sink.Unknown); break;
                            case Opc.StElem when u.A.Length > 2 && u.A[2] == v:
                                result.Add(new Sink(2, m, u.A[0].Id, u.A[0].Type, null)); break;
                            case Opc.StSFld when u.X is FieldDesc sf:
                                if (sf.IsThreadStatic) break;
                                result.Add(new Sink(1, null, -1, null, sf)); break;
                            case Opc.StInd when u.A.Length > 1 && u.A[1] == v:
                                result.Add(Sink.Unknown); break;
                            case Opc.Call or Opc.NewObj when u.X is MethodDesc callee:
                            {
                                int at = Array.IndexOf(u.A, v);
                                // (the delegate invoked: no flow)
                                if (u.Op == Opc.Call && at == 0 && Il2Wasm.IL.Lower.IlCompiler.IsDelegateInvoke(callee)) break;
                                if (u.Op == Opc.Call && (CallKind)u.Sub != CallKind.Direct) { result.Add(Sink.Unknown); break; }
                                if (_sol.Summary(callee) == null) { result.Add(Sink.Unknown); break; }
                                for (int i = 0; i < u.A.Length; i++)
                                    if (u.A[i] == v) result.AddRange(SinksOf(callee, -1 - (u.Op == Opc.NewObj ? i + 1 : i)));
                                break;
                            }
                            case Opc.Ret: case Opc.Throw: case Opc.Intrinsic: case Opc.CallI: case Opc.Box: case Opc.MkRefAny:
                                result.Add(Sink.Unknown); break;
                            case Opc.Call: result.Add(Sink.Unknown); break;
                        }
                    }
                }
            }
        }
        _walking.Remove((m, nodeId));
        _sinks[(m, nodeId)] = result;
        return result;
    }
}

public sealed partial class ProgramSolution
{
    ThreadEscape? _threadEscape;
    /// <summary>Thread escape by type (Memory/Threads.cs).</summary>
    public ThreadEscape ThreadEscape => _threadEscape ??= new ThreadEscape(this);

    /// <summary>ExactTypes by a node's id (a summary keeps ids, not nodes).</summary>
    internal IEnumerable<TypeDesc>? ExactTypesById(MethodDesc m, int id)
    {
        if (!TypeSetsSolved || !_methodTypes.TryGetValue(m, out var mt) || id < 0 || id >= mt.Dense.Length || mt.Dense[id] == 0 || mt.Types[mt.Dense[id] - 1] is not { } set) return null;
        return set.Items.ToArray().Select(i => _all![i]);
    }
}
