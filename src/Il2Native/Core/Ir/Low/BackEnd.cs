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
    /// <summary>The target as the type system knows it (architecture, OS, ABI): its layouts are computed for it.</summary>
    Internal.TypeSystem.TargetDetails TypeSystemTarget { get; }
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
}

public sealed class BackEndOutput
{
    public byte[] Bytes = [];
    /// <summary>Source Map v3 of the output (null: none).</summary>
    public string? SourceMap;
    /// <summary>Invalid code found: the build's errors.</summary>
    public List<string> Problems = [];
}

/// <summary>A native library's build for the target (SPEC 9), as the back end read it: its memory and table, the
/// functions it exports (their types), and the imports nothing provides. Base and Used are the middle end's: where its
/// memory goes, and whether the program calls it.</summary>
public sealed class NativeLibrary
{
    public required string Name, Path;
    public int MemorySize, MemoryAlign, TableSize;
    public readonly Dictionary<string, LowSig> Functions = new(System.StringComparer.Ordinal);
    public readonly List<string> Unresolved = [];
    public IAddress? Base;
    public bool Used;
}

/// <summary>What the back end found in a directory: the native libraries' builds for the target, and the host code of
/// host-import modules (module, file).</summary>
public sealed class NativeLibraryFiles
{
    public readonly List<NativeLibrary> Libraries = [];
    public readonly List<(string Module, string File)> HostModules = [];
}
