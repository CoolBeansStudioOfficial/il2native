#nullable enable
using System.Collections.Immutable;

namespace Il2Native.IL.Ir;

/// <summary>Resolved storage and call-table reservations for one linked library.</summary>
public sealed record LibraryPlacement(string Name, string File, long MemoryBase, long StackLow, long StackHigh, int TableSize);

/// <summary>One target host import provider selected by the program.</summary>
public sealed record HostImportAsset(string Module, string File);

/// <summary>Immutable link inputs. Encoding the host-facing manifest belongs to the target writer.</summary>
public sealed record LinkagePlan(ImmutableArray<LibraryPlacement> Libraries, ImmutableArray<HostImportAsset> HostImports,
    ImmutableArray<string> Assets)
{
    public static readonly LinkagePlan Empty = new([], [], []);
}
