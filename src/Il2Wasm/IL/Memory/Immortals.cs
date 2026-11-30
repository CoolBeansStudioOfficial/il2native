#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using Il2Wasm.IL.Ir;
using Internal.TypeSystem;

namespace Il2Wasm.IL.Memory;

// Immortal roots (IL2WASM_IMMORTAL_ROOTS=0 turns it off; docs/MEMORY-IR.md section 13's persistent-context idea, in the sound form): an object the
// entry method makes once and nothing frees before the program ends. A reference to it never closes a garbage cycle, since the object is
// never garbage: so its type is left out of the groups graph (no edges in the cycle search through it: stores of it and into it merge no
// arenas), and the allocation marks it immortal (a count of -1: no retain or release changes it, nothing frees it). What it holds stays
// counted as any plain object's holds are: a round's objects it refers to live while it does, as .NET keeps them.
//
// A type is such a root when its instances are made at one site only: a constructor call in the entry method, in no loop, and in no other
// method (the summaries' constructed types); it is a class with no finalizer (an observer sees no difference: .NET runs no
// finalizers at exit, and an object that is never freed is a collection that is late, which .NET may always be) and it is not made by
// reflection. Not in a program that starts threads.
public sealed partial class ProgramSolution
{
    public static readonly bool ImmortalRootsOn = Environment.GetEnvironmentVariable("IL2WASM_IMMORTAL_ROOTS") != "0";

    /// <summary>The entry method of the program (set by the compiler before the solve).</summary>
    public MethodDesc? Entry { get; set; }

    HashSet<TypeDesc>? _immortalTypes;

    /// <summary>The types whose every instance is the entry method's one allocation (see above).</summary>
    public IReadOnlyCollection<TypeDesc> ImmortalTypes
    {
        get
        {
            if (_immortalTypes != null) return _immortalTypes;
            var r = new HashSet<TypeDesc>();
            if (Entry is null) return r;
            _immortalTypes = r;
            if (Environment.GetEnvironmentVariable("IL2WASM_IMMORTAL_TRACE") == "1") Console.Error.WriteLine("immortals: entry " + Entry + " on " + ImmortalRootsOn + " threads " + Il2Wasm.IL.Lower.IlCompiler.ThreadBuild + " summary " + _summaries.ContainsKey(Entry));
            if (!ImmortalRootsOn || Entry is not { } entry || Il2Wasm.IL.Lower.IlCompiler.ThreadBuild || !_summaries.TryGetValue(entry, out var esu) || esu == null) return r;
            try
            {
                if (entry.GetTypicalMethodDefinition() is not Internal.TypeSystem.Ecma.EcmaMethod typical) return r;
                Internal.IL.MethodIL il = Internal.IL.EcmaMethodIL.Create(typical);
                if (entry != typical) il = new Internal.IL.InstantiatedMethodIL(entry, il);
                var body = Il2Wasm.IL.Ir.Importer.Import(entry, il);
                var loops = BlocksInLoops(body);
                var sites = new Dictionary<TypeDesc, (int Count, bool InLoop)>();
                foreach (var b in body.Blocks)
                    foreach (var n in b.Code)
                        if (n.Op == Opc.NewObj && n.X is MethodDesc ctor && ctor.OwningType is DefType { IsValueType: false, IsInterface: false } t && !t.IsString && !t.IsDelegate && !t.IsObject)
                        {
                            var (c, l) = sites.GetValueOrDefault(t);
                            sites[t] = (c + 1, l | loops.Contains(b));
                        }
                // (the types constructed by any method but the entry)
                var elsewhere = new HashSet<TypeDesc>();
                foreach (var m in Methods.Items)
                    if (m != entry && _summaries.TryGetValue(m, out var su) && su != null)
                        foreach (var t in su.Constructs) elsewhere.Add(t);
                if (Environment.GetEnvironmentVariable("IL2WASM_IMMORTAL_TRACE") == "1") foreach (var (st, (sc, sl)) in sites) Console.Error.WriteLine("immortals: site " + st + " x" + sc + (sl ? " in a loop" : "") + (elsewhere.Contains(st) ? " made elsewhere" : "") + (st.GetFinalizer() != null ? " finalizer" : ""));
                foreach (var (t, (count, inLoop)) in sites)
                {
                    if (count != 1 || inLoop || elsewhere.Contains(t)) continue;
                    // (a finalizer anywhere in its chain; MemberwiseClone and reflection make instances this does not see: not for a type that is
                    // cloned or made by an activator, which the constructed-elsewhere test sees for the latter)
                    if (t.GetFinalizer() != null) continue;
                    r.Add(t);
                    if (Environment.GetEnvironmentVariable("IL2WASM_IMMORTAL_TRACE") == "1") Console.Error.WriteLine("immortals: " + t);
                }
            }
            catch (Exception) { r.Clear(); }
            return r;
        }
    }

    public bool IsImmortalType(TypeDesc t) => ImmortalRootsOn && ImmortalTypes.Contains(t);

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
