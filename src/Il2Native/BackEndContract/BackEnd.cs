#nullable enable
using System.Collections.Generic;
using Internal.TypeSystem;

namespace Il2Native.IL.Ir;

/// <summary>Callable backend interface, visible to the driver and emitters only (SPEC 2, 11).</summary>
public interface IBackEnd
{
    /// <summary>Resolve this backend's options before the front end opens the program.</summary>
    BackEndConfiguration Configure();
    BackEndOutput Compile(LowModuleView module, BackEndOptions options);
    /// <summary>The native libraries' builds for the target in the directory (and where the target's packages put
    /// them under it), with the host code of host-import modules.</summary>
    NativeLibraryFiles FindNativeLibraries(string dir);
}

/// <summary>Only layout and capability facts cross into the front and middle ends.</summary>
public sealed record BackEndConfiguration(TargetDetails Layout, TargetCapabilities Capabilities, Diagnostic? Error = null);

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
