#nullable enable
using System;
using System.Collections.Generic;
using Il2Native.IL.Reach;
using Internal.TypeSystem;

namespace Il2Native.IL.Ir;

/// <summary>Output scratch belonging to one scan import, created and returned by that import.
/// Neither unrelated workers nor a nested import share it.</summary>
internal sealed class ImportObservations
{
    HashSet<MethodDesc>? _introduced;
    List<(MethodDesc Call, bool Slot)>? _replaced;

    internal (Body Body, Sccp Analysis)? FirstAnalysis { get; set; }
    internal IReadOnlyCollection<MethodDesc> Introduced => _introduced is { } helpers ? helpers : Array.Empty<MethodDesc>();
    internal IReadOnlyList<(MethodDesc Call, bool Slot)> Replaced => _replaced is { } calls ? calls : Array.Empty<(MethodDesc, bool)>();

    internal void AddHelper(MethodDesc helper) => (_introduced ??= []).Add(helper);
    internal void ReplacedCall(MethodDesc call, bool slot) => (_replaced ??= []).Add((call, slot));
}
