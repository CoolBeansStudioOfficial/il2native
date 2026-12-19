#nullable enable
using System.Collections.Generic;

namespace Il2Native.IL.Ir;

/// <summary>A native library's build for the target (SPEC 9), as the back end read it: its memory and table, the
/// functions it exports (their types), and the imports nothing provides.</summary>
public sealed class NativeLibrary
{
    public required string Name, Path;
    public int MemorySize, MemoryAlign, TableSize;
    public readonly Dictionary<string, LowSig> Functions = new(System.StringComparer.Ordinal);
    public readonly List<string> Unresolved = [];
}

/// <summary>What the back end found in a directory: the native libraries' builds for the target, and the host code of
/// host-import modules (module, file).</summary>
public sealed class NativeLibraryFiles
{
    public readonly List<NativeLibrary> Libraries = [];
    public readonly List<(string Module, string File)> HostModules = [];
}
