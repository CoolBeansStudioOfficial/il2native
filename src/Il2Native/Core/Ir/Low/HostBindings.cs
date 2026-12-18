#nullable enable
using System;
using System.Collections.Immutable;
using System.Linq;

namespace Il2Native.IL.Ir;

// Host bindings (a P/Invoke marked Il2Native.Interop.WebMemberAttribute or JSBodyAttribute): what the middle end found
// of each reached binding, in the IR's terms (no IL type), for the back end's host glue (IHostGlue), which writes the
// host side. The middle end chooses the crossing (how each value goes: the same for any glue); the glue writes the host
// code that takes it apart. The low module's imports of the glue's module are the bindings' stubs.

/// <summary>The member kinds (Il2Native.Interop.WebMemberKind's values), and a [JSBody] import.</summary>
public enum HostKind { Method = 0, Getter = 1, Setter = 2, Constructor = 3, StaticMethod = 4, StaticGetter = 5, StaticSetter = 6, Release = 7, Body = 100 }

/// <summary>How a value crosses.</summary>
public enum HostValue { Void, I32, I64, F32, F64, Bool, String, Handle, Span, Delegate, Task }

/// <summary>A crossing value: its kind and its code in the plan (a span's: its element's).</summary>
public sealed record HostType(HostValue Kind, char Letter)
{
    public bool IsArray { get; init; }
    /// <summary>A ReadOnlySpan: the host does not write it (a copy need not go back).</summary>
    public bool IsReadOnly { get; init; }
    public HostType? Inner { get; init; }
    public HostCallback? Callback { get; init; }

    public string Code => Kind switch
    {
        HostValue.Span => (IsReadOnly ? "{" : "[") + Letter, // (a read-only span is its own binding: the host does not write it back)
        HostValue.Task => "t" + Inner!.Code,
        HostValue.Delegate => "c" + Callback!.Index + "(" + string.Concat(Callback.Params.Select(p => p.Code)) + ")" + Callback.Result.Code,
        _ => Letter.ToString(),
    };

    /// <summary>The low values it crosses as.</summary>
    public VK[] Crossing => Kind switch
    {
        HostValue.Void => [],
        HostValue.I64 => [VK.I64],
        HostValue.F32 => [VK.F32],
        HostValue.F64 => [VK.F64],
        HostValue.Span => [VK.I32, VK.I32],
        _ => [VK.I32],
    };
}

/// <summary>A delegate type the host calls back: its export.</summary>
public sealed record HostCallback(string Name, ImmutableArray<HostType> Params, HostType Result, int Index, string Export);

/// <summary>A binding's identity, calling convention and referenced exports, without managed types.</summary>
public sealed record HostBinding(string Name, string Entry, HostKind Kind, bool Identity, bool AllowShared, string? Body,
    ImmutableArray<string> ParamNames, ImmutableArray<HostType> Params, HostType Result, string Field,
    ImmutableSortedDictionary<string, string> Uses)
{
    /// <summary>The interface (the entry before its last dot) and the member (after it).</summary>
    public string Interface => Entry.LastIndexOf('.') is int d and >= 0 ? Entry[..d] : Entry;
    public string Member => Entry.LastIndexOf('.') is int d and >= 0 ? Entry[(d + 1)..] : Entry;
}

/// <summary>Where a string's length and chars are (the host reads them in place).</summary>
public sealed record HostLayout(int StringChars, int StringLength);

/// <summary>Host binding ABI facts resolved with the target, not a code generator.</summary>
public sealed record HostGlueDescription(string Name, string ImportModule, string FileName);

/// <summary>Resolved target capabilities used in target-independent lowering.</summary>
public sealed record TargetCapabilities(int PointerSize, int MaxBranchTableTargets, HostGlueDescription? HostGlue);

/// <summary>The host binding part of the low module, produced complete before emission.</summary>
public sealed record HostBindingPlan(HostGlueDescription Target, ImmutableArray<HostBinding> Bindings, HostLayout Layout);
