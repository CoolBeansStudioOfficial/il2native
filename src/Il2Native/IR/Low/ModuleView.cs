using System.Collections.Immutable;

namespace Il2Native.IL.Ir;

/// <summary>Published low-module facts for a target writer. This freezes the
/// module's membership, layout and origins at handoff, without exposing
/// builders or callbacks into the middle end. Function rows retain their
/// existing identities for code, debug and relocation references.</summary>
public sealed class LowModuleView
{
    internal LowModuleView(LowModule module)
    {
        Functions = [.. module.Functions];
        Globals = [.. module.Globals];
        Tags = [.. module.Tags];
        Data = [.. module.Data];
        Table = [.. module.Table];
        Files = [.. module.Files];
        Positions = [.. module.Positions];
        InlineScopes = [.. module.InlineScopes];
        _typeIds = [.. module.TypeIds.Span];
        Sections = module.Sections;
        ArtifactSections = module.ArtifactSections;
        Linkage = module.Linkage;
        HostBindings = module.HostBindings;
        RequiredMemoryBytes = module.RequiredMemoryBytes;
        PointerSize = module.PointerSize;
        MemoryShared = module.MemoryShared;
        UsesThreads = module.UsesThreads;
        CountFastPaths = module.CountFastPaths;
        ExportTable = module.ExportTable;
        TracePositionCount = module.TracePositionCount;
        StackPointer = module.StackPointer;
        StackLo = module.StackLo;
        ValidateAlways = module.ValidateAlways;
        ValidationProblems = [.. module.ValidationProblems];
    }

    public ImmutableArray<LowFunction> Functions { get; }
    public ImmutableArray<LowGlobal> Globals { get; }
    public ImmutableArray<LowTag> Tags { get; }
    public ImmutableArray<LowData> Data { get; }
    public ImmutableArray<LowFunction> Table { get; }
    public ImmutableArray<string> Files { get; }
    public ImmutableArray<SourcePos> Positions { get; }
    public ImmutableArray<(int parent, LowFunction fn, int pos)> InlineScopes { get; }
    private readonly ImmutableArray<int> _typeIds;
    public ReadOnlyMemory<int> TypeIds => _typeIds.AsMemory();
    public ImmutableArray<LowSection> Sections { get; }
    public ImmutableArray<ArtifactSection> ArtifactSections { get; }
    public LinkagePlan Linkage { get; }
    public HostBindingPlan? HostBindings { get; }
    public long RequiredMemoryBytes { get; }
    public int PointerSize { get; }
    public bool MemoryShared { get; }
    public bool UsesThreads { get; }
    public bool CountFastPaths { get; }
    public bool ExportTable { get; }
    public int? TracePositionCount { get; }
    public LowGlobal? StackPointer { get; }
    public LowGlobal? StackLo { get; }
    public bool ValidateAlways { get; }
    public ImmutableArray<string> ValidationProblems { get; }

    public string? CheckBody(LowFunction function) => LowVerifier.CheckAgainst(function, Globals);
}