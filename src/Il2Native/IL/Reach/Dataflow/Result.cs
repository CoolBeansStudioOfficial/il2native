#nullable enable
using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using Il2Native.IL.Types;
using Internal.TypeSystem;
using Internal.TypeSystem.Ecma;

namespace Il2Native.IL.Reach.Dataflow;

internal enum ReadKind : byte { Value, Types, Set, Marked, Ask }
internal readonly record struct ScanRead(Cell Cell, ReadKind Kind, object? Answer, int Count = 0);
internal enum DependencyOrigin : byte { ExternalObligation, ManagedFlow }
internal sealed record AttributeInstantiationNode : DepNode
{
    internal static readonly AttributeInstantiationNode Instance = new();
    public override string ToString() => "attribute factory invocation";
}
internal sealed record AssemblyAttributeInstantiationNode : DepNode
{
    internal static readonly AssemblyAttributeInstantiationNode Instance = new();
    public override string ToString() => "assembly attribute factory invocation";
}
internal sealed record AssemblyAttributeRowsNode(bool MetadataOnly) : DepNode
{
    internal static readonly AssemblyAttributeRowsNode Factories = new(false);
    internal static readonly AssemblyAttributeRowsNode Metadata = new(true);
    public override string ToString() => MetadataOnly ? "assembly attribute metadata rows" : "assembly attribute factory rows";
}
internal sealed record AssemblyAttributeFactoryCandidateNode(AttributeDefinition Definition) : DepNode
{
    public override string ToString() => $"assembly attribute factory invocation: {Definition}";
}
internal sealed record AssemblyAttributePresenceNode(AssemblyAttributeMetadataKey Key, TypeDesc Type) : DepNode
{
    public override string ToString() => $"assembly attribute presence: {Type}";
}
internal sealed record AssemblyAttributeRecipeNode(AssemblyAttributeFactoryRow Row) : DepNode
{
    public override string ToString() => $"assembly attribute recipe: {Row.Constructor.OwningType}";
}
internal static class DynamicArraySites
{
    internal static bool AllocatesRankedArray(MethodDesc method) =>
        method.GetName() == "NewMdArray" && method.Signature.IsStatic &&
        method.OwningType is MetadataType owner && owner.Module == owner.Context.SystemModule &&
        owner.GetNamespace() == "Il2Native.Runtime" && owner.GetName() == "DynTypes";
}

internal enum ReflectiveArrayRankUse : byte { Metadata, Allocation }
internal sealed record ReflectiveArrayRankDemandNode(MethodDesc Source, ReflectiveArrayRankUse Use, int Rank = 0, ArrayType? ExactType = null) : DepNode
{
    public override string ToString() => $"array rank {(Rank == 0 ? "any" : Rank.ToString())} ({Use}): {Source}";
}

internal sealed record AssemblyAttributeDataDefinitionNode(
    AttributeDefinition Definition, MethodDesc Constructor, AttributeSource? Source, string? DecodeError) : DepNode
{
    public override string ToString() => $"assembly attribute metadata: {Definition}";
}
internal sealed record AssemblyAttributeMemberDemandNode(
    AttributeDefinition Definition, TypeDesc Type, int Mask, bool ByName) : DepNode
{
    public override string ToString() => $"assembly attribute member demand: {Definition}, {Type}, {Mask}";
}

// These values cross Freeze. Neither the scanner's nodes nor Front's lazy
// attribute definitions are required to select or emit a metadata record.
internal readonly record struct AssemblyAttributeMetadataKey(EcmaModule Module, int Row);
internal readonly record struct AssemblyAttributeMetadataRow(
    AssemblyAttributeMetadataKey Key, MethodDesc Constructor, AttributeSource? Source, string? DecodeError);
internal readonly record struct AssemblyAttributeMemberDemand(TypeDesc Type, int Mask, bool ByName);

internal readonly struct ScanDependency
{
    // A managed-flow declaration is unconditional. Share the guard slot with
    // the origin tag instead of padding every dependency to four machine words.
    static readonly object s_managed = new();
    readonly object? _guardOrManaged;
    internal readonly DepNode Target;
    internal readonly string Reason;

    ScanDependency(DepNode target, object? guardOrManaged, string reason)
    { Target = target; _guardOrManaged = guardOrManaged; Reason = reason; }

    internal static ScanDependency Guarded(DepNode target, DepNode? condition, string reason) =>
        new(target, condition, reason);
    internal static ScanDependency Managed(DepNode target, string reason) =>
        new(target, s_managed, reason);

    internal DepNode? Condition => _guardOrManaged as DepNode;
    internal DependencyOrigin Origin => ReferenceEquals(_guardOrManaged, s_managed)
        ? DependencyOrigin.ManagedFlow : DependencyOrigin.ExternalObligation;
}

