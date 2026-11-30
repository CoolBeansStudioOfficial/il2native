#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using Il2Wasm.IL.Ir;
using Internal.TypeSystem;

namespace Il2Wasm.IL.Memory;

// Immortal roots (IL2WASM_IMMORTAL_ROOTS=0 turns it off; docs/MEMORY-IR.md section 13's persistent-context idea, in the sound form): an object the
// entry method makes once and holds to its end. A reference to it never closes a garbage cycle, since the object is never garbage: so its
// type is left out of the groups graph (no edges in the cycle search through it: stores of it and into it merge no arenas), and the
// allocation marks it immortal (a count of -1: no retain or release changes it, nothing frees it). What it holds stays counted as any
// plain object's holds are: a round's objects it refers to live while it does, as .NET keeps them.
//
// A type is such a root when its instances are made at one site only: a constructor call in the entry method, in no loop, and in no other
// method (the summaries' constructed types); it is a class with no finalizer; and the object is held to the end: the value (or its one
// variable) is given to GC.KeepAlive before every return reachable from the call, so a weak reference cannot tell it from an object never
// freed. Phase 2: an object a root's constructor makes once and stores in one of the root's init-only fields is held as long as the root,
// the same rule down the chain.
public sealed partial class ProgramSolution
{
    public static readonly bool ImmortalRootsOn = Environment.GetEnvironmentVariable("IL2WASM_IMMORTAL_ROOTS") != "0";

    /// <summary>The entry method of the program (set by the compiler before the solve).</summary>
    public MethodDesc? Entry { get; set; }

    HashSet<TypeDesc>? _immortalTypes;

    /// <summary>The types whose every instance is immortal (see above).</summary>
    public IReadOnlyCollection<TypeDesc> ImmortalTypes
    {
        get
        {
            if (_immortalTypes != null) return _immortalTypes;
            var r = new HashSet<TypeDesc>();
            if (Entry is null) return r;
            _immortalTypes = r;
            bool trace = Environment.GetEnvironmentVariable("IL2WASM_IMMORTAL_TRACE") == "1";
            if (!ImmortalRootsOn || Entry is not { } entry || !_summaries.TryGetValue(entry, out var esu) || esu == null) return r;
            try
            {
                if (ImportBody(entry) is not { } body) return r;
                var loops = BlocksInLoops(body);
                var sites = new Dictionary<TypeDesc, (int Count, bool InLoop, Node? Node, Block? Block)>();
                foreach (var b in body.Blocks)
                    foreach (var n in b.Code)
                        if (n.Op == Opc.NewObj && n.X is MethodDesc ctor && ctor.OwningType is DefType { IsValueType: false, IsInterface: false } t && !t.IsString && !t.IsDelegate && !t.IsObject)
                        {
                            var (c, l, _, _) = sites.GetValueOrDefault(t);
                            sites[t] = (c + 1, l | loops.Contains(b), n, b);
                        }
                // (the types constructed by any method but the entry, and by which)
                var elsewhere = new Dictionary<TypeDesc, MethodDesc>();
                foreach (var m in Methods.Items)
                    if (m != entry && !IsReflectionThunk(m) && _summaries.TryGetValue(m, out var su) && su != null)
                        foreach (var t in su.Constructs) elsewhere.TryAdd(t, m);
                var roots = new List<TypeDesc>();
                foreach (var (t, (count, inLoop, node, block)) in sites)
                {
                    string why = count != 1 ? "made " + count + " times" : inLoop ? "in a loop" : elsewhere.TryGetValue(t, out var em) ? "also made in " + em : t.GetFinalizer() != null ? "has a finalizer"
                        : !HeldToEnd(body, block!, node!) ? "not held to the end of the entry (no GC.KeepAlive of it before each return)" : "";
                    if (trace) Console.Error.WriteLine("immortals: site " + t + (why == "" ? " is a root" : ": " + why));
                    if (why == "") { r.Add(t); roots.Add(t); }
                }
                // (phase 2: an object a root's constructor makes once and stores in an init-only field of the root)
                var work = new Queue<TypeDesc>(roots);
                while (work.Count > 0)
                {
                    var holder = work.Dequeue();
                    if (holder is not DefType ht) continue;
                    foreach (var ctor in ht.GetMethods().Where(x => x.IsConstructor))
                    {
                        if (ctor.Signature.IsStatic || !_summaries.ContainsKey(ctor)) continue;
                        var cb = ImportBody(ctor);
                        if (cb == null) continue;
                        var cloops = BlocksInLoops(cb);
                        var csites = new Dictionary<TypeDesc, (int Count, bool InLoop, Node? Node)>();
                        foreach (var b in cb.Blocks)
                            foreach (var n in b.Code)
                                if (n.Op == Opc.NewObj && n.X is MethodDesc c2 && c2.OwningType is DefType { IsValueType: false, IsInterface: false } u && !u.IsString && !u.IsDelegate && !u.IsObject)
                                {
                                    var (cc, cl, _) = csites.GetValueOrDefault(u);
                                    csites[u] = (cc + 1, cl | cloops.Contains(b), n);
                                }
                        foreach (var (u, (cnt, inl, node)) in csites)
                        {
                            if (cnt != 1 || inl || r.Contains(u) || u.GetFinalizer() != null || ConstructedOutside(u, ctor)) continue;
                            // (stored into an init-only field of the holder, from this constructor's `this`, once)
                            int stores = 0; bool okStore = false;
                            foreach (var b in cb.Blocks)
                                foreach (var n in b.Code)
                                    if (n.Op == Opc.StFld && n.A.Length > 1 && n.A[1] == node)
                                    {
                                        stores++;
                                        okStore = n.X is FieldDesc fd && !fd.IsStatic && fd.IsInitOnly && n.A[0].Op == Opc.Arg && n.A[0].I == 0;
                                    }
                            if (stores != 1 || !okStore) continue;
                            if (trace) Console.Error.WriteLine("immortals: " + u + " is held by an init-only field of " + holder);
                            r.Add(u); work.Enqueue(u);
                        }
                    }
                }
                if (trace) foreach (var t in r) Console.Error.WriteLine("immortals: " + t);
            }
            catch (Exception e) { if (trace) Console.Error.WriteLine("immortals: " + e.Message); r.Clear(); }
            return r;
        }
    }

