#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using Il2Wasm.IL.Ir;
using Il2Wasm.IL.Memory;
using Internal.TypeSystem;

// Generic instantiation inside the whole-program fixed point (docs/design/SHIFT-6.md 2.8, 3.5, 6.5), the engine side only:
// - GvmUseNode(slot, inst): a generic virtual method called with an instantiation; its dynamic dependencies are the
//   instantiated implementations over the types constructed so far (NativeAOT's GVMDependenciesNode, dotnet/runtime
//   src/coreclr/tools/aot/ILCompiler.Compiler/Compiler/DependencyAnalysis/GVMDependenciesNode.cs; MIT, (c) .NET Foundation
//   and Contributors), found again as the constructed set grows;
// - an exact or canonical method's generic dictionary dependencies (NativeAOT's GenericLookupResult dependencies) and the
//   open definitions a MakeGenericType/MakeGenericMethod that cannot be followed makes: both asked of shift 4's
//   IInstantiationSource, which has one implementation (shift 4 piece A, Reach/Dataflow/Instantiation.cs; lead DECISION
//   2026-12-05). This file writes no default of it: without shift 4's, no dictionary dependency is declared.
// il2wasm's code, written to that design.
namespace Il2Wasm.IL.Reach.Dataflow
{

/// <summary>Shift 4's generic code as dependencies (docs/design/SHIFT-6.md 3.5). One implementation: shift 4 piece A's.</summary>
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
/// TypeDesc or a MethodDesc definition): shift 4's shared code serves it.</summary>
public sealed record OpenGenericNode(TypeSystemEntity Definition) : DepNode { public override string ToString() => "open generic " + Definition; }

/// <summary>The dependency source of GvmUseNode and OpenGenericNode, and the generic part of the import facet.</summary>
public sealed class GenericsSource : IDependencySource
{
    readonly IReachHost _host;
    readonly TypeSystemContext _ctx;
    /// <summary>Shift 4's source (IlCompiler.MakeInstantiationSource); null: none, no dictionary dependency is declared.</summary>
    public IInstantiationSource? Instantiations { get => _inst; set => _inst = value; }
    IInstantiationSource? _inst;

    public GenericsSource(IReachHost host, TypeSystemContext ctx)
    {
        _host = host;
        _ctx = ctx;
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
    // node processed again looks at the new types only, and declares the ones before again. Non-method nodes are processed on
    // the engine's thread, one at a time.)
    readonly Dictionary<GvmUseNode, (int UpTo, List<(TypeDesc Type, MethodDesc Impl)> Impls)> _gvms = new();

    void Gvm(GvmUseNode g, IFactView facts, IDepSink sink)
    {
        var slot = SlotOf(g);
        var all = facts.Set(ReflectionSource.AllConstructed);
        if (!_gvms.TryGetValue(g, out var st)) st = (0, []);
        if (st.UpTo < all.Count)
        {
            var owner = slot.OwningType;
            foreach (var x in all.Skip(st.UpTo))
                if (x is TypeDesc t && t.CanCastTo(owner) && _host.Resolve(t, slot) is { } impl) st.Impls.Add((t, impl));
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
            sink.Contribute(new Cell('u', impl), Val.Bottom);
        }
    }

    /// <summary>The generic part of an import: each generic virtual call a GvmUseNode (when the method source leaves those to this
    /// source, SHIFT-6.md 6.5), and the dictionary dependencies of generic code through shift 4's source.</summary>
    internal void Imported(MethodDesc m, ImportedMethod u, MethodSummary s, IFactView facts, IDepSink sink)
    {
        foreach (var slot in s.Slots)
            if (IsGvmCall(slot)) sink.Static(GvmOf(slot), "generic virtual call");
        if (_inst != null && (m.HasInstantiation || m.OwningType.HasInstantiation))
        {
            var before = t_body;
            t_body = (m, u.Body);
            try { _inst.Dependencies(m, facts, sink); }
            finally { t_body = before; }
        }
    }

    /// <summary>A call of a generic virtual method with its method arguments (a GvmUseNode, not a SlotUseNode).</summary>
    public static bool IsGvmCall(MethodDesc slot) => slot.HasInstantiation && !slot.IsGenericMethodDefinition && slot.IsVirtual;
    public static GvmUseNode GvmOf(MethodDesc slot) => new(slot.GetMethodDefinition(), slot.Instantiation);

    [ThreadStatic] static (MethodDesc M, Body? B) t_body;

    /// <summary>The body the import being told (Imported) made, for shift 4's source to read while it declares that method's
    /// dependencies; else the host's import of it.</summary>
    public Func<MethodDesc, Body?> Bodies => m => t_body.M == m && t_body.B != null ? t_body.B : _host.Import(m)?.Body;
}

}

namespace Il2Wasm.IL.Lower
{
    using Il2Wasm.IL.Reach.Dataflow;

    public sealed partial class IlCompiler
    {
        /// <summary>Shift 4's IInstantiationSource for this compile (implemented in shift 4's Reach/Dataflow/Instantiation.cs as a part of this
        /// partial class; without it the call compiles to nothing and the source stays null). <paramref name="bodies"/>: the body of a method's
        /// last import.</summary>
        partial void MakeInstantiationSource(Func<MethodDesc, Body?> bodies, ref IInstantiationSource? source);

        internal IInstantiationSource? InstantiationSource(Func<MethodDesc, Body?> bodies)
        {
            IInstantiationSource? s = null;
            MakeInstantiationSource(bodies, ref s);
            return s;
        }
    }
}
