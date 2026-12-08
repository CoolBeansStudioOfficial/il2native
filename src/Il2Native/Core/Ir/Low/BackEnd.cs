#nullable enable
using System.Collections.Generic;

namespace Il2Native.IL.Ir;

/// <summary>What the middle end asks of a back end (SPEC 2): the optimized program in the IR's low stage in, the output
/// file's bytes, its source map and the problems found out. The driver gives the compiler the target's back end; the
/// front and middle ends know no other way to a target.</summary>
public interface IBackEnd
{
    /// <summary>The target's name (wasm32).</summary>
    string Target { get; }
    /// <summary>The bytes a pointer takes on the target: the layouts are computed for it.</summary>
    int PointerSize { get; }
    BackEndOutput Compile(LowModule module, BackEndOptions options);
    /// <summary>The host glues the target has for host bindings (HostBindings.cs), by name; the first is the default.</summary>
    IReadOnlyList<string> HostGlues { get; }
    /// <summary>The host glue of the name, null when the target has none of it.</summary>
    IHostGlue? HostGlue(string name);
}

public sealed class BackEndOptions
{
    /// <summary>Run the back end's own cleanup passes.</summary>
    public bool Optimize = true;
}

public sealed class BackEndOutput
{
    public byte[] Bytes = [];
    /// <summary>Source Map v3 of the output (null: none).</summary>
    public string? SourceMap;
    /// <summary>Invalid code found: the build's errors.</summary>
    public List<string> Problems = [];
}