/// <summary>The reach inputs for memory solving, projected only from a published scan result.
/// Preserve the legacy scan's ordering here; canonical semantic ids and retained bodies are separate.</summary>
internal sealed class ScanReachInputs
{
    internal readonly IReadOnlyList<MethodDesc> Methods;
    internal readonly IReadOnlyList<TypeDesc> Constructed;
    internal readonly bool AssemblyAttributeRows, AssemblyAttributeDataRows, AttributeInstantiation, AssemblyAttributeInstantiation;
    internal readonly bool UnknownReflectedArrayMetadataRank, UnknownReflectedArrayAllocationRank;
    internal readonly bool DynamicRankedArrayAllocation;
    internal readonly uint KnownMetadataRanks, KnownAllocationRanks;
    internal readonly ImmutableArray<ArrayType> ExactArrayMetadata;
    internal readonly ImmutableArray<TypeDesc> ExposedTypeObjects;
    internal readonly ImmutableArray<AssemblyAttributeMetadataRow> AssemblyAttributeDefinitions;
    internal readonly ImmutableArray<AssemblyAttributeMemberDemand> AssemblyAttributeMemberDemands;
    internal readonly ImmutableArray<AssemblyAttributePresence> AssemblyAttributePresenceRows;
    internal readonly ImmutableArray<AssemblyAttributeFactoryRow> AssemblyAttributeFactoryRows;
    internal readonly LiteralReflectionNames? LiteralNames;
    readonly HashSet<MethodDesc> _external = [];

    internal ScanReachInputs(Result scan, LiteralReflectionNames? literalNames = null)
    {
        LiteralNames = literalNames;
        // Snapshot only positive Type-object producers. A generated reflection record
        // alone is not an object exposure and is never a construction witness.
        ExposedTypeObjects = [.. scan.Set(ReflectionSource.TypeObjects).OfType<TypeDesc>()
            .OrderBy(Il2Native.IL.Memory.StableKey.Of, StringComparer.Ordinal)];
        var methods = new List<MethodDesc>();
        var types = new List<TypeDesc>();
        var attributes = ImmutableArray.CreateBuilder<AssemblyAttributeMetadataRow>();
        var attributeMembers = ImmutableArray.CreateBuilder<AssemblyAttributeMemberDemand>();
        var attributePresence = ImmutableArray.CreateBuilder<AssemblyAttributePresence>();
        var attributeFactories = ImmutableArray.CreateBuilder<AssemblyAttributeFactoryRow>();
        bool metadataRank = false, allocationRank = false, dynamicAllocation = false;
        var exactArrayMetadata = new HashSet<ArrayType>();
        foreach (var n in scan.LiveNodes)
            if (n is MethodNode mn)
            {
                methods.Add(mn.Method);
                dynamicAllocation |= DynamicArraySites.AllocatesRankedArray(mn.Method);
            }
            else if (n is ConstructedNode cn) types.Add(cn.Type);
            else if (n is AssemblyAttributeDataDefinitionNode an)
                attributes.Add(new(new(an.Definition.Module, an.Definition.RowNumber), an.Constructor, an.Source, an.DecodeError));
            else if (n is AssemblyAttributeMemberDemandNode demand)
                attributeMembers.Add(new(demand.Type, demand.Mask, demand.ByName));
            else if (n is AssemblyAttributePresenceNode presence)
                attributePresence.Add(new(presence.Key, presence.Type));
            else if (n is AssemblyAttributeRecipeNode factory)
                attributeFactories.Add(factory.Row);
            else if (n is ReflectiveArrayRankDemandNode rank)
            {
                if (rank.Use == ReflectiveArrayRankUse.Metadata)
                {
                    if (rank.ExactType is { } exact) exactArrayMetadata.Add(exact);
                    else if (rank.Rank == 0) metadataRank = true;
                    else KnownMetadataRanks |= 1u << (rank.Rank - 1);
                }
                else
                {
                    if (rank.Rank == 0) allocationRank = true;
                    else KnownAllocationRanks |= 1u << (rank.Rank - 1);
                }
            }
        UnknownReflectedArrayMetadataRank = metadataRank;
        UnknownReflectedArrayAllocationRank = allocationRank;
        DynamicRankedArrayAllocation = dynamicAllocation;
        ExactArrayMetadata = [.. exactArrayMetadata.OrderBy(Il2Native.IL.Memory.StableKey.Of, StringComparer.Ordinal)];
        // Until the physical allocation obligations use their own table,
        // mixed builds still need the legacy common template ranks.
        if (dynamicAllocation)
            foreach (var exact in ExactArrayMetadata) KnownMetadataRanks |= 1u << (exact.Rank - 1);
        AssemblyAttributeDefinitions = [.. attributes.OrderBy(a => a.Key.Module.Assembly.GetName().Name, StringComparer.Ordinal)
            .ThenBy(a => a.Key.Row)];
        AssemblyAttributeMemberDemands = [.. attributeMembers.Distinct()];
        AssemblyAttributePresenceRows = [.. attributePresence.OrderBy(a => a.Key.Module.Assembly.GetName().Name, StringComparer.Ordinal)
            .ThenBy(a => a.Key.Row)];
        AssemblyAttributeFactoryRows = [.. attributeFactories.OrderBy(a => a.Key.Module.Assembly.GetName().Name, StringComparer.Ordinal)
            .ThenBy(a => a.Key.Row)];
        foreach (var (_, to, _, origin) in scan.LiveEdgesWithOrigins)
            if (to is MethodNode method && origin == DependencyOrigin.ExternalObligation)
                _external.Add(method.Method);
        Methods = methods.AsReadOnly();
        Constructed = types.AsReadOnly();
        AssemblyAttributeRows = scan.IsLive(AssemblyAttributeRowsNode.Factories);
        AssemblyAttributeDataRows = scan.IsLive(AssemblyAttributeRowsNode.Metadata);
        AttributeInstantiation = scan.IsLive(AttributeInstantiationNode.Instance);
        AssemblyAttributeInstantiation = scan.IsLive(AssemblyAttributeInstantiationNode.Instance);
    }

