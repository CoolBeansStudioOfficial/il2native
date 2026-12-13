#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using Il2Native.IL.Ir;
using Il2Native.IL.Memory;
using Internal.TypeSystem;

// Generic instantiation inside the whole-program fixed point, the engine side only:
// - GvmUseNode(slot, inst): a generic virtual method called with an instantiation; its dynamic dependencies are the
//   instantiated implementations over the types constructed so far (NativeAOT's GVMDependenciesNode, dotnet/runtime
//   src/coreclr/tools/aot/ILCompiler.Compiler/Compiler/DependencyAnalysis/GVMDependenciesNode.cs; MIT, (c) .NET Foundation
//   and Contributors), found again as the constructed set grows;
// - an exact or canonical method's generic dictionary dependencies (NativeAOT's GenericLookupResult dependencies) and the
//   open definitions a MakeGenericType/MakeGenericMethod that cannot be followed makes: both asked of the
//   IInstantiationSource, which has one implementation (Reach/Dataflow/Instantiation.cs). This file writes no default of it: without one, no dictionary dependency is declared.
// il2native's code, written to that design.
namespace Il2Native.IL.Reach.Dataflow
{

/// <summary>Generic code as dependencies. One implementation: the dictionaries'.</summary>
public interface IInstantiationSource
{
    /// <summary>The dependencies of an exact or canonical method's generic code: its dictionary slots and lookups.</summary>
    void Dependencies(MethodDesc exactOrCanonical, IFactView facts, IDepSink sink);
    /// <summary>A MakeGenericType that cannot be followed is made on this definition (null: unknown; the reflect piece calls once per
    /// candidate definition instead).</summary>
    void OpenDefinition(TypeDesc? def, IFactView facts, IDepSink sink);
    /// <summary>A MakeGenericMethod that cannot be followed is made on this definition (null: unknown).</summary>
    void OpenMethodDefinition(MethodDesc? def, IFactView facts, IDepSink sink);
}

/// <summary>A generic definition a MakeGenericType or MakeGenericMethod may be made on over arguments the flow cannot follow (a
/// TypeDesc or a MethodDesc definition): shared code serves it.</summary>
public sealed record OpenGenericNode(TypeSystemEntity Definition) : DepNode { public override string ToString() => "open generic " + Definition; }

/// <summary>The dependency source of GvmUseNode and OpenGenericNode, and the generic part of the import facet.</summary>
public sealed class GenericsSource : IDependencySource
{
    readonly IReachHost _host;
    readonly TypeSystemContext _ctx;
    /// <summary>Source (IlCompiler.MakeInstantiationSource); null: none, no dictionary dependency is declared.</summary>
    readonly IInstantiationSource? _inst;

    public GenericsSource(IReachHost host, TypeSystemContext ctx, IInstantiationSource? instantiations = null)
    {
        _host = host;
        _ctx = ctx;
        _inst = instantiations;
    }

    public bool Handles(DepNode n) => n is GvmUseNode or OpenGenericNode;

    public void Dependencies(DepNode n, IFactView facts, IDepSink sink)
    {
        switch (n)
        {
            case GvmUseNode g: Gvm(g, facts, sink); break;
            case OpenGenericNode { Definition: TypeDesc d }: _inst?.OpenDefinition(d, facts, sink); break;
            case OpenGenericNode { Definition: MethodDesc d }: _inst?.OpenMethodDefinition(d, facts, sink); break;
        }
    }

    /// <summary>The method a GvmUseNode calls: its slot instantiated with its method arguments.</summary>
    public MethodDesc SlotOf(GvmUseNode g) => _ctx.GetInstantiatedMethod(g.Slot, g.Inst);

    // (each node's implementations found so far and how far into the constructed list it looked: the list only grows, so a
    // node processed again looks at the new types only, and declares the ones before again. A node is processed by one worker at a time,
    // in batches one after the other (ME-B.4), so its entry is its own; concurrent for the other nodes' entries.)
    readonly System.Collections.Concurrent.ConcurrentDictionary<GvmUseNode, (int UpTo, List<(TypeDesc Type, MethodDesc Impl)> Impls)> _gvms = new();

    void Gvm(GvmUseNode g, IFactView facts, IDepSink sink)
    {
        var slot = SlotOf(g);
        var all = facts.Set(ReflectionSource.AllConstructed);
        if (!_gvms.TryGetValue(g, out var st)) st = (0, []);
        if (st.UpTo < all.Count)
        {
            var owner = slot.OwningType;
            // (a canonical owner filters as object: no narrowing by CanCastTo; Resolve decides)
            bool canon = Canonical(owner);
            int k = 0;
            foreach (var x in all)
                if (k++ >= st.UpTo && x is TypeDesc t && (canon || t.CanCastTo(owner)) && _host.Resolve(t, slot) is { } impl) st.Impls.Add((t, impl));
            _gvms[g] = st = (all.Count, st.Impls);
        }
        var cell = new Cell('i', slot);
        foreach (var (t, impl) in st.Impls)
        {
            sink.Static(new MethodNode(impl), "generic virtual implementation on " + t);
            sink.Add(cell, impl);
            // (a dispatch: the implementation's arguments are not known here)
            int n = impl.Signature.Length + (impl.Signature.IsStatic ? 0 : 1);
            for (int i = 0; i < n; i++) sink.Contribute(new Cell('a', impl, i), Val.Bottom);
            if (!impl.Signature.IsStatic && impl.OwningType.IsValueType) sink.Contribute(new Cell('a', impl, -1), Val.Bottom);
            sink.Contribute(new Cell('u', impl), Val.Bottom);
        }
    }

    /// <summary>A canonical form (__Canon, __UniversalCanon) or a type over one: it stands for types made at run time too, so no
    /// compile-time set is complete for it and a filter by it is identity.</summary>
    public static bool Canonical(TypeDesc t) => t is CanonBaseType || t.IsCanonicalSubtype(CanonicalFormKind.Any);

    /// <summary>The generic part of an evaluation: the dictionary dependencies of generic code, through source (MethodSource
    /// declares each generic virtual call a GvmUseNode), over the kept raw body's blocks the evaluation found executable.</summary>
    internal void Imported(MethodDesc m, Evaluation ev, MethodSummary s, IFactView facts, IDepSink sink)
    {
        if (_inst != null && (m.HasInstantiation || m.OwningType.HasInstantiation))
        {
            var before = t_body;
            t_body = (m, ev.Raw, ev);
            try { _inst.Dependencies(m, facts, sink); }
            finally { t_body = before; }
        }
    }

    [ThreadStatic] static (MethodDesc? M, Body? B, Evaluation? E) t_body;

    /// <summary>Whether the block runs in the evaluation being told on this thread (InstantiationSource reads the body's executable blocks
    /// only); every block outside an evaluation (lowering's own reads).</summary>
    public static bool Executing(Body body, Block b) => t_body.E is not { } e || !ReferenceEquals(e.Raw, body) || e.Executable(b);

    /// <summary>For source (its InstantiationSource(Func&lt;MethodDesc, Body?&gt;)): the kept raw body of the evaluation being told, while
    /// IInstantiationSource.Dependencies runs for it on this thread; else the method's kept raw body (Lower/Phases.cs: a reader of a raw
    /// body never imports it again).</summary>
    public static Func<MethodDesc, Body?> Bodies(IDataflowHost host) => m => t_body.M == m && t_body.B != null ? t_body.B : host.Kept(m)?.Raw;
}

}