    public bool IsImmortalType(TypeDesc t) => ImmortalRootsOn && ImmortalTypes.Contains(t);

    /// <summary>A reflection thunk (a member record's constructor or method called by reflection): an instance it makes is a plain object of an
    /// excluded type, held by whoever has it, never in a cycle search: a leak of its cycles at worst, with no finalizer to tell.</summary>
    static bool IsReflectionThunk(MethodDesc m) => m.ToString()!.StartsWith("reflect ", StringComparison.Ordinal);

    Body? ImportBody(MethodDesc m)
    {
        if (m.GetTypicalMethodDefinition() is not Internal.TypeSystem.Ecma.EcmaMethod typical) return null;
        Internal.IL.MethodIL il = Internal.IL.EcmaMethodIL.Create(typical);
        if (m != typical) il = new Internal.IL.InstantiatedMethodIL(m, il);
        return Il2Wasm.IL.Ir.Importer.Import(m, il);
    }

    /// <summary>Whether a method other than `except` constructs the type (the summaries' constructed types).</summary>
    bool ConstructedOutside(TypeDesc u, MethodDesc except)
    {
        foreach (var m in Methods.Items)
            if (m != except && !IsReflectionThunk(m) && _summaries.TryGetValue(m, out var su) && su != null && su.Constructs.Contains(u)) return true;
        return false;
    }

    /// <summary>The object an entry's constructor call made is held to every return reachable from it: the value (or the one variable it
    /// is stored in, stored once, whose address is not taken) is given to GC.KeepAlive in each block that returns, before the return.
    /// So it is reachable to the end of the entry, and a weak reference cannot tell the object from one never freed.</summary>
    static bool HeldToEnd(Body body, Block alloc, Node n)
    {
        int slot = -1;
        foreach (var b in body.Blocks)
            foreach (var x in b.Code)
                if (x.Op == Opc.VarSt && x.A.Length > 0 && x.A[0] == n) slot = (int)x.I;
        if (slot >= 0)
        {
            int stores = 0;
            foreach (var b in body.Blocks)
                foreach (var x in b.Code)
                {
                    if (x.Op == Opc.VarSt && (int)x.I == slot) stores++;
                    if (x.Op == Opc.LocA && (int)x.I == slot) return false;
                }
            if (stores != 1) return false;
        }
        bool Holds(Node a) => a == n || slot >= 0 && a.Op == Opc.VarLd && (int)a.I == slot;
        // (every way from the call to a return passes a block that gives the value to GC.KeepAlive: a return inside a try is a leave to the
        // block that returns, so the KeepAlive is before it, not in it)
        bool KeepsIn(Block blk, int from)
        {
            for (int i = from; i < blk.Code.Count; i++)
                if (blk.Code[i] is { Op: Opc.Call } c && c.X is MethodDesc km && km.GetName() == "KeepAlive" && km.OwningType is MetadataType { } kt && kt.GetName() == "GC" && c.A.Length == 1 && Holds(c.A[0])) return true;
            return false;
        }
        var seen = new HashSet<Block> { alloc };
        var st = new Stack<Block>();
        // (the rest of the allocating block after the call)
        int at = alloc.Code.IndexOf(n);
        bool anyReturn = false;
        if (!KeepsIn(alloc, at + 1)) foreach (var s0 in alloc.Succs) { if (seen.Add(s0)) st.Push(s0); }
        if (alloc.Code.Any(x => x.Op == Opc.Ret) && !KeepsIn(alloc, at + 1)) return false;
        while (st.Count > 0)
        {
            var b = st.Pop();
            if (KeepsIn(b, 0)) continue;
            if (b.Code.Any(x => x.Op == Opc.Ret)) return false;
            foreach (var s in b.Succs) if (seen.Add(s)) st.Push(s);
        }
        anyReturn = true;
        return anyReturn;
    }

    /// <summary>The blocks that lie on a cycle of the body's flow.</summary>
    static HashSet<Block> BlocksInLoops(Body body)
    {
        var r = new HashSet<Block>();
        foreach (var b in body.Blocks)
        {
            var seen = new HashSet<Block>();
            var st = new Stack<Block>();
            foreach (var s in b.Succs) st.Push(s);
            while (st.Count > 0)
            {
                var x = st.Pop();
                if (x == b) { r.Add(b); break; }
                if (!seen.Add(x)) continue;
                foreach (var s in x.Succs) st.Push(s);
            }
        }
        return r;
    }
}