    internal bool IsExternal(MethodDesc method) => _external.Contains(method);
}

// Engine shares these tables at publication; a legacy resume detaches its writable storage.
internal sealed record ScanTables(IReadOnlyList<DepNode> Nodes, Dictionary<DepNode, int> Ids,
    Dictionary<Cell, Val> Values, Dictionary<Cell, TypeSet> Types,
    Dictionary<Cell, IReadOnlyCollection<object>> Sets, Dictionary<int, ScanRead[]> Reads,
    Dictionary<int, List<ScanDependency>> Dependencies,
    IReadOnlyList<(DepNode Node, string Reason)> Roots, IReadOnlyList<string> NotMonotone, int ValueRises);

/// <summary>Published scan facts and edges. There is no reference to the mutable scanner or its sources.</summary>
public sealed class Result : IFactView
{
    readonly ScanTables _tables;
    readonly Lazy<HashSet<int>> _live;

    internal Result(ScanTables tables)
    {
        _tables = tables;
        _live = new(ComputeLive);
    }

    public bool IsMarked(DepNode n) => _tables.Ids.ContainsKey(n);
    public Val Value(Cell c) => _tables.Values.TryGetValue(c, out var v) ? v : Val.Top;
    public TypeSet Types(Cell c) => _tables.Types.TryGetValue(c, out var t) ? t : TypeSet.Top;
    public IReadOnlyCollection<object> Set(Cell c) => _tables.Sets.TryGetValue(c, out var s) ? s : Array.Empty<object>();

    /// <summary>The marked nodes, in this publication's id order.</summary>
    public IEnumerable<DepNode> Nodes => _tables.Nodes;
    internal IReadOnlyList<DepNode> MarkedNodes => _tables.Nodes;
    public IEnumerable<T> NodesOf<T>() where T : DepNode
    {
        foreach (var n in _tables.Nodes) if (n is T t) yield return t;
    }

    /// <summary>A node is live if the recorded roots reach it through the final dependencies and their guards.</summary>
    public bool IsLive(DepNode n) => IsLiveNode(IdOf(n));
    internal bool IsLiveNode(int id) => _live.Value.Contains(id);
    public IEnumerable<DepNode> LiveNodes
    {
        get
        {
            var live = _live.Value;
            for (int i = 0; i < _tables.Nodes.Count; i++) if (live.Contains(i)) yield return _tables.Nodes[i];
        }
    }

