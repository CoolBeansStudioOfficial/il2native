#nullable enable
using System;
using System.Collections.Frozen;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using Il2Native.IL.Ir;

namespace Il2Native.IL.Lower;

// Target import facts supplied once. Layout and use belong to each lowering
// pass, not to a library file or a callback into the backend.
internal sealed record NativeSignature(ImmutableArray<VK> Params, ImmutableArray<VK> Results)
{
    internal bool Matches(LowSig expected) =>
        Params.AsSpan().SequenceEqual(expected.Params) && Results.AsSpan().SequenceEqual(expected.Results);
}

internal sealed record NativeAsset(string Name, string Path, int MemorySize, int MemoryAlign, int TableSize,
    FrozenDictionary<string, NativeSignature> Functions, ImmutableArray<string> Unresolved)
{
    internal static NativeAsset From(NativeLibrary library) => new(library.Name, library.Path,
        library.MemorySize, library.MemoryAlign, library.TableSize,
        library.Functions.ToFrozenDictionary(x => x.Key, x => new NativeSignature([.. x.Value.Params], [.. x.Value.Results]), StringComparer.Ordinal),
        [.. library.Unresolved]);
}

internal sealed record NativeAssets(ImmutableArray<NativeAsset> Libraries, ImmutableArray<(string Module, string File)> HostModules)
{
    internal static readonly NativeAssets Empty = new([], []);

    internal static NativeAssets From(IEnumerable<NativeLibraryFiles> sources)
    {
        var libraries = ImmutableArray.CreateBuilder<NativeAsset>();
        var host = ImmutableArray.CreateBuilder<(string Module, string File)>();
        foreach (var source in sources)
        {
            libraries.AddRange(source.Libraries.Select(NativeAsset.From));
            host.AddRange(source.HostModules);
        }
        return new(libraries.ToImmutable(), host.ToImmutable());
    }
}

internal sealed record RuntimeNativeBindings(FrozenSet<string> Libraries,
    FrozenDictionary<(string Library, string Entry), (string type, string method)> Invokes,
    FrozenDictionary<(string Type, string Method, string Signature), (string type, string method)> InternalCalls)
{
    internal static readonly RuntimeNativeBindings Empty = From([]);

    internal static string Strip(string lib) =>
        lib.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) || lib.EndsWith(".so", StringComparison.OrdinalIgnoreCase) ? Path.GetFileNameWithoutExtension(lib) : lib;

    internal static RuntimeNativeBindings From(IEnumerable<string> lines)
    {
        var libraries = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var invokes = new Dictionary<(string, string), (string, string)>();
        var internalCalls = new Dictionary<(string, string, string), (string, string)>();
        foreach (var raw in lines)
        {
            var line = raw.Trim('\r');
            if (line.Length == 0 || line.StartsWith('#')) continue;
            var p = line.Split('\t');
            switch (p[0])
            {
                case "library": libraries.Add(Strip(p[1])); break;
                case "pinvoke": invokes[(Strip(p[1]), p[2])] = (p[3], p[4]); break;
                case "internalcall": internalCalls[(p[1], p[2], p[3])] = (p[4], p[5]); break;
            }
        }
        return new(libraries.ToFrozenSet(StringComparer.OrdinalIgnoreCase), invokes.ToFrozenDictionary(), internalCalls.ToFrozenDictionary());
    }
}

internal sealed record NativeInputs(NativeAssets Framework, NativeAssets Application, RuntimeNativeBindings Bindings)
{
    internal static readonly NativeInputs Empty = new(NativeAssets.Empty, NativeAssets.Empty, RuntimeNativeBindings.Empty);
}
