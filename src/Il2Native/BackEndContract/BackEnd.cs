#nullable enable
using System.Collections.Generic;

namespace Il2Native.IL.Ir;

/// <summary>Callable backend interface, visible to the driver and emitters only (SPEC 2, 11).</summary>
public interface IBackEnd
{
    /// <summary>The target's name (wasm32).</summary>
    string Target { get; }
    /// <summary>The bytes a pointer takes on the target: the layouts are computed for it.</summary>
    int PointerSize { get; }
    /// <summary>The most targets a branch table (BrTable) may have on the target: a dispatch wider than that is a chain of
    /// tests.</summary>
    int MaxBranchTableTargets { get; }
    BackEndOutput Compile(LowModule module, BackEndOptions options);
    /// <summary>The host glues the target has for host bindings (HostBindings.cs), by name; the first is the default.</summary>
    IReadOnlyList<string> HostGlues { get; }
    /// <summary>The host glue of the name, null when the target has none of it.</summary>
    IHostGlue? HostGlue(string name);
    /// <summary>The native libraries' builds for the target in the directory (and where the target's packages put
    /// them under it), with the host code of host-import modules.</summary>
    NativeLibraryFiles FindNativeLibraries(string dir);
}

public sealed class BackEndOptions
{
    /// <summary>Run the back end's own cleanup passes.</summary>
    public bool Optimize = true;
    /// <summary>The optional location of the published source map. Its target encoding is the writer's responsibility.</summary>
    public string? SourceMapUrl;
}

public sealed class BackEndOutput
{
    public byte[] Bytes = [];
    /// <summary>Source Map v3 of the output (null: none).</summary>
    public string? SourceMap;
    /// <summary>Invalid code found: the build's errors.</summary>
    public List<string> Problems = [];
    public IReadOnlyList<string> Files = [];
    public IReadOnlyList<(string Name, byte[] Content)> GeneratedFiles = [];
    public IReadOnlyList<Diagnostic> Diagnostics = [];
}

/// <summary>Host glue code generation runs only after the low binding plan is complete.</summary>
public interface IHostGlue
{
    HostGlueDescription Description { get; }
    byte[] Generate(IReadOnlyList<HostBinding> bindings, HostLayout layout);
}