    HashSet<int> ComputeLive()
    {
        var live = new HashSet<int>();
        var work = new Stack<int>();
        var waiting = new Dictionary<int, List<int>>();
        void Reach(int i) { if (i >= 0 && live.Add(i)) { work.Push(i); if (waiting.Remove(i, out var w)) foreach (var x in w) Reach(x); } }
        foreach (var (r, _) in _tables.Roots) Reach(IdOf(r));
        while (work.Count > 0)
        {
            int i = work.Pop();
            if (!_tables.Dependencies.TryGetValue(i, out var deps)) continue;
            foreach (var dependency in deps)
            {
                int ti = IdOf(dependency.Target);
                if (dependency.Condition is not { } guard) { Reach(ti); continue; }
                int ci = IdOf(guard);
                if (ci >= 0 && live.Contains(ci)) Reach(ti);
                else if (ci >= 0) { if (!waiting.TryGetValue(ci, out var l)) waiting[ci] = l = []; l.Add(ti); }
            }
        }
        return live;
    }

    /// <summary>Root edges and live-node dependencies, in id order, with live guards.</summary>
    public IEnumerable<(DepNode? From, DepNode To, string Reason)> LiveEdges
    {
        get
        {
            foreach (var (from, to, reason, _) in LiveEdgesWithOrigins)
                yield return (from, to, reason);
        }
    }

    internal IEnumerable<(DepNode? From, DepNode To, string Reason, DependencyOrigin Origin)> LiveEdgesWithOrigins
    {
        get
        {
            var live = _live.Value;
            foreach (var (root, why) in _tables.Roots)
                if (IdOf(root) is int rootId and >= 0) yield return (null, _tables.Nodes[rootId], why, DependencyOrigin.ExternalObligation);
            for (int i = 0; i < _tables.Nodes.Count; i++)
                if (live.Contains(i) && _tables.Dependencies.TryGetValue(i, out var deps))
                    foreach (var dependency in deps)
                        if ((dependency.Condition is not { } guard || live.Contains(IdOf(guard))) && IdOf(dependency.Target) is int id and >= 0)
                            yield return (_tables.Nodes[i], _tables.Nodes[id], dependency.Reason, dependency.Origin);
        }
    }

    internal IEnumerable<(int From, int To, string Reason)> LastEdges()
    {
        foreach (var (r, why) in _tables.Roots) yield return (-1, IdOf(r), why);
        for (int i = 0; i < _tables.Nodes.Count; i++)
            if (_tables.Dependencies.TryGetValue(i, out var deps))
                foreach (var d in deps)
                    if (d.Condition is not { } guard) yield return (i, IdOf(d.Target), d.Reason);
                    else if (IdOf(guard) is int ci and >= 0)
                    {
                        int target = IdOf(d.Target);
                        yield return (i, target, d.Reason);
                        yield return (ci, target, d.Reason + " (condition)");
                    }
    }

    public bool NoReceiver(Internal.TypeSystem.MethodDesc m) => IsMarked(new MethodNode(m)) && MethodSource.NoReceiver(m, this);
    public IReadOnlyList<string> NotMonotone => _tables.NotMonotone;
    public int ValueRises => _tables.ValueRises;
    public int IdOf(DepNode n) => _tables.Ids.TryGetValue(n, out var id) ? id : -1;

    public IReadOnlyList<FactRead> Reads(DepNode n)
    {
        if (!_tables.Reads.TryGetValue(IdOf(n), out var recorded)) return Array.Empty<FactRead>();
        var reads = new FactRead[recorded.Length];
        for (int i = 0; i < recorded.Length; i++) reads[i] = new FactRead(recorded[i].Cell, Text(recorded[i]));
        return reads;
    }

    string Text(ScanRead r) => r.Kind switch
    {
        ReadKind.Value => ((Val)r.Answer!).ToString(),
        ReadKind.Types => ((TypeSet)r.Answer!).ToString(),
        ReadKind.Set => Coarse.SetText(FirstOf(Set(r.Cell), r.Count)),
        ReadKind.Marked => (bool)r.Answer! ? "1" : "0",
        _ => r.Answer?.ToString() ?? "-",
    };

    static List<object> FirstOf(IReadOnlyCollection<object> set, int count)
    {
        var prefix = new List<object>(Math.Min(count, set.Count));
        foreach (var member in set) { if (prefix.Count >= count) break; prefix.Add(member); }
        return prefix;
    }

    public void WriteGraph(TextWriter w) => GraphWriter.Write(this, w);
}
